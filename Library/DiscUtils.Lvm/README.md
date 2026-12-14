# LTRData.DiscUtils.Lvm

Managed .NET discovery and stream mapping for supported Linux LVM logical volumes and Linux MD RAID 1 members.

Part of the [LTRData DiscUtils fork](https://github.com/LTRData/DiscUtils). Package IDs use `LTRData.DiscUtils`; C# namespaces remain `DiscUtils`.

## Installation

```sh
dotnet add package LTRData.DiscUtils.Lvm
```

## Capabilities

| Capability | Support |
| --- | --- |
| Discover LVM physical / logical volumes | Yes |
| Read supported logical volumes | Linear, multi-stripe, RAID0 and synchronized RAID1 |
| Discover Linux MD arrays | RAID 1 partition members |
| Create / edit LVM or MD metadata | No |

## Usage notes

Supply all referenced physical volumes together. LVM resolves physical volumes by UUID and RAID components by name within their volume group. Only visible logical volumes are listed. Check `LogicalVolumeInfo.Status` before opening a volume. Incomplete, conflicting or unsupported mappings have `Failed` status and include a reason in `TypeAsString`. Malformed metadata can still prevent scanning a volume group.

* A linear volume consists of one or more single-stripe segments. Linear streams may forward writes when the LV and backing storage allow them.
* Multi-stripe segments and plain LVM `raid0` are read-only. The stripe size is expressed in 512-byte sectors. Each member must cover its share of the segment.
* LVM `raid1` is read-only and requires a complete, synchronized mirror with separate metadata and image LVs, dm-raid 1.9 superblock extensions, matching event generations and clean version 4 write-intent bitmaps. Reads use the first validated image. The reader does not compare the data copies or attempt failover, recovery or repair.

Use stable, offline images. Nested RAID, `raid0_meta`, thin volumes, snapshots, degraded arrays and reshaping are unsupported. The separate Linux MD provider discovers RAID 1 partition members. Open the source disks read-only for inspection.

## Registration

For automatic discovery, register the providers implemented by this package:

```csharp
DiscUtils.Lvm.Formats.Register();
```

Direct use of the concrete APIs in this package does not require discovery registration. Each registration call covers only its own assembly. Register `DiscUtils.Core.Formats.Register()` as well when using generic disk opening through the local-file transport, and register other disk/filesystem providers as needed. These registration calls support trimming and Native AOT; this is not a guarantee for every operation in the package.

## Example

```csharp
using System;
using System.IO;
using DiscUtils;

DiscUtils.Core.Formats.Register();
DiscUtils.Lvm.Formats.Register();
using var disk = VirtualDisk.OpenDisk("linux.img", FileAccess.Read);
var volumes = new VolumeManager(disk);
foreach (var volume in volumes.GetLogicalVolumes())
    Console.WriteLine(volume.Identity);
```

## Related packages

- [LTRData.DiscUtils](https://www.nuget.org/packages/LTRData.DiscUtils)
- [LTRData.DiscUtils.Core](https://www.nuget.org/packages/LTRData.DiscUtils.Core)

## Documentation

[Repository and capability matrix](https://github.com/LTRData/DiscUtils) · [Wiki](https://github.com/LTRData/DiscUtils/wiki) · [Migration guide](https://github.com/LTRData/DiscUtils/wiki/Migration-from-DiscUtils-to-LTRData.DiscUtils) · [Format registration and Native AOT](https://github.com/LTRData/DiscUtils/blob/HEAD/docs/native-aot-format-registration.md)
