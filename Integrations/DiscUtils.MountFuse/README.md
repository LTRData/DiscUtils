# LTRData.DiscUtils.MountFuse

FUSE integration for exposing DiscUtils filesystem implementations on platforms supported by LTRData.FuseDotNet.

Part of the [LTRData DiscUtils fork](https://github.com/LTRData/DiscUtils). Package IDs use `LTRData.DiscUtils`; C# namespaces remain `DiscUtils`.

## Installation

```sh
dotnet add package LTRData.DiscUtils.MountFuse
```

## Requirements and behavior

- A FUSE environment supported by [LTRData.FuseDotNet](https://www.nuget.org/packages/LTRData.FuseDotNet), including its native FUSE dependency and mount permissions. The adapter references FuseDotNet 3.x.
- An opened DiscUtils `IFileSystem` and its format package. Framework compatibility alone does not establish native FUSE support on a particular operating system.
- File writes require a writable filesystem and backing stream, supported adapter operations and suitable mount permissions.

## Adapter example

Given an already opened `IFileSystem fileSystem`, create the operations object to pass to a FuseDotNet mount host:

```csharp
using DiscUtils.MountFuse;

using var operations = new FuseDiscUtils(fileSystem, FuseDiscUtilsOptions.None);
// Pass operations to your FuseDotNet mount host and keep it alive until unmounted.
```

Constructing the adapter does not mount a filesystem. Configure the mount point and lifetime through FuseDotNet and keep the underlying filesystem/streams alive until unmounted. `AccessCheck` currently throws `NotImplementedException`; several callbacks, including link creation, are not implemented. Filesystem capabilities are an upper bound on what the mounted view can expose.

No adapter format registration is needed. Register storage providers separately only if using DiscUtils automatic detection. This package omits the net46 target used by many other DiscUtils projects.

For a complete command-line mount host built against this adapter, see [DiscUtilsFs](../../Utilities/DiscUtilsFs/README.md).

## Related packages

- [LTRData.DiscUtils](https://www.nuget.org/packages/LTRData.DiscUtils)
- [LTRData.DiscUtils.Core](https://www.nuget.org/packages/LTRData.DiscUtils.Core)

## Documentation

[Repository and capability matrix](https://github.com/LTRData/DiscUtils) · [Wiki](https://github.com/LTRData/DiscUtils/wiki) · [Migration guide](https://github.com/LTRData/DiscUtils/wiki/Migration-from-DiscUtils-to-LTRData.DiscUtils) · [Format registration and Native AOT](https://github.com/LTRData/DiscUtils/blob/HEAD/docs/native-aot-format-registration.md)

## Migrating to FuseDotNet 3.x

Ordinary callers can keep the construction example above. Update the MountFuse package, restore and rebuild the host and all plug-ins together with the matching DiscUtils.Core package. Deploy a consistent set of assemblies. A 2.x adapter can fail to load against FuseDotNet 3.x. Direct consumers should align references on `LTRData.FuseDotNet` 3.x and review the [upstream migration guide](https://github.com/LTRData/FuseDotNet/blob/master/docs/migrating-to-3.0.md). The project floats on `3.*`. The package records the resolved minimum (3.0.0 for the initial build). Use a compatible 3.x graph even if NuGet accepts a higher major.

Pass the executable name as the first argument. Catch `FuseMountException` from `Mount` and inspect `Result`. Compare `CallMain` with `FuseMainResult.Success`. These are libfuse exit statuses. Linux and FreeBSD require a compatible libfuse3, device access and mount/unmount permissions. Version 3.0.0 imports `fuse3` directly, so supply a resolvable library or runtime mapping. Check the native ABI for 32-bit time limits.

Existing concrete callback signatures remain available. Use `IFuseOperations` for flagged rename, configuration and the additional attribute, permission, ownership, size and timestamp overloads. Use the short overload when file information is absent. Treat `FuseFileInfo.Context` as opaque. Pass the original information by reference, release every successful open exactly once and quiesce callbacks before disposal. `LeaveFSOpen` preserves the filesystem after streams close.

## Filesystem semantics

* Give the adapter exclusive control of the filesystem while mounted. It serializes requests, shares compatible opens of the same name and applies append at the current end of the stream. Conflicting opens or mutations can return EBUSY. Writeback caching is disabled.
* On FreeBSD mounts the adapter requests direct I/O for write-only opens and creates. This prevents fusefs from reading a partial block through a write-only handle during append. The kernel can omit the append flag and supply the end offset directly, so this applies to all write-only handles. Standalone callbacks without a negotiated FUSE connection do not need the native file option layout.
* Atomic replacement, NoReplace and Exchange require the optional Core rename interface. Only the test filesystem implements it initially. Existing providers including FAT and NTFS use guarded ordinary moves, reject occupied destinations and refuse flagged requests. Open files may prevent rename, unlink or libfuse hidden-file cleanup. Close affected handles first. Inspect the image and remount after uncertain storage failures.
* Handle operations retain their original streams. Path-based metadata requires a valid binding. Timestamp conversion retains 100 ns precision subject to provider rounding and close-time updates. Updating two timestamps can partially succeed.
* Read-only filesystems reject mutation. Unsupported permission and ownership changes, allocation guarantees and directory sync report errors. File sync forwards stream flush with the durability of the underlying storage. BlockExecute masks execute bits on files and denies execute access requests. Use the native noexec option for mount-wide enforcement.
