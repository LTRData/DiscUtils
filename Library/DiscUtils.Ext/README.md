# LTRData.DiscUtils.Ext

Managed .NET support for reading Ext2, Ext3 and Ext4 filesystems, including file contents and filesystem metadata.

Part of the [LTRData DiscUtils fork](https://github.com/LTRData/DiscUtils). Package IDs use `LTRData.DiscUtils`; C# namespaces remain `DiscUtils`.

## Installation

```sh
dotnet add package LTRData.DiscUtils.Ext
```

## Capabilities

| Capability | Support |
| --- | --- |
| Read files and directories | Yes |
| Create a filesystem | No |
| Modify an existing filesystem | No |

## Usage notes

Original revision (revision 0) filesystems use 128-byte inodes and first non-reserved inode 11 regardless of the stored dynamic layout fields. Some images advertise features despite the original format having none. The reader honors those flags, including required checksum checks, and refuses unsupported incompatible features.

Includes Unix metadata and file-to-cluster/extent mapping. This is a reader, not a journal-replay, repair or formatting tool; support depends on the filesystem features used by the image.

For exact names, use `GetRawDirectoryEntries`, `GetRawFileInfo` and `OpenRawFile` on `ExtFileSystem`. Pass an ordered list of byte arrays starting at the root, with an empty list for the root itself. Append the bytes from `ExtDirectoryEntry.GetNameBytes()` as one component. Raw enumeration preserves invalid UTF-8, literal backslashes and wildcard characters independently of `FileNameEncoding`. Existing string operations keep their decoded and sanitized names. Distinct stored names can have the same displayed spelling.

On an unencrypted ext4 `CASEFOLD` volume, each directory marked for folding matches its immediate children using the filesystem's UTF-8 12.1 rules. A directory's own name is matched according to its parent. Ordinary siblings remain case-sensitive. For example, `FileExists("readme.txt")` can find `Readme.TXT` in a folded directory. Both literal and wildcard listing filters remain case-sensitive and use the displayed spelling. Raw lookup still requires the exact stored bytes.

Folding uses Unicode 12.1 canonical decomposition, full default case folding and removal of default ignorables independently of host culture. Encoding identifier 1 is supported. An active unrecognized identifier raises `IOException`. The 255-byte limit applies before folding. A unique sanitized or lossy display can recover the original spelling, but cannot supply a folded alias from replacement text. Ambiguous names can cause `IOException`.

Invalid UTF-8 normally matches only by its original bytes. With strict encoding enabled, raw enumeration can still return those names, but using malformed bytes as a component in a folded directory raises `ArgumentException`. Invalid stored components reached through display recovery or link traversal raise `IOException`. Stored link targets on CASEFOLD volumes use slash separators and each target parent's matching rules. Remaining caller-supplied raw components stay literal.

Raw enumeration includes symbolic link names. `GetRawFileInfo`, `GetRawDirectoryEntries` and `OpenRawFile` never follow links and raise `NotSupportedException` if a link must be traversed, including the final component. A listed entry may be unreachable by lookup on a damaged filesystem. Never use untrusted names directly as host extraction paths.

Use `GetFileInfoNoFollow` or `GetRawFileInfoNoFollow` to inspect the last entry itself, including a dangling symbolic link. `ReadLink` decodes its target with the configured filename encoding and preserves stored separators. `ReadRawLink` returns the exact bytes. These four methods follow up to 40 intermediate links within the image. A trailing separator in a string path requires a directory. The byte-component methods interpret only slash as a separator in targets. Treat link values as untrusted data and never follow them on the host.

Opening an fs-verity regular file through `OpenFile` or `OpenRawFile` checks the stored descriptor and expected tree layout. Reads check the complete Merkle units intersecting the request against the recorded root, including logical zeros in sparse ranges. Reading the final filesystem block also checks its padding past EOF. A failed integrity check throws `IOException`. The failed read leaves the stream position unchanged, though the destination may contain an already verified prefix. Unread ranges are unchecked. An image can supply both the data and the root. The reader does not verify signatures or establish authenticity. It supports Merkle block sizes from 1 KiB through the filesystem block size independently of the host page size. Metadata and allocation queries do not require a valid descriptor. File streams and file allocation mappings exclude the hidden metadata beyond EOF.

On filesystems with multiple mount protection (MMP), use a stable image. The reader never acquires protection, waits for another writer or updates the record. Ordinary opening and file access do not require a valid MMP record. The declared in-range block is reserved for metadata even if the record is damaged.

`GetMultiMountProtectionInfo()` reads a snapshot on demand. It returns null when MMP is absent and throws `IOException` for invalid placement, unreadable data, bad magic or a required checksum mismatch. The raw sequence and its classification describe only the stored observation. Even a clean marker cannot establish current ownership or safety to write. Check allocation separately with `IsBlockAllocated`. A clear allocation bit for the reserved MMP block is an allocation error.

Opening checks that each block group has a separate inode table before reading any inode. Overlapping tables raise `IOException`, even for uninitialized groups. Tables may appear in any physical order and may share a bigalloc cluster if they occupy distinct filesystem blocks. Allocation bitmap locations are still checked on demand.

Opening requires a nonzero directory size for the root inode, including an inline root. A zero size raises `IOException` before the root is exposed. The reader does not require a nonzero allocated block count. Inline roots can store their entries entirely in the inode, and mapped roots remain accessible even if their block count is inaccurate. Directory contents are checked on access.

Opening exposes the stored filesystem without loading or replaying the journal, even when recovery is pending. This view may be stale or inconsistent. For an internal journal the reader checks the inode, length and initialized mapping of logical block zero, and accounts for the complete inode length including any fast-commit area. Invalid or unreadable unused journal contents alone no longer prevent opening. A journal file accessible by name still uses ordinary file reads. The reader never opens an external journal device. Successful opening says nothing about journal health or whether recovery or a writable mount would succeed.

`Size` is the capacity in bytes after filesystem metadata and any internal journal are excluded. `AvailableSpace` counts all free space, including reserved blocks (Linux `statfs` field `f_bfree`). Linux `df` can show less space available to ordinary users. `UsedSpace` is the difference between `Size` and `AvailableSpace`. For the full filesystem span use `TotalSectors * SectorSize`. The cluster mapping API uses filesystem block numbers even on ext4 with clustered allocation.

## Extended attributes

Loading a complete inode checks the structure of its extended attributes, including raw names and local value ranges. Listing a name or checking its type can succeed before a metadata query, file open or directory descent encounters a malformed attribute and throws `IOException`.

Full inode loading also checks that any external attribute pointer is within the filesystem and outside known superblock, descriptor, bitmap and inode table ranges. Ordinary file access does not read the attribute block. The attribute reader checks the complete block on demand, including its header, reference count (1–1,024), applicable metadata checksum, key order and value ranges. It preserves raw namespace and name bytes and distinguishes empty values from missing keys.

Local entry and block sharing hashes are advisory. For EA_INODE values the reader checks the referenced inode, initialized mappings, value checksum and entry hash on retrieval. It accepts the historical signed name hash but requires verifiable hashes even for legacy Lustre backpointers. It does not reconcile global reference counts or interpret ACL payloads.

`GetExtendedAttributesNoFollow` returns a snapshot of all stored entries in disk order, inode first. `GetExtendedAttributeNoFollow(path, 1, "key"u8.ToArray())` reads the stored value of `user.key`. A body hit avoids reading the external block, even for an empty value. A clean miss returns null. A list retains both entries if the same key occurs in both stores. Use `IsExternal` to distinguish them. The corresponding `GetRawExtendedAttributesNoFollow` and `GetRawExtendedAttributeNoFollow` methods take literal filename components.

The two snapshot lists accept up to 16 MiB of distinct value inode data in total. For larger sets, duplicate keys or damaged sibling values, use `GetExtendedAttributeNamesNoFollow` or `GetRawExtendedAttributeNamesNoFollow`. Each descriptor identifies one stored occurrence. Its metadata remains available after disposal. Call `GetExtendedAttribute(descriptor)` on the same open filesystem to read exactly that entry without resolving the path again. A listed value inode number is unverified until retrieval.

All path-based attribute methods follow intermediate links and inspect the final link itself. Attribute names always use the stored index byte and literal suffix bytes. Stored values can include privileged data. The reader applies no Linux access checks or namespace filtering.

## Inline files, symbolic links and directories

The reader supports ext4 `inline_data` volumes with both mapped and inline objects. The inode flag and local `system.data` attribute identify inline storage even on otherwise readable images with the volume bit cleared. A flagged regular file or symbolic link can contain up to 60 bytes in the inode followed by the local attribute. The reader uses the declared length and validated storage capacity, independent of host page size. The stored attribute APIs return the attribute value alone.

Inline file bytes have dense logical coverage and no physical file allocations. A declared length beyond the inline capacity leaves regular file metadata accessible but raises `IOException` when opening or mapping the file. On volumes advertising the feature, a missing local marker causes full inode loading to fail except for a truncated empty regular file with an empty attribute table, zeroed data area and no allocation. Inline bytes are never interpreted as block addresses.

An inline directory stores a parent number followed by 56 bytes of directory records. The local attribute holds a separate record region. Entries must fit within their own region. The reader uses the stored regions regardless of the reported directory size and resolves parent paths through the traversal context. For an empty directory reporting exactly 60 bytes with a single unused primary record, a residual attribute shorter than an eight-byte header is ignored during traversal. Inline directories have no physical directory data extents.

Complete listing and negative lookup require a clean scan. A unique name before a malformed record remains accessible by direct lookup after inode validation. Duplicate names in the readable prefix still cause an error. An inline directory with a conflicting index flag cannot be enumerated. Where the inode passes the feature checks, individual names are still searched in inline storage.

## Logical sparse ranges

`SparseStream.Extents` and `GetExtentsInRange` report initialized file bytes at logical offsets, clipped to the request and file length. Adjacent mappings may be returned separately. Initialized blocks remain covered even when their contents are all zero. Holes and unwritten allocations read as zeros and are omitted. Use `PathToExtents` or `PathToClusters` for backing allocations, which include unwritten storage.

Earlier versions reported the full file as stored. Enumerating logical ranges now reads the required mapping metadata and can raise an I/O error on a damaged image. A partial enumeration establishes only the ranges already returned.

## Compatibility change

Opening an image now checks all 32 bits of the ext incompatible feature mask. Earlier versions could open images with unsupported high bits, including `ENCRYPT`, and return unreliable filenames or file contents. Detection still identifies these images as ext. The `ENCRYPT` feature still prevents opening the volume, including in combination with `CASEFOLD`, even if individual files are unencrypted. Unknown compatible and read-only-compatible bits alone do not prevent read-only access.

Clearing the volume's `ENCRYPT` bit does not decrypt its inodes. An unencrypted parent can list a marked child's name. Listing or searching inside a marked directory, opening a marked regular file, and reading or following a marked link throw `NotSupportedException`. This also applies to raw paths and to no-follow link metadata because the stored size does not describe the target text. Recursive searches can yield a matching directory before descent fails.

Inode metadata, stored extended attributes and physical mappings remain available where the path can be resolved without these operations. Mapping a file does not enable a later content read. A stored encryption context alone does not set the inode flag. The reader cannot identify ciphertext if the relevant markers have been removed.

Use `ExtFileMetadata.ChangeTimeUtc` for the inode status change time. Check `BirthTimeUtc.HasValue` to distinguish a stored birth time (including the Unix epoch) from an absent field. `CreationTimeUtc` still falls back to the change time. The snapshot describes the resolved inode, including the link itself for final links inspected with the no-follow methods.

`RawUserId` and `RawGroupId` preserve all 32 stored bits without host or namespace mapping. For example, a stored ID of 4294967295 appears as -1 in the signed `UnixInfo` properties. Editing that detached copy leaves the snapshot values unchanged.

The UTC time getters now decode signed seconds, epoch bits and fractions, truncating nanoseconds to 100-nanosecond ticks. If a malformed fraction exceeds 999,999,999 nanoseconds, its whole second carries into the timestamp. `GetCreationTimeUtc` returns the recorded birth time, including a stored Unix epoch. When an inode has no birth-time field, the getter retains the historical fallback to the last inode change time (ctime).

Volume labels are read from the 16-byte superblock field up to the first zero byte. By default, valid UTF-8 is decoded as UTF-8. If the bytes are invalid UTF-8, the entire label is decoded as Latin-1 to preserve its legacy byte values. An explicitly supplied `FileSystemParameters.FileNameEncoding` takes precedence for the label, including its decoder fallback behavior. The encoding is selected at open time. A strict decoder can throw when reading `VolumeLabel`, while the filesystem can still be opened and its files accessed. The label field has no encoding identifier, so ambiguous byte sequences require an explicit encoding for their intended interpretation.

When the ext4 `metadata_csum` feature is set, opening verifies the primary superblock's CRC-32C and checksum algorithm before interpreting filesystem geometry. An invalid checksum or unknown algorithm raises `IOException`. Detection still recognizes the ext magic. Images without this feature retain the existing checksum-free behavior. The reader does not automatically retry with a backup superblock, repair the image or replay its journal. Group descriptor checksums are also verified before using their addresses when either `metadata_csum` or `gdt_csum` is set. Opening fails on an invalid descriptor checksum, including on read-only images that Linux may allow to mount with a warning. Linux-format inode checksums are verified on inode type lookup and full inode load when `metadata_csum` is set, before interpreting inode metadata. Name-only listing does not load child inodes. The reader reports invalid inode checksums as `IOException`. External extent blocks are verified using their owning inode checksum seed when `metadata_csum` is set, before decoded mappings are used for reads or physical allocation queries. A corrupt visited block raises `IOException`. The inode-resident root is covered by the inode checksum. Allocation-state queries `IsBlockAllocated(long)` and `IsInodeAllocated(long)` read the relevant group bitmap on demand and verify its metadata CRC-32C when enabled. On bigalloc volumes the block query uses the containing allocation unit. Descriptor-checksummed uninitialized groups use their known metadata reservations (block query) or an empty inode bitmap (inode query). These are raw allocation-state queries independent of pathname ownership, inode contents and journal replay. The existing space counters and file mapping operations retain their established behavior.

A live directory name containing a stored NUL or forward slash raises `IOException` before decoding. Valid names containing a backslash, colon or wildcard still use the legacy underscore projection. On checksum-free linear directories, a live record starting at the beginning of a block can use either zero or `0xffff` to occupy that entire block. This compatibility rule does not extend to partial blocks or index fallback scans.

Linear scans skip unallocated ranges identified by the block map. An unwritten allocation raises `IOException`. A nonempty directory file must have at least one valid ordinary data block, which may contain only unused entries. Gaps and former index nodes alone cannot establish an empty listing.

On volumes with `metadata_csum`, lookup in a linear directory verifies each visited leaf through the end of the first matching block. A missing name requires a complete clean search. A duplicate in the visited prefix raises `IOException`. A later duplicate can therefore allow an earlier lookup to succeed while complete enumeration fails. Enumeration validates the entire directory before publishing its entries. A failed scan can be retried.

Some older tools clear the directory index flag while leaving checksummed interior index blocks behind. Enumeration skips recognized, verified former nodes. Individual lookup stops with `IOException` at the first such node, even after listing or opening another link to the same inode. A recursive search can return a matching ordinary directory name beyond that point. Continuing the search raises `IOException` when descent is attempted, even if the directory was opened through another name. Searches that follow symbolic links still require lookup before returning a link.

With `LARGEDIR`, the reader uses the high size word for all inode types and supports a root plus up to two interior index levels. Without it, only regular files use the high word and an index can have at most one interior level. For a three-level index, one operation can visit as many leaf slots as the greater of the directory's logical block count and the maximum two-level fanout for the block size and checksum format. Excessive repeated references raise `IOException`. Complete enumeration requires memory proportional to the routes and names it collects.

Indexed directories use the Htree root's legacy, half-MD4 or TEA hash over folded bytes in folded directories and original bytes elsewhere. Malformed UTF-8 uses its original bytes for routing. The unsigned hash flag takes precedence. With neither signedness flag set the reader uses signed bytes on every platform. With `metadata_csum`, the reader checks each required root, node and leaf. Invalid required metadata raises `IOException`.

Individual lookup probes the selected branch and continues across matching collision boundaries. It validates the whole first matching leaf, including duplicate checks across the visited records. A clean miss requires exhausting the applicable candidates. An unrelated damaged leaf can prevent enumeration while a point lookup still succeeds. For names that can represent several byte sequences, including underscores, replacement characters and custom encodings, the reader checks the complete displayed identity and rejects ambiguity. This can require a full scan on first use. The 255-byte limit applies to the stored name.

Enumeration reads each reached leaf once, applies the lower hash bound of each batch and returns entries in logical block order. A listed name may be unreachable by path. Exact and wildcard directory searches can return it. Recursive descent still requires a successful lookup of the same directory. With a missing path, existence queries return false and opening the file raises `FileNotFoundException`.

On checksum-free volumes, selected index format errors, including unsupported modes and cycles, allow one complete linear scan. A valid minimum-length dotdot record followed by a live ordinary record also permits a complete linear scan when a stale index flag is set; a damaged index root or checksummed volume does not qualify for this additional fallback. Decreasing boundaries can cause enumeration to restart while individual lookup still probes the original slots. In a folded directory, a clean indexed miss can trigger a physical scan for names routed differently by older Unicode implementations. Encoding flag bit 1 disables this compatibility scan. Ordinary case-sensitive directories never retry an indexed miss this way. A required checksum, mapping or I/O failure still stops lookup. Compatibility lookup does not change listing visibility. Repeated misses or off-route hits can each cost a full directory scan.

## Registration

For automatic discovery, register the providers implemented by this package:

```csharp
DiscUtils.Ext.Formats.Register();
```

Direct use of the concrete APIs in this package does not require discovery registration. Each registration call covers only its own assembly. Register `DiscUtils.Core.Formats.Register()` as well when using generic disk opening through the local-file transport, and register other disk/filesystem providers as needed. These registration calls support trimming and Native AOT; this is not a guarantee for every operation in the package.

## Example

```csharp
using System;
using System.IO;
using DiscUtils.Ext;

// The stream starts at the filesystem, not at a whole disk's partition table.
using var stream = File.OpenRead("ext.img");
using var fs = new ExtFileSystem(stream);
foreach (var file in fs.Root.GetFiles())
    Console.WriteLine(file.FullName);
```

## Related packages

- [LTRData.DiscUtils](https://www.nuget.org/packages/LTRData.DiscUtils)
- [LTRData.DiscUtils.Core](https://www.nuget.org/packages/LTRData.DiscUtils.Core)

## Documentation

[Repository and capability matrix](https://github.com/LTRData/DiscUtils) · [Wiki](https://github.com/LTRData/DiscUtils/wiki) · [Migration guide](https://github.com/LTRData/DiscUtils/wiki/Migration-from-DiscUtils-to-LTRData.DiscUtils) · [Format registration and Native AOT](https://github.com/LTRData/DiscUtils/blob/HEAD/docs/native-aot-format-registration.md)
