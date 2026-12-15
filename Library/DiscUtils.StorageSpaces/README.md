# LTRData.DiscUtils.StorageSpaces

Managed .NET support for reading Windows Storage Spaces pools. **Experimental, read-only.**

Part of the [LTRData DiscUtils fork](https://github.com/LTRData/DiscUtils). Package IDs use `LTRData.DiscUtils`; C# namespaces remain `DiscUtils`.

## Installation

```sh
dotnet add package LTRData.DiscUtils.StorageSpaces
```

## What it reads

The package opens a pool from its member disks, reads the pool's metadata and reads its spaces (virtual disks) as streams. Member disks are found by their Storage Spaces partition (GPT partition type `E75CAF8F-F680-4CEE-AFA3-B001E56EFC2D` or MBR type 0xE7).

The public API:

- `StorageSpacesPool`:
  - `Open`, `OpenAll`, and `Discover`, which reports every pool found, with the reason for one that does not open (`StorageSpacesPoolDiscovery`);
  - `ShareDiscovery`, which returns a `StorageSpacesDiscoveryScope`: while it is open, `Discover`, `OpenAll` and a `VolumeManager` given the same disk objects in the same order open the pools once and share them;
  - the pool's `Id`, `Name`, `DriveCount`, `MissingDriveCount`, `IsQuorate`, `MetadataDriveCount` and `MetadataDrivesPresent`;
  - `LogicalSectorSize`, `PhysicalSectorSize`, `RecordVersion` and `CompatibleVersion`;
  - its drives (`Drives`, each a `StorageSpacesDrive`), its top-level data spaces (`Spaces`), and the spaces that did not open (`FailedSpaces`).
- `StorageSpace`:
  - `Name`, `Id`, `Length`, `Status` (a `LogicalVolumeStatus`), and `CopyFaults` and `OverlayCopyFaults` (why copies of the space and of its journal and cache are not read);
  - `Resiliency`, `Columns`, `Copies`, `Interleave`, `Provisioning` and `AllocatedLength`;
  - `Tiers`, the journal, dirty-region table and write-back cache states, and `RecordVersion`;
  - `GetVolumeIdentities()`, and `OpenDisk()`, which returns the space as a read-only `VirtualDisk`.
- One factory for both `VolumeManager.GetLogicalDisks()` and `VolumeManager.GetLogicalVolumes()`, registered with `DiscUtils.StorageSpaces.Formats.Register()`.

## Capabilities

### Verified by dataset fixtures

| Capability | Fixtures |
| --- | --- |
| Simple, two-way mirror and single-parity spaces | Every Windows release below |
| Three-way mirror, dual parity, several spaces interleaved on one pool, spaces spanning several slabs, 4096-byte logical sectors | Windows Server 2025 |
| Thin provisioning (unallocated ranges read as zeros) and tiered spaces | Windows Server 2025 |
| Journal replay | A journal left unclean, with live data records (Windows Server 2016) |
| Write-back cache and valid-data table | A pool captured online with undestaged write-back cache lines (Windows Server 2025) |
| Reads with members missing: mirror copies from other drives, parity rebuilt from the other columns | Two-way mirror and single parity with any one member missing; dual parity with any one or any two of its seven members missing (Windows Server 2025) |
| Space status `Healthy` and `FailedRedundancy` | Matches Windows' health status on every fixture, including a pool that lost a member while online, and follows the members removed above |
| Status `Failed`: reads of lost ranges fail with `IOException`, other ranges stay readable | A simple space with a member removed (Windows Server 2025) |
| Allocated ranges (`Extents`) | Thin spaces report Windows' allocated slabs, which hold every written range; fixed spaces report the whole space |
| A GPT disk inside a space, with an NTFS or ReFS volume: one volume per partition, named by the partition's GUID | A two-way mirror and a single parity space, each holding an NTFS (and in a second pool a ReFS) volume made by Windows; every file Windows listed reads back with its length and SHA-256 through `VolumeManager` and through `OpenDisk()`, also with any one member missing (Windows Server 2028 preview) |
| Damaged members | A member with a damaged drive header counts as missing; a damaged copy of the pool metadata is read from the other members; with every header damaged there is no pool and discovery does not fail |

The fixtures are pools created by Windows Server 2012, 2012 R2, 2016, 2019, 2022, 2025 and a Windows Server 2028 preview build, Windows 8.1, Windows 10 22H2 and a Windows 11 Insider build. Each space's content is written by Windows in a position-coded pattern, so a read can be checked at any offset, except the spaces that hold a file system, which are checked file by file. The repository's `LibraryTests` (`StorageSpaces` folder) check every fixture through `VolumeManager` and through `StorageSpacesPool`: each space is sampled, and one space of each kind of layout is read unit by unit. They run when `DISCUTILS_DATASET` points to a [Test-Fixtures](https://github.com/LTRData/Test-Fixtures) checkout with the `spaces` dataset and are skipped otherwise. The damaged members are the fixtures' members read through a view that corrupts chosen bytes; the files are not changed. Other releases, layouts and damage patterns need their own qualification.

### Implemented without a fixture

| Capability | Notes |
| --- | --- |
| An MBR partition table, or a GPT at 4096 bytes per sector, inside a space | One volume per partition. Tested only with synthetic partition tables written by DiscUtils into in-memory space content; no Windows-made pool has one |
| Drive and space records as first written by Windows Server 2028 preview builds (drive data regions) | Not tested here; the preview fixtures do not store these versions |
| Members whose Storage Spaces partition is an MBR partition (type 0xE7) | Member detection is tested with a synthetic drive header; no Windows-made pool has one |
| Allocated ranges of a thin space with write-back cache lines (reported whole) | No fixture has one |

### Unsupported

| Capability | Notes |
| --- | --- |
| Writing to a space, creating or changing a pool | No |
| A space whose configuration store is split over two runs of slots (possible from Windows Server 2028 preview builds) | Not read |
| Storage Replica log partitions | Not treated as pool members |

## Usage notes

- **Whole disks.** Every member is added as a whole disk (a `VirtualDisk` with its partition table), not as a partition stream. Disks that are not members, or belong to another pool, are ignored.
- **Missing members.** A pool with missing members still opens. Each space's `Status` says whether every column is still readable: `FailedRedundancy` when a copy is missing but the data can be read from another copy or rebuilt from parity, `Failed` when some part cannot be read. Reading a part with no readable copy throws an `IOException`. `IsQuorate` reports whether Windows could bring the pool online; a pool that is not quorate is still read.
- **Damaged pools.** `Open` reports invalid metadata or an I/O failure. The reader tries other readable store copies at the highest known sequence. `Discover` reports the error for each pool it could not open. A pool that opened lists any spaces it could not open in `FailedSpaces`.
- **Pool details.** `StorageSpacesPool` also gives the sector sizes, record and compatibility versions, the drives that hold a copy of the metadata (`MetadataDriveCount`, `MetadataDrivesPresent`) and every drive (`Drives`: id, name, usage, media type, size, model, serial number, the member disk found for it or null when missing). `StorageSpace` gives why copies of its columns are not read (`CopyFaults`: a missing drive, a stale copy, a column copy that is not active, and so on; `OverlayCopyFaults` for its journal and write-back cache), its resiliency, columns, copies, interleave, provisioning, allocated length, tiers, and the state of its journal, dirty-region table and write-back cache (`StorageSpaceOverlayState`). A value the record's version does not store is null, never a default. `GetVolumeIdentities()` gives the identities of the volumes a `VolumeManager` shows for a space.
- **Read-only.** The member disks are not changed. Writing to a space's stream throws `InvalidOperationException`. Async reads complete synchronously.
- **Sector size.** The disk from `OpenDisk()` uses the pool's logical sector size (512 or 4096 bytes), so a partition table inside the space is found.
- **Lifetime and locking.** The member disks stay the caller's: keep them open while the pool and its disks are used. Reads of all spaces of one pool share one lock, because they share the member disks' streams.
- **Volume identities.** A volume for a GPT partition inside a space keeps the partition's unique GUID. Otherwise its identity is a name-based (version 5) UUID of the pool id, the space's virtual disk id and the partition number (0 for a whole space), so it is the same on every scan. `LogicalVolumeInfo.Identity` is `VLG{guid}`.
- **Logical disks.** `GetLogicalDisks()` describes each top-level data space without probing its inner partitions. The identity combines the provider, pool ID and virtual disk ID. Each `OpenDisk()` returns an independent view. A space with reduced redundancy or unreadable ranges is `Degraded` so that callers can recover the remaining data. A space that cannot open is `Failed` when its capacity is known. See `Description` for details.
- **Sparse data.** `disk.Content.Extents` reports the allocated logical slabs of a thin space. Gaps read as zeros. If a journal or cache may supply additional data, the stream conservatively reports the whole disk. `StorageSpace.AllocatedLength` counts only the slabs with recorded allocations. A missing fixed allocation or unreadable column remains visible to sparse copy tools. Reads try other copies and parity where available, then throw `IOException` if recovery fails.
- **Logical volumes.** `GetLogicalVolumes()` hides the member partitions and exposes each partition inside the space, or the whole space if unpartitioned. A failed partition probe yields a failed whole-space volume for that scan. A subsequent probe on the same space retries. Use a new manager to rescan after a transient fault.
- **Opening cost.** Opening a pool reads its metadata, loads each space's config store, journal, write-back cache and valid-data table once, and works out each space's status from its extents (no data is read for the status). A space's extents are indexed once when it is opened, so a thin space with an extent per slab costs a lookup per slab, not a scan. A manager shares one discovery between its disk and volume queries until another member is added. To share that discovery with `OpenAll` or `Discover`, start a `ShareDiscovery` scope before the first query.

## Registration

For automatic discovery, register the providers implemented by this package:

```csharp
DiscUtils.StorageSpaces.Formats.Register();
```

Direct use of `StorageSpacesPool` does not require discovery registration. Each registration call covers only its own assembly. Register `DiscUtils.Core.Formats.Register()` as well when using generic disk opening through the local-file transport, and register the disk image formats the members are stored in. These registration calls support trimming and Native AOT; this is not a guarantee for every operation in the package.

## Example

```csharp
using System;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.StorageSpaces;

DiscUtils.Core.Formats.Register();
DiscUtils.Vhdx.Formats.Register();
DiscUtils.StorageSpaces.Formats.Register();

var disks = new[] { "member1.vhdx", "member2.vhdx", "member3.vhdx" }
    .Select(path => VirtualDisk.OpenDisk(path, FileAccess.Read) ?? throw new NotSupportedException($"{path}: unknown disk format"))
    .ToList();

// Direct use.
var pool = StorageSpacesPool.Open(disks);
foreach (var space in pool.Spaces)
{
    Console.WriteLine($"{space.Name}: {space.Resiliency}, {space.Length} bytes, {space.Status}");
    using var disk = space.OpenDisk();
    // disk.Content is the space's content.
}

// Every pool found, with the reason for one that does not open.
foreach (var found in StorageSpacesPool.Discover(disks))
    Console.WriteLine(found.TryGetPool(out var opened)
        ? $"{opened.Name}: {opened.DriveCount - opened.MissingDriveCount} of {opened.DriveCount} drives, quorate {opened.IsQuorate}"
        : $"{found.PoolId}: {found.Error?.Message}");

// The same manager can expose whole disks and their logical volumes.
var volumes = new VolumeManager();
foreach (var disk in disks)
{
    volumes.AddDisk(disk);
}

foreach (var info in volumes.GetLogicalDisks())
{
    if (info.Status == LogicalDiskStatus.Failed)
    {
        Console.WriteLine(info.Description);
        continue;
    }

    using var disk = info.OpenDisk();
    foreach (var extent in disk.Content.Extents)
    {
        Console.WriteLine($"{info.Name} {extent.Start} + {extent.Length}");
    }
}

foreach (var volume in volumes.GetLogicalVolumes())
{
    Console.WriteLine($"{volume.Identity} {volume.TypeAsString} {volume.Status}");
}

foreach (var disk in disks)
{
    disk.Dispose();
}
```

## Provenance

The code is an independent implementation. It contains no Microsoft code.

Microsoft does not publish the Storage Spaces on-disk format. The format knowledge comes from these sources:

- **Microsoft's published specifications:** the GPT and MBR partition types.
- **Published formats and standard algorithms:** CRC-32 for metadata checksums, XOR and a bit-matrix erasure code over GF(2^4) for parity.
- **Observation:** pools were created and changed by several Windows releases, and their structures were examined. The reader's output was compared with what Windows reports and writes for the same pools.
- **Interoperability analysis:** where these sources left gaps, the behaviour of Windows' Storage Spaces implementation was studied only as far as needed to read pools it writes. The field layouts of the metadata records were taken from Windows' own record format tables into data files, from which the record decoders are generated. No Windows code is included.

## Related packages

- [LTRData.DiscUtils](https://www.nuget.org/packages/LTRData.DiscUtils)
- [LTRData.DiscUtils.Containers](https://www.nuget.org/packages/LTRData.DiscUtils.Containers)
- [LTRData.DiscUtils.Core](https://www.nuget.org/packages/LTRData.DiscUtils.Core)

## Documentation

[Repository and capability matrix](https://github.com/LTRData/DiscUtils) · [Wiki](https://github.com/LTRData/DiscUtils/wiki) · [Migration guide](https://github.com/LTRData/DiscUtils/wiki/Migration-from-DiscUtils-to-LTRData.DiscUtils) · [Format registration and Native AOT](https://github.com/LTRData/DiscUtils/blob/HEAD/docs/native-aot-format-registration.md) · [How Storage Spaces stores data](https://github.com/LTRData/DiscUtils/blob/HEAD/docs/storage-spaces.md)
