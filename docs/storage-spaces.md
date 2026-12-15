# How Windows Storage Spaces stores data

This document explains how a Windows Storage Spaces pool is laid out on its disks and how a reader turns those disks back into the virtual disks
("spaces") Windows shows. It is meant for developers and forensic or recovery engineers who know disks, partitions and RAID, but not Storage
Spaces. It describes the on-disk format and the rules a reader must follow, not how the Windows driver is written.

The `DiscUtils.StorageSpaces` library implements what is described here, read-only. Where a statement has only been checked on crafted images
rather than on pools made by Windows, the [last section](#what-has-been-checked) says so.

Microsoft does not publish this format. It was worked out by studying Windows' behaviour and checked against pools that Windows Server 2012
through the Windows Server 2028 preview created. Microsoft's management documentation uses the same concepts under the names given below
([MSFT_VirtualDisk](https://learn.microsoft.com/en-us/windows-hardware/drivers/storage/msft-virtualdisk),
[MSFT_ResiliencySetting](https://learn.microsoft.com/en-us/windows-hardware/drivers/storage/msft-resiliencysetting)). An independent
reverse-engineering study is Kim, Lee and Jeong, "Digital forensic investigation methodology for Storage Space", *Journal of Forensic
Sciences* 67(3), 2022 ([doi:10.1111/1556-4029.14992](https://doi.org/10.1111/1556-4029.14992)).

## Concepts

| Term | Meaning |
|------|---------|
| Pool | A group of physical disks that Storage Spaces manages together. Every member disk carries a copy of the pool's description. |
| Drive | One member disk of the pool ("physical disk" in Windows' tools). |
| Space | A virtual disk carved out of the pool ("virtual disk" or "storage space"). Windows presents it as an ordinary disk, which usually holds a GPT and an NTFS or ReFS volume. |
| Slab | The unit of allocation. A space is split into slabs (256 MiB per column by default); each slab is placed on drives on its own. |
| Column | A space stripes its data over a number of columns, each on a different drive. |
| Copy | A mirror space keeps every column more than once, each copy on a different drive. |
| Extent | One piece of physical disk holding one column copy of one slab: the record that says "slab *s*, column *c*, copy *k* of this space is at this offset of that drive". |
| Tier | A part of a space with its own resiliency and media type (for example a mirror tier on SSD and a parity tier on HDD in one space). |
| Child space | A hidden helper space that belongs to a data space: its journal, dirty-region table, write-back cache and so on. |

Each space has a **resiliency** type:
- **Simple**: striping only, no redundancy.
- **Mirror**: two or three copies of every column.
- **Parity**: data columns plus one or two parity columns, rotated as in RAID 5 and RAID 6.

A space is **fixed** (every slab allocated at creation) or **thin** (slabs allocated when first written). Unallocated slabs of a thin space
read as zeros.

## Finding the pool on a disk

Storage Spaces uses one partition on each member disk:
- GPT partition type `E75CAF8F-F680-4CEE-AFA3-B001E56EFC2D`.
- MBR partition type `0xE7`.

On a 4K-sector disk the offsets below are the same; a 512-byte header then takes the first part of a 4096-byte sector.

| Offset in the partition | Content |
|-------------------------|---------|
| 0 | Drive header (512 bytes) |
| 4096 | Pool metadata store (its size is in its header) |
| After the store, plus 4096 | Data area (the default; a drive record can name another place, see below) |

**Drive header.** It starts with the 8 ASCII characters `SPACEDB ` and carries:
- a version (1–3);
- a CRC-32 of the 512 bytes;
- a generation number;
- the pool GUID and the drive's own GUID;
- a flag that says whether this drive holds a copy of the pool store.

A disk belongs to a pool when it has the partition, its header is valid, and the pool GUID matches. There is one drive header per disk.

**Data area.** By default it starts right after the store, at partition start + 8 KiB + store size, and runs to the end of the partition.
- From the Windows Server 2028 preview's drive record version on, a drive can instead name its data area explicitly, as up to two regions
  given as disk offsets.
- Older drive records can carry a single disk offset.

**Byte order and checksums.**
- Integers in the metadata store are big-endian.
- Integers in the journal, cache and valid-data structures are little-endian.
- Every checksum is standard CRC-32 (IEEE, reflected; the CRC of `123456789` is `0xCBF43926`), computed with the checksum field set to zero.
- Bitmaps number their bits from the least significant bit of the first byte.

## The pool metadata store

The pool's description is a small database, called the store, kept on the drives that hold a store copy. Windows writes it transactionally,
so the copies can differ after a crash, and a reader must pick the right one.

**Store header.** It starts with `SDBC` and carries:
- the pool GUID, a block count and the block size (64 bytes);
- the number of blocks in use;
- a status;
- two sequence numbers, A and B;
- the time of the last write.

The status says where a commit stood:

| Status | Meaning | Effective sequence |
|--------|---------|--------------------|
| 1 | Stable | A |
| 2 | Commit begun | A |
| 3 | Commit done | B |
| 4 | Rolled back | A |
| 0 | Invalid; the copy is ignored | |

**Choosing a copy:**
1. Read the header of every copy.
2. Keep the copies whose GUID matches and whose status is not 0.
3. Load the first copy with the highest effective sequence. If it does not load, try the next one with the same sequence.

**Quorum.** Windows only opens a pool when enough store copies are present:
- More than half of the store-holding drives must be present.
- Pools with nested fault domains need one or two more.
- A two-drive pool opens with one.

A pool below quorum needs a witness that only a running cluster has.

**Blocks and records.** After the 512-byte header, the store is a sequence of 64-byte blocks:
- Each block starts with `SDBB`, its own index, a record id and a fragment number.
- A record longer than one block is split into fragments, joined by the record id.
- Fragments are not always in consecutive blocks.
- The first fragment carries a record header: type, version, flags and body length.
- Records flagged as belonging to an unfinished commit are kept or dropped according to the store status.

The record types:

| Type | Holds |
|------|-------|
| Pool | Name, sector sizes, slab size, defaults for new spaces, compatibility (config) version |
| Drive | Identity (GUID, name, model, serial), usage, media and bus type, capacity, data area |
| Space | Identity, usage, capacity, provisioning (thin or fixed, allocation size), resiliency (type, copies, columns, interleave, parity groups), write-cache size, parent space |
| Extent | Owner (space or tier), drive, column, copy, virtual offset, physical offset, length, flags (stale, tiered) |
| Tier | Usage, media type, resiliency, and the byte ranges of its space that it covers |
| Column | The state of one unhealthy column copy (used only in per-space stores, see [Health](#health-and-column-states)) |
| Metadata | The GUIDs of the drives that hold store copies |

**Versions.**
- The pool's config version (1 to 31 so far) says which record version each type uses.
- Each record version stores a different set of fields, encoded compactly: variable-length integers, UTF-16 strings, GUIDs and blobs.
- Fields an older version does not store take documented defaults (for example a 256 MiB slab size).
- Some values changed units between versions. Older versions store capacities in 256 MiB units, and some store the column count multiplied by the copy count.

A reader must apply these per-version rules exactly, and a record body must decode with no bytes left over.

## Spaces, children and usages

Every space record has a usage:

| Usage | Role |
|-------|------|
| Configuration | The pool's single config space, which holds the per-space stores |
| Data | An ordinary space that Windows shows as a disk |
| Journal | Legacy combined journal and dirty-region table |
| Cache Log | The journal (write log) of a data space |
| Dirty Region Tracking | Which mirror regions may have copies that disagree |
| Stripe State Tracking | Parity stripe state; not needed to read data |
| Snapshot, Read Cache | Not used when reading a committed pool |
| Valid Data Tracking | Which parts of a space hold written data |
| Cache Lines | Write-back cache contents |

Only top-level data spaces are presented as disks. The others are children of a data space, linked by a parent id. They are full spaces with
their own extents and resiliency. In the pools examined, each child also has one tier record covering all of it, and its extents belong to
that tier.

## From a space offset to a disk offset

A space is read slab by slab. A read never crosses a slab boundary.

```
D         = data columns   = columns for simple and mirror; columns + 1 − groups − faultTolerance for parity
slabSize  = allocationSize × D
slab      = offset / slabSize,  within = offset % slabSize
```

The extents of the slab are the space's (or its tier's) extents whose virtual offset is that slab's start, one per column and copy.
- A slab with no extents in a thin space reads as zeros before applying any overlays.
- A missing column in an allocated slab, a missing fixed allocation or an I/O error requires another copy or parity reconstruction. If neither can supply the requested data, the read fails.
- A recorded extent locates column data at `drive data area + extent physical offset + offset in column`.

Data is striped over the columns in units of the interleave (16 KiB to 16 MiB, a power of two). With one column there is nothing to stripe,
and the interleave is fixed: 256 KiB when the space has a journal, 16 MiB otherwise.

**Simple and mirror:**
```
unit   = within / interleave
column = unit % columns,   row = unit / columns
offset in column = row × interleave + within % interleave
```
Every copy of a column holds the same bytes on a different drive.
- With every copy healthy, a reader takes the first readable copy whose extent is not marked stale.
- For regions the dirty-region table lists, it takes the lowest-numbered readable copy, as Windows does.

**Parity:** each stripe row holds D data units and P = columns − D parity units.
- When the space's fault domain is the physical disk, the units rotate by one column per row (left-symmetric, as in RAID 5):
  `physical column = (logical column + row × D) % columns`.
- Spaces whose fault domain is an enclosure or larger do not rotate.
- Parity units follow the data units of the row, rotated the same way.

**Tiers.** A tiered space lists byte ranges per tier. A slab inside a tier's range uses that tier's resiliency and allocation size; other
slabs use the space's own.

**Parity maths.**
- Single parity is plain XOR.
- Dual parity and local reconstruction codes (parity "groups") use the Galois field GF(2⁴) with polynomial x⁴ + x + 1.
- Each sector is split into four equal packets. One symbol of the field is made of the same bit of the same byte in each of the four packets,
  so the arithmetic reduces to XORs of whole bytes.
- The coefficient matrix is built from the group count and the number of data columns.
- A missing data column is recovered by solving the parity equations for it.

## Health and column states

The pool store gives the layout. Whether a given column copy is up to date is recorded separately, in a store per space.
- Each data space has its own small store in the same format, kept inside the config space at offset `slot × 4 MiB`, where `slot` is a
  field of the space record.
  - It is 4 MiB per slot before the 2028 preview. Later stores can span several slots; their header gives the size.
  - Child spaces with a slot of their own have their own store; those without share their parent's.
- The store holds column records only for unhealthy column copies, keyed by slab, column and copy. A copy without a record is healthy.

| State | Meaning |
|-------|---------|
| Active | Healthy |
| Lost Communication | The drive is missing |
| Stale Metadata | The copy is out of date; do not read it |
| Need Reallocation, Need Regeneration, Regenerating | Being rebuilt |
| Not Allocated, Pending Deletion | No usable data |

**Reading:**
- A copy is readable when it is Active and its drive is present.
- A copy whose extent carries the stale flag is not read.
- Without the per-space store, a reader still has the layout but cannot tell a stale mirror copy from a good one.

**Space status**, as the library reports it (`LogicalVolumeStatus`), matching Windows' health status:
- `Healthy`: every column copy of every allocated slab is readable.
- `FailedRedundancy`: everything is readable, but with less redundancy than the space was created with (Windows: degraded).
- `Failed`: some data cannot be read; reads of those ranges fail and the rest stay readable.

The library also lists the column copies that are missing or stale.

## Write path helpers: journal, dirty regions, valid data and cache

A data space can have children that change what a read returns. A reader that ignores them can return old data after an unclean shutdown.
On a cleanly shut down pool, most of them change nothing.

**Journal** (Cache Log child, or the legacy Journal child).
- A write log, mirrored, with a control area at each end of its region and a ring of entries between.
- Entries start with `SPACELOG`, carry a log sequence number (LSN) and protect every sector with an update-sequence fix-up, as NTFS does.
- Log 0 holds data writes not yet copied to their home location. Log 1 (parity spaces only) holds parity and per-slab bitmaps of which
  stripe rows hold valid data.
- A reader replays without writing:
  1. Start at the newest checkpoint.
  2. Scan forward, collecting each logged write with its space offset; the newest LSN wins where writes overlap.
  3. Overlay those bytes on reads.
  4. Rows that the log 1 bitmap marks invalid read as zeros.
- A replay that adds nothing means the journal is clean. A cleanly shut down pool can still replay records that rewrite what is already
  there, so a non-empty replay is not a sign of damage.
- A space has a journal only when it has a write cache (its write-cache size is not zero).

**Dirty-region table** (mirror spaces).
- Two 8 KiB copies, at the start and the end of the child. Each starts with `SPACEDRT` and lists slab-sized regions whose mirror copies may
  disagree.
- The copy with the highest valid sequence wins.
- It does not change the bytes read; it decides which copy to trust for the regions it lists.

**Valid data table** (Valid Data Tracking child).
- Records which granules of each span of the space have ever been written.
- Granules never written read as zeros, even if the disk under them holds old data.
- It uses the slot scheme described below.
- Tiers that are not parity are treated as wholly valid.

**Write-back cache** (Cache Lines child).
- Cache lines of the space held on fast media and not yet written home.
- Each line entry gives its home offset, its line in the cache, and a bitmap of the sectors it holds.
- On a read, a sector whose bit is set comes from the cache; everything else comes from home.
- Parity lines are write-hole backups and are not used for data.
- A cleanly shut down cache can still hold lines, so a reader applies the overlay either way.

**The slot scheme** used by the valid data table and the cache:
- A header (`SPVDT` or `SPCACHE`).
- Two checkpoint areas (`SPCHECK`); the one with the higher sequence wins.
- A ring of slots (`SPSLOT`), each a batch of changes with a sequence number.
- Loading takes the checkpoint, then walks the ring once and applies every slot newer than the last one accepted.
- Every unit carries a signature, a CRC-32 and a sequence. A unit that fails its checks reads as empty, not as an error.

**Order of a read:**
1. Map the offset to the extents.
2. Read the home data (reconstructing parity if needed).
3. Apply the journal and the row bitmaps.
4. Zero what the valid data table marks as never written.
5. Overlay the write-back cache.

## Changes in the Windows Server 2028 preview

The preview (build 29706) keeps the format of every existing record version and adds a few:
- **Drive record version 9**: up to two data regions, as disk offsets, in place of the single data area.
- **Space record version 18**: a per-space store can span several 4 MiB slots, in up to two runs.
- **Config versions 30 and 31**, which use these record versions.
- **Slot headers**: they can name the child space instead of the parent.

The fixtures made with the preview still use config version 29, so these additions have been checked on synthetic records only. The library
does not read a per-space store that is split over two runs. It reads that space without column states.

## How DiscUtils reads a pool

1. The volume manager finds the Storage Spaces partitions on the disks it is given.
2. It groups them by pool GUID and opens each pool: it chooses the store copy, checks quorum, decodes every record and loads each space's
   column states and helpers.
3. `GetLogicalDisks()` exposes one disk descriptor per top-level data space with a known capacity. Each opened disk preserves the pool’s logical sector size and the space’s sparse extents.
4. `GetLogicalVolumes()` separately probes the spaces for partitions. An unpartitioned space gives one volume. A failed probe gives a failed whole-space volume for that scan and can be retried.

Both queries reuse the same pool metadata for a given set of members in a manager. The dirty-region table is informational. A dedicated child that failed to load is reported as `NotLoaded`.

Opening a pool reads only metadata. The status of each space is worked out from its extents and the drives present, without reading data.
`StorageSpacesPool` and `StorageSpace` give the same information directly, with the pool's drives, tiers, layout and copy faults. The
library README lists the API.

Everything is read-only: nothing is written to the member disks, and the journal and cache are replayed in memory.

## What has been checked

The library's tests read pools that Windows created: Windows Server 2012, 2012 R2, 2016, 2019, 2022, 2025 and a 2028 preview build, Windows 8.1,
Windows 10 22H2 and a Windows 11 Insider build. Windows wrote a position-coded pattern into each space, so any offset can be checked.

Checked on those pools:
- locating members, store copy selection, and every record version those pools contain;
- simple, two-way mirror and single parity on every release;
- three-way mirror, dual parity, several spaces interleaved on one pool, spaces spanning several slabs, thin and tiered spaces, and
  4096-byte sectors (Windows Server 2025);
- journal replay of a journal left unclean with live data records (Windows Server 2016);
- the write-back cache and valid data table of a pool captured online with cache lines not yet written home (Windows Server 2025);
- reads with members missing: any one member of a mirror or single-parity pool, and any one or two of a seven-member dual-parity pool;
- space status matching what Windows reported, including a pool that lost a member while online;
- GPT disks with NTFS and ReFS volumes inside a mirror and a parity space, file by file (Windows Server 2028 preview).

Implemented but checked only on synthetic data:
- MBR members (partition type `0xE7`);
- MBR or 4K GPT disks inside a space;
- the 2028 preview's new drive and space record versions.

Not supported: a per-space store split over two runs, and writing.

The fixtures are in the Test-Fixtures dataset (`dataset/spaces`). The library README's capability tables record which fixture
exercises each feature.
