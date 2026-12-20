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

Includes Unix metadata and file-to-cluster/extent mapping. This is a reader, not a journal-replay, repair or formatting tool; support depends on the filesystem features used by the image.

`Size` is the capacity in bytes after filesystem metadata and any internal journal are excluded. `AvailableSpace` counts all free space, including reserved blocks (Linux `statfs` field `f_bfree`). Linux `df` can show less space available to ordinary users. `UsedSpace` is the difference between `Size` and `AvailableSpace`. For the full filesystem span use `TotalSectors * SectorSize`. The cluster mapping API uses filesystem block numbers even on ext4 with clustered allocation.

## Compatibility change

Opening an image now checks all 32 bits of the ext incompatible feature mask. Earlier versions could open images with unsupported high bits, including `ENCRYPT` and `CASEFOLD`, and return unreliable filenames or file contents. Detection still identifies these images as ext. Opening them throws `IOException` before directory traversal, even if individual files are unencrypted. Unknown compatible and read-only-compatible bits alone do not prevent read-only access.

The UTC time getters now decode signed seconds, epoch bits and fractions, truncating nanoseconds to 100-nanosecond ticks. If a malformed fraction exceeds 999,999,999 nanoseconds, its whole second carries into the timestamp. `GetCreationTimeUtc` returns the recorded birth time, including a stored Unix epoch. When an inode has no birth-time field, the getter retains the historical fallback to the last inode change time (ctime). The public API cannot distinguish this fallback from a recorded birth time.

Volume labels are read from the 16-byte superblock field up to the first zero byte. By default, valid UTF-8 is decoded as UTF-8. If the bytes are invalid UTF-8, the entire label is decoded as Latin-1 to preserve its legacy byte values. An explicitly supplied `FileSystemParameters.FileNameEncoding` takes precedence for the label, including its decoder fallback behavior. The encoding is selected at open time. A strict decoder can throw when reading `VolumeLabel`, while the filesystem can still be opened and its files accessed. The label field has no encoding identifier, so ambiguous byte sequences require an explicit encoding for their intended interpretation.

When the ext4 `metadata_csum` feature is set, opening verifies the primary superblock's CRC-32C and checksum algorithm before interpreting filesystem geometry. An invalid checksum or unknown algorithm raises `IOException`. Detection still recognizes the ext magic. Images without this feature retain the existing checksum-free behavior. The reader does not automatically retry with a backup superblock, repair the image or replay its journal. Group descriptor checksums are also verified before using their addresses when either `metadata_csum` or `gdt_csum` is set. Opening fails on an invalid descriptor checksum, including on read-only images that Linux may allow to mount with a warning. Linux-format inode checksums are verified on inode type lookup and full inode load when `metadata_csum` is set, before interpreting inode metadata. Name-only listing does not load child inodes. The reader reports invalid inode checksums as `IOException`. External extent blocks are verified using their owning inode checksum seed when `metadata_csum` is set, before decoded mappings are used for reads or physical allocation queries. A corrupt visited block raises `IOException`. The inode-resident root is covered by the inode checksum. Allocation-state queries `IsBlockAllocated(long)` and `IsInodeAllocated(long)` read the relevant group bitmap on demand and verify its metadata CRC-32C when enabled. On bigalloc volumes the block query uses the containing allocation unit. Descriptor-checksummed uninitialized groups use their known metadata reservations (block query) or an empty inode bitmap (inode query). These are raw allocation-state queries independent of pathname ownership, inode contents and journal replay. The existing space counters and file mapping operations retain their established behavior.

On volumes with `metadata_csum`, lookup in a linear directory verifies each visited leaf through the end of the first matching block. A missing name requires a complete clean search. A duplicate in the visited prefix raises `IOException`. A later duplicate can therefore allow an earlier lookup to succeed while complete enumeration fails. Enumeration validates the entire directory before publishing its entries. A failed scan can be retried.

Some older tools clear the directory index flag while leaving checksummed interior index blocks behind. Enumeration skips recognized, verified former nodes. Individual lookup stops with `IOException` at the first such node, even after listing or opening another link to the same inode. A recursive search can return a matching ordinary directory name beyond that point. Continuing the search raises `IOException` when descent is attempted, even if the directory was opened through another name. Searches that follow symbolic links still require lookup before returning a link.

Indexed directories are enumerated in logical block order using only leaves reached from the Htree. A repeated leaf is read once. With `metadata_csum`, the reader verifies the root, interior nodes and reached leaves. A checksum failure raises `IOException`. On checksum-free volumes, selected index format errors, including unsupported hash modes and cycles, allow one complete linear scan. I/O errors do not trigger recovery. Individual indexed lookups currently use the same complete listing, so a damaged reachable sibling can prevent lookup. Hash-directed lookup and Linux hash-based filtering are not implemented.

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
