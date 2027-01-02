# LTRData.DiscUtils.Fat

Managed .NET implementation for reading, formatting and modifying FAT12, FAT16 and FAT32 filesystems.

Part of the [LTRData DiscUtils fork](https://github.com/LTRData/DiscUtils). Package IDs use `LTRData.DiscUtils`; C# namespaces remain `DiscUtils`.

## Installation

```sh
dotnet add package LTRData.DiscUtils.Fat
```

## Capabilities

| Capability | Support |
| --- | --- |
| Read files and directories | Yes |
| Create / format a filesystem | Yes |
| Modify files and directories | Yes, with a writable backing stream |

## Usage notes

Includes floppy and partition formatting. Select FormatPartition for a partition or FormatFloppy for a floppy image. FAT variant, capacity and geometry constraints apply.

On FAT32 volumes with mirroring disabled, reads and writes use only the active FAT selected by the boot sector. An index outside the declared copies prevents opening the volume. Mirrored volumes read the first table and update dirty sectors in all copies.

Allocation is limited to complete FAT entries backed by clusters in the declared data region. This includes a final FAT12 entry stored in two trailing bytes when its cluster exists.

## Registration

For automatic discovery, register the providers implemented by this package:

```csharp
DiscUtils.Fat.Formats.Register();
```

Direct use of the concrete APIs in this package does not require discovery registration. Each registration call covers only its own assembly. Register `DiscUtils.Core.Formats.Register()` as well when using generic disk opening through the local-file transport, and register other disk/filesystem providers as needed. These registration calls support trimming and Native AOT; this is not a guarantee for every operation in the package.

## Example

```csharp
using System.IO;
using DiscUtils;
using DiscUtils.Fat;

using var image = File.Create("floppy.vfd");
using var fs = FatFileSystem.FormatFloppy(image, FloppyDiskType.HighDensity, "MY FLOPPY  ");
using var file = fs.OpenFile("hello.txt", FileMode.Create, FileAccess.Write);
using var writer = new StreamWriter(file);
writer.WriteLine("Hello from DiscUtils!");
```

## Related packages

- [LTRData.DiscUtils](https://www.nuget.org/packages/LTRData.DiscUtils)
- [LTRData.DiscUtils.Core](https://www.nuget.org/packages/LTRData.DiscUtils.Core)

## Documentation

[Repository and capability matrix](https://github.com/LTRData/DiscUtils) · [Wiki](https://github.com/LTRData/DiscUtils/wiki) · [Migration guide](https://github.com/LTRData/DiscUtils/wiki/Migration-from-DiscUtils-to-LTRData.DiscUtils) · [Format registration and Native AOT](https://github.com/LTRData/DiscUtils/blob/HEAD/docs/native-aot-format-registration.md)


## Open files

Serialize operations on a filesystem instance, including asynchronous operations
and operations on different streams. Each open stream has its own access rights
and position. Open streams for the same file share its content and length, and
follow the file when it is renamed.

Deleting an open file or overwriting it as the destination of a copy or move
throws an `IOException`. Close all streams for the destination before retrying.
Disposing the filesystem invalidates all its open file streams. Flush forwards
to the backing stream. Durability depends on that stream and the storage device.

If a backing write fails during a file move or resize, dispose the filesystem
and inspect the image before resuming writes. The current instance prevents
further file I/O and metadata publication from open streams. Depending on when
the write failed, the image may require repair.
