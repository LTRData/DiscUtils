# LTRData.DiscUtils.Xfs

Managed .NET support for reading XFS filesystems, including file contents and filesystem metadata.

Part of the [LTRData DiscUtils fork](https://github.com/LTRData/DiscUtils). Package IDs use `LTRData.DiscUtils`; C# namespaces remain `DiscUtils`.

## Installation

```sh
dotnet add package LTRData.DiscUtils.Xfs
```

## Capabilities

| Capability | Support |
| --- | --- |
| Read files and directories | Yes |
| Create a filesystem | No |
| Modify an existing filesystem | No |

## Usage notes

Includes Unix metadata and file allocation extents. The implementation does not format, repair or modify XFS volumes.

## Registration

For automatic discovery, register the providers implemented by this package:

```csharp
DiscUtils.Xfs.Formats.Register();
```

Direct use of the concrete APIs in this package does not require discovery registration. Each registration call covers only its own assembly. Register `DiscUtils.Core.Formats.Register()` as well when using generic disk opening through the local-file transport, and register other disk/filesystem providers as needed. These registration calls support trimming and Native AOT; this is not a guarantee for every operation in the package.

## Example

```csharp
using System;
using System.IO;
using DiscUtils.Xfs;

// The stream starts at the filesystem, not at a whole disk's partition table.
using var stream = File.OpenRead("xfs.img");
using var fs = new XfsFileSystem(stream);
foreach (var file in fs.Root.GetFiles())
    Console.WriteLine(file.FullName);
```

## File extents

File reads return zeroes for holes and unwritten allocations. `PathToExtents` includes unwritten allocations at their absolute physical byte offsets and omits holes. Raw bytes at those offsets can differ from file contents. Both inode and B-tree records follow Linux v6.12 `xfs_bmbt_disk_get_all` (one state bit and a 54-bit file offset).

Version 3 inodes with NREXT64 use the large data and attribute extent counts defined by Linux v6.12 `xfs_dinode`. Inline data extent records must fit within the data fork.

Logical reads ignore allocations entirely beyond EOF, even if converting their starting block to a byte offset would overflow. Physical reporting retains those allocations. The reader does not replay the XFS log. Dirty volumes can return stale on-disk contents and mappings that differ from a recovered mount.

The reader only has access to the main data device. Opening the contents of a realtime file or requesting its physical allocations throws `NotSupportedException`. Metadata and ordinary files on the same volume remain accessible. The realtime inheritance flag on a directory does not mark its own data as realtime.

## Related packages

- [LTRData.DiscUtils](https://www.nuget.org/packages/LTRData.DiscUtils)
- [LTRData.DiscUtils.Core](https://www.nuget.org/packages/LTRData.DiscUtils.Core)

## Documentation

[Repository and capability matrix](https://github.com/LTRData/DiscUtils) · [Wiki](https://github.com/LTRData/DiscUtils/wiki) · [Migration guide](https://github.com/LTRData/DiscUtils/wiki/Migration-from-DiscUtils-to-LTRData.DiscUtils) · [Format registration and Native AOT](https://github.com/LTRData/DiscUtils/blob/HEAD/docs/native-aot-format-registration.md)
