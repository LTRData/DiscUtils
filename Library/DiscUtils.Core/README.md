# LTRData.DiscUtils.Core

Common .NET disk, filesystem, partition and volume abstractions for DiscUtils, including raw disks and format-discovery infrastructure.

Part of the [LTRData DiscUtils fork](https://github.com/LTRData/DiscUtils). Package IDs use `LTRData.DiscUtils`; C# namespaces remain `DiscUtils`.

## Installation

```sh
dotnet add package LTRData.DiscUtils.Core
```

## Capabilities

| Capability | Support |
| --- | --- |
| Common disk / filesystem APIs | VirtualDisk, DiscFileSystem and related abstractions |
| Raw disk content | Read, create and write |
| BIOS/MBR and GPT partition tables | Read, initialize and modify |
| Discovery infrastructure | Disk, filesystem, transport, logical volume and reconstructed disk providers |

## Usage notes

Includes partition/volume discovery, Windows dynamic-volume mapping and file transport. Core does not contain the NTFS, FAT, ISO, VHD or other individual format implementations; reference those packages separately. Register Core for generic RAW disk and local-file transport access. Filesystem constructors generally expect a volume stream, not a whole partitioned disk.

When opening a raw image with a known logical sector size, pass the geometry to `DiscUtils.Raw.Disk`, for example `Geometry.FromCapacity(stream.Length, 4096)` for a 4 KiB logical sector. DiscUtils can infer the size from a GPT header, but an MBR alone does not record it. Opening preserves the stream length. `Disk.Initialize` rounds the requested capacity up to a whole logical sector, using 512 bytes when the geometry is omitted.

An implementation of `IFileSystemWithEnumerationOptions` built for an older target can load on a host with `EnumerationOptions`. The options overloads throw `NotSupportedException` unless the implementation supplies them. The original enumeration methods remain available.

## Block compression

Use the static methods for independent operations on caller-owned input and output buffers. They keep decoding state local to the call and can run concurrently with separate buffers. All three decoders default to Windows mode. Pass the corresponding mode enum for strict decoding. The modes describe tested differences between Windows and [MS-XCA](https://learn.microsoft.com/openspecs/windows_protocols/ms-xca).

| Operation | Buffer and result |
| --- | --- |
| `XpressHuffman.TryDecompress` | Pass the exact uncompressed length as the destination. It decodes successive 64 KiB blocks. Both counts report progress, including words read ahead. Windows mode accepts the single one-bit-symbol table and checks complete trailing tables. |
| `XpressLz77.TryDecompress` | Reads through the end marker. The returned size may be smaller than the destination. Windows mode rejects a marker-only stream and strict mode accepts it. `XpressLz77.Decompress` requires an exact fit and throws `InvalidDataException` on malformed data or a size mismatch. |
| `LZNT1.TryDecompressBlock` | Reports the decoded prefix length. Windows mode can pad short intermediate chunks to 4096 bytes and ignores the header signature. Strict mode validates the signature and rejects short intermediate chunks when the next chunk is needed. |
| `LZNT1.TryCompressBlock` | Encodes standard 4096-byte chunks. Use the returned prefix for `Compressed`. `AllZeros` and `Incompressible` have no encoded payload. |

A failed decode can leave a written prefix. Check the Boolean result and the expected decoded length before using the output. The mode enums document differences at output boundaries, end markers and invalid tables. Windows compatibility covers the behaviors exercised by the native comparison tests.

Each `Default` or `WindowsCompatible` selector on these three codecs creates an independently configurable Windows-mode instance. Retain the instance when using `IBlockDecompressor` repeatedly. XPRESS uses the mode supplied to its constructor for interface calls. Its interface block-size property has no effect on decoding. Configure instances before sharing them and give each active operation separate buffers.

The instance methods on `LZNT1` preserve historical encoding chunk sizes from 1 through 4096. Its `BlockSize` applies only to encoding. Smaller intermediate chunks can decode with padding on Windows, so use 4096 for interoperable multi-chunk streams. NTFS always writes standard chunks with the built-in codec. A mount passes its cluster size to an external compressor before encoding.

## Registration

For automatic discovery, register the providers implemented by this package:

```csharp
DiscUtils.Core.Formats.Register();
```

Direct use of the concrete APIs in this package does not require discovery registration. Each registration call covers only its own assembly. Register `DiscUtils.Core.Formats.Register()` as well when using generic disk opening through the local-file transport, and register other disk/filesystem providers as needed. These registration calls support trimming and Native AOT; this is not a guarantee for every operation in the package.

## Example

```csharp
using System;
using System.IO;
using DiscUtils;

DiscUtils.Core.Formats.Register();
using var disk = VirtualDisk.OpenDisk("disk.img", FileAccess.Read);
var volumes = new VolumeManager(disk);
foreach (var volume in volumes.GetLogicalVolumes())
    Console.WriteLine(volume.Identity);
```

## Reconstructed disks

Call `VolumeManager.GetLogicalDisks()` when a registered provider can assemble whole disks
from members. It returns an empty array for ordinary images. Use `GetLogicalVolumes()` to
find volumes, including those mapped by volume-only providers such as LVM.

```csharp
// Register the provider first. The caller owns both member disks.
var manager = new VolumeManager(firstMember);
manager.AddDisk(secondMember);
foreach (var info in manager.GetLogicalDisks())
{
    Console.WriteLine($"{info.Identity} {info.Status} {info.Description}");
    if (info.Status == LogicalDiskStatus.Failed)
    {
        continue;
    }

    using var reconstructed = info.OpenDisk();
    // Work with reconstructed.Content, reconstructed.Partitions or another VolumeManager.
}
```

Each open returns a new view. Dispose all views before the member disks. Adding another
member invalidates cached discovery. Query again to see the new set. Existing descriptors
continue to describe the earlier set.

## Related packages

- [LTRData.DiscUtils.Streams](https://www.nuget.org/packages/LTRData.DiscUtils.Streams)
- [LTRData.DiscUtils.Containers](https://www.nuget.org/packages/LTRData.DiscUtils.Containers)
- [LTRData.DiscUtils.FileSystems](https://www.nuget.org/packages/LTRData.DiscUtils.FileSystems)

## Documentation

[Repository and capability matrix](https://github.com/LTRData/DiscUtils) · [Wiki](https://github.com/LTRData/DiscUtils/wiki) · [Migration guide](https://github.com/LTRData/DiscUtils/wiki/Migration-from-DiscUtils-to-LTRData.DiscUtils) · [Format registration and Native AOT](https://github.com/LTRData/DiscUtils/blob/HEAD/docs/native-aot-format-registration.md)

## Atomic rename

An optional `IRenameFileSystem` accepts exact source and destination paths within one filesystem. `RenameOptions.None` moves the entry and replaces a compatible destination atomically. `NoReplace` requires an absent destination and `Exchange` swaps two existing entries. Advanced modes can return `Unsupported`. Combined flags are invalid.

```csharp
if (fileSystem is IRenameFileSystem atomic)
{
    var result = atomic.Rename(source, destination, RenameOptions.NoReplace);
    switch (result)
    {
        case RenameResult.Success:
            // Publish the new binding.
            break;
        case RenameResult.NoChange:
            // The original bindings are still valid.
            break;
        default:
            // Report the result and handle unknown outcomes conservatively.
            break;
    }
}
```

A defined refusal leaves entries, data and open handles unchanged. A successful operation preserves every open object's identity, including a displaced destination. Atomic visibility applies to observers using the provider. Crash durability depends on storage. An unexpected I/O exception, `Unknown` or an unrecognized result requires inspection before assuming which names survived. Avoid retrying through another move operation. Existing providers continue to expose their ordinary move methods. This release adds the contract with a test implementation only.
