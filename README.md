# DiscUtils

DiscUtils is a modular .NET library for working with disk images, virtual disks, filesystems, storage protocols and related storage formats.

It provides APIs for opening, inspecting, creating and, where supported, modifying storage images without mounting them through the operating system. Applications can work with complete disks, partitions, filesystems, files and directories using .NET streams and common DiscUtils abstractions.

The core storage implementations are written in C#. Particular codec dependencies can have additional runtime requirements. The repository also contains optional platform integrations and utilities that use operating-system-specific facilities, including Dokan, FUSE and Windows VSS.

## This fork

[LTRData.DiscUtils](https://github.com/LTRData/DiscUtils) is an actively maintained fork of [DiscUtils/DiscUtils](https://github.com/DiscUtils/DiscUtils), descended through [quamotion/DiscUtils](https://github.com/quamotion/DiscUtils) from the original CodePlex project.

This fork focuses on modernizing and optimizing the codebase, improving cross-platform compatibility and making use of current .NET APIs. This includes `Span<T>` and memory-oriented APIs, asynchronous operations in many I/O paths, allocation reductions and lazy enumeration APIs. Some APIs intentionally differ from older DiscUtils releases; see the [migration guide](https://github.com/LTRData/DiscUtils/wiki/Migration-from-DiscUtils-to-LTRData.DiscUtils).

Most library projects currently target .NET Framework 4.6 and 4.8, .NET Standard 2.0 and 2.1, and .NET 8, 9, 10 and 11. Targets are maintained in [Library/Directory.Build.props](Library/Directory.Build.props); integrations and utilities can use a subset. A compatible target framework does not remove platform requirements of native dependencies or utilities.

## Packages

DiscUtils is organized into focused packages so applications can reference the storage formats and functionality they need. Packages share common infrastructure and restore their dependencies transitively. NuGet package names use `LTRData.DiscUtils`; C# namespaces remain `DiscUtils`.

| Package | Purpose |
| --- | --- |
| [LTRData.DiscUtils](Library/DiscUtils/README.md) | Broad library meta-package covering disk images, filesystems, protocols and related storage formats |
| [LTRData.DiscUtils.Containers](Library/DiscUtils.Containers/README.md) | Disk/image container packages, Linux and Windows Storage Spaces volume mapping |
| [LTRData.DiscUtils.FileSystems](Library/DiscUtils.FileSystems/README.md) | Filesystem implementations, including ISO/UDF through OpticalDisk |
| [LTRData.DiscUtils.Transports](Library/DiscUtils.Transports/README.md) | iSCSI, NFS, local-file transport and optical-disc detection |
| [LTRData.DiscUtils.Core](Library/DiscUtils.Core/README.md) | Common disk/filesystem abstractions, RAW disks, partitioning, volumes and discovery infrastructure |
| [LTRData.DiscUtils.Streams](Library/DiscUtils.Streams/README.md) | Sparse streams, buffers, allocation extents and stream composition |
| [LTRData.DiscUtils.VirtualFileSystem](Library/DiscUtils.VirtualFileSystem/README.md) | Composable filesystem trees, TAR/ZIP/CAB readers and a TAR builder |
| [LTRData.DiscUtils.Net](Library/DiscUtils.Net/README.md) | DNS, multicast DNS and service discovery |

Each package directory has its own README with capabilities, usage notes and installation instructions. The meta-package READMEs list their exact direct dependencies and registration scope. Individual format packages are linked in the tables below and available on [NuGet](https://www.nuget.org/packages?q=LTRData.DiscUtils).

Platform integrations are separate packages and are not included by the main library meta-package. Utilities are applications in this repository, not part of those NuGet packages.

## Capability matrix

These tables describe implemented API capabilities, not maturity ratings or support for every feature of a format.

- **Read**: open an existing instance and access the indicated content or metadata.
- **Create**: build a new image, filesystem or structured file.
- **Modify**: change an existing instance through format-aware APIs. For virtual disks this includes writing virtual sector content; it does not imply arbitrary metadata editing, resizing or chain merging.

Creation and modification are distinct: ISO, UDF, SquashFS and XVA can be built as new images while existing images remain read-only. Writable operations also require appropriate backing-stream access. Raw byte writes forwarded by a wrapper do not establish structured format-editing support.

### Filesystems

Filesystem constructors normally expect a stream beginning at the filesystem, such as a partition's content stream, rather than a whole partitioned disk image.

| Filesystem | Read | Create | Modify | Notes |
| --- | :---: | :---: | :---: | --- |
| [Btrfs](Library/DiscUtils.Btrfs/README.md) | Yes | No | No | Subvolumes, Unix metadata and allocation extents; Zstandard decompression is unavailable on net46 |
| [exFAT](Library/DiscUtils.ExFat/README.md) | Yes | Yes | Yes | Formatting and file/directory operations |
| [Ext2 / Ext3 / Ext4](Library/DiscUtils.Ext/README.md) | Yes | No | No | Unix metadata and file-to-cluster/extent mapping |
| [FAT12 / FAT16 / FAT32](Library/DiscUtils.Fat/README.md) | Yes | Yes | Yes | Includes floppy and partition formatting |
| [HFS+](Library/DiscUtils.HfsPlus/README.md) | Yes | No | No | Unix metadata and allocation extents; not APFS |
| [ISO 9660 / Joliet](Library/DiscUtils.Iso9660/README.md) | Yes | Yes | No | CDReader also supports Rock Ridge; CDBuilder builds new images, including bootable-image scenarios |
| [NTFS](Library/DiscUtils.Ntfs/README.md) | Yes | Yes | Yes | Alternate data streams, security metadata and guarded `$LogFile` journal recovery |
| [ReFS 3.x](Library/DiscUtils.ReFs/README.md) | Yes (experimental) | No | No | Alternate data streams, Windows metadata, extended attributes, LZ4/Zstandard compression, checksum verification and opt-in in-memory log replay; used and available space from the mounted checkpoint, excluding the Windows runtime reserve adjustment |
| [Data Deduplication](Library/DiscUtils.DeduplicationRole/README.md) (Windows Server role) | Yes | No | No | Reads files optimized by Data Deduplication from their chunk store; NTFS and ReFS use it transparently when such a file is opened (`DedupFileSystemReader` requires access to reparse data, the stored stream and the volume’s chunk store for explicit reconstruction); LZNT1/XPRESS chunk compression, hash verification |
| [SquashFS](Library/DiscUtils.SquashFs/README.md) | Yes | Yes | No | Separate reader and builder; zlib included, other codecs require callbacks |
| [UDF](Library/DiscUtils.Udf/README.md) | Yes | UDF 2.01 | No | Virtual image builder; size/used/free-space reader properties are not implemented |
| [XFS](Library/DiscUtils.Xfs/README.md) | Yes | No | No | Unix metadata and allocation extents |

NTFS also supports journal analysis and selective recovery after an unclean shutdown. Writable filesystem opens refuse pending recovery by default; read-only opens can replay supported changes in memory. Persistent replay requires explicit opt-in, an offline and exclusively owned volume, and a backing stream with suitable durability guarantees; metadata undo cannot yet be persisted. See the [NTFS package README](Library/DiscUtils.Ntfs/README.md) and [journal durability notes](docs/ntfs-journal-replay-durability.md).

### Archive filesystem views

These adapters expose archive entries through the common filesystem API.

| Format | Read | Create | Modify existing | Notes |
| --- | :---: | :---: | :---: | --- |
| [TAR](Library/DiscUtils.VirtualFileSystem/README.md) | Yes | Yes | No | TarFileSystem reads archives; TarFileSystemBuilder creates new ones; the filesystem view skips symbolic links |
| [CAB](Library/DiscUtils.VirtualFileSystem/README.md) | Yes | No | No | CabFileSystem provides a read-only view of single Microsoft Cabinet files with uncompressed, MSZIP or LZX data; opened file content is decompressed into memory |
| [ZIP](Library/DiscUtils.VirtualFileSystem/README.md) | Yes | No | No | ZipFileSystem provides a read-only view; opened file content is decompressed into memory |

### Disk and image formats

| Format | Read | Create | Modify | Notes |
| --- | :---: | :---: | :---: | --- |
| [RAW](Library/DiscUtils.Core/README.md) | Yes | Yes | Yes | Unstructured virtual sector data; filesystem support is separate |
| [DMG / UDIF](Library/DiscUtils.Dmg/README.md) | Yes | No | No | Read-only UDIF content, including supported compressed data; decoder dependencies vary by target framework |
| [SDI](Library/DiscUtils.Sdi/README.md) | Yes | No | No | Section/blob inspection; section streams may forward raw writes, but no structured image writer |
| [VDI](Library/DiscUtils.Vdi/README.md) | Yes | Yes | Yes | Fixed and dynamic images; differencing creation is not implemented |
| [VHD](Library/DiscUtils.Vhd/README.md) | Yes | Yes | Yes | Fixed, dynamic and differencing disks; parent chains |
| [VHDX](Library/DiscUtils.Vhdx/README.md) | Yes | Yes | Yes | Fixed, dynamic and differencing disks; parent chains |
| [VMDK](Library/DiscUtils.Vmdk/README.md) | Yes | Yes | Yes | Supported layouts and differencing disks; compressed hosted-sparse extents are read-only, single-stream opening has restrictions |
| [WIM](Library/DiscUtils.Wim/README.md) | Yes | No | No | Container with image filesystems, rather than virtual sectors; XPRESS/LZX resources |
| [XVA](Library/DiscUtils.Xva/README.md) | Yes | Yes | No | Existing disks are read-only; VirtualMachineBuilder creates appliances from disk streams |

[OpticalDisk](Library/DiscUtils.OpticalDisk/README.md) also exposes optical-disc sector data as a read-only virtual disk and supplies automatic ISO/UDF filesystem detection. It does not burn physical media.

### Volume and partition support

For this table, Modify means partition/volume **metadata** management. Mapped content streams can forward writes when their backing storage is writable; use read-only source streams for inspection.

| Format / component | Read | Create | Modify | Notes |
| --- | :---: | :---: | :---: | --- |
| [BIOS / MBR partition tables](Library/DiscUtils.Core/README.md) | Yes | Yes | Yes | Discovery, initialization, partition creation and deletion |
| [GPT partition tables](Library/DiscUtils.Core/README.md) | Yes | Yes | Yes | Discovery, initialization, partition creation and deletion |
| [Linux LVM](Library/DiscUtils.Lvm/README.md) | Yes | No | No | Linear segments, read-only multi-stripe, RAID0 and synchronized RAID1 with all members present |
| [Linux MD RAID](Library/DiscUtils.Lvm/README.md) | Yes | No | No | Current discovery is limited to RAID 1 partition members; not an array-management tool |
| [Linux swap](Library/DiscUtils.Swap/README.md) | Header | No | No | Signature and header metadata inspection, not an ordinary file/directory filesystem |
| [Windows Storage Spaces](Library/DiscUtils.StorageSpaces/README.md) | Yes (experimental) | No | No | Simple, mirror, single and dual parity spaces, thin provisioning and tiers from Windows Server 2012 pools onward. Discover whole disks with `GetLogicalDisks()` or their volumes with `GetLogicalVolumes()`. |

Core also includes Windows dynamic-volume discovery and stream mapping for supported layouts. For providers that assemble entire disks, [`VolumeManager.GetLogicalDisks()`](Library/DiscUtils.Core/README.md#reconstructed-disks) exposes those disks independently of volume discovery. Existing volume-only providers contribute no disks.

### Network storage and filesystems

Write access depends on the server, export permissions, credentials and requested access.

| Protocol | Read | Write | Notes |
| --- | :---: | :---: | --- |
| [iSCSI](Library/DiscUtils.Iscsi/README.md) | Yes | Yes | Target/LUN discovery and remote block access through virtual disks |
| [NFS](Library/DiscUtils.Nfs/README.md) | Yes | Yes | NFS v3 client with file/directory operations and transport support |
| [Apple Optical Disc Sharing](Library/DiscUtils.OpticalDiscSharing/README.md) | Yes | No | Remote shared optical media and service discovery |

### Windows structured data

These APIs operate on stored data and do not require mounting the hive in the live Windows Registry.

| Format | Read | Create | Modify | Notes |
| --- | :---: | :---: | :---: | --- |
| [Registry hives](Library/DiscUtils.Registry/README.md) | Yes | Yes | Yes | Key/value edits require consistent bin locations. Supports pending changes from Registry transaction logs |
| [Boot Configuration Data](Library/DiscUtils.BootConfig/README.md) | Yes | Yes | Yes | BCD objects/elements using the Registry hive implementation |

## Integrations

Optional mounting adapters live under [Integrations](Integrations). They require external platform facilities in addition to the NuGet package.

| Package | Platform | Purpose |
| --- | --- | --- |
| [LTRData.DiscUtils.MountDokan](Integrations/DiscUtils.MountDokan/README.md) | Windows with Dokan | Exposes DiscUtils IFileSystem implementations through the Dokan driver |
| [LTRData.DiscUtils.MountFuse](Integrations/DiscUtils.MountFuse/README.md) | FUSE environments supported by LTRData.FuseDotNet | Exposes DiscUtils IFileSystem implementations through FuseDotNet 3.x. Rebuild hosts and plug-ins together. |

The mounted view is constrained by the underlying filesystem, backing-stream access, mount settings and implemented adapter callbacks. An adapter does not make a read-only filesystem writable. See each package README for prerequisites and limitations.

## Utilities

[Utilities](Utilities) contains applications for image creation, conversion, extraction, inspection and diagnostics. The existing command-line utilities remain supported. `DiscUtilsCli` is an experimental tool for exercising the ReFS and Windows Data Deduplication readers and exploring a possible unified CLI. Its commands, output and platform support may change. It is not intended for production use. Library qualification is independent of this experiment.

| Utility | Purpose | Requirements / scope |
| --- | --- | --- |
| [DiskClone](Utilities/DiskClone) | Clone a live physical Windows disk or selected NTFS volumes into a virtual disk image | Windows, administrator privileges and VSS; NTFS source volumes on conventional BIOS/MBR-partitioned disks |
| [VirtualDiskConvert](Utilities/VirtualDiskConvert) | Convert virtual disks between supported input/output formats | Output is limited to formats/layouts with builders |
| [DiskDump](Utilities/DiskDump) | Inspect disks, partitioning and detected filesystems | `-sf` lists files and shows supported space information |
| [VolInfo](Utilities/VolInfo) | Inspect physical and logical volumes, including type and health | Supply all members of a multi-disk volume together |
| [FileExtract](Utilities/FileExtract) | Extract files from supported disk/filesystem images | Depends on the selected format and transport |
| [ISOCreate](Utilities/ISOCreate) | Build an ISO or UDF image from source files | ISO 9660 by default; `-udf` selects UDF 2.01 |
| [DiscUtilsFs](Utilities/DiscUtilsFs/README.md) | Mount virtual disk, filesystem and WIM images; also provides temporary and discard filesystems | Windows with Dokan 2.x; Linux and FreeBSD with FUSE 3. Image mounts default to read-only |
| [DiscUtilsCli](Utilities/DiscUtilsCli/README.md) (experimental) | List, inspect, read and extract files, or browse an image or a disk set interactively; shows Storage Spaces pools and their spaces | Reads source images; extraction writes to a host directory. Targets .NET Framework 4.8, .NET 10 and .NET 11. Windows devices (`\\.\PhysicalDriveN`, `\\.\X:`) need administrator rights; `validate`, `log` and redo-log stepping are ReFS only |

`DiskDump` and `VolInfo` select the disk format from the filename by default. To force a type for all inputs, use a registered identifier such as `-dt RAW` or `-dt Optical`. Run `-help` for the available identifiers. Both tools return a nonzero exit code for an unknown type, a disk that failed to open or a failed logical volume. Missing space information alone does not prevent file listings.

The source tree contains further tools, including BCD, NTFS, VHD and VHDX diagnostics. Consult each utility's help for arguments and restrictions.

## Format registration and Native AOT

Referencing a format package does not register its providers with automatic discovery. Register the providers your application needs during startup:

```csharp
DiscUtils.Core.Formats.Register(); // RAW disks, local-file transport and Core providers
DiscUtils.Vhd.Formats.Register();
DiscUtils.Fat.Formats.Register();
```

Each call covers only its own assembly, not its dependencies. Direct use of concrete APIs, such as constructing CDReader or initializing a VHD, does not require automatic discovery. ISO/UDF detection is registered through `DiscUtils.OpticalDisk.Formats.Register()`; Iso9660 and Udf do not have their own generated entry points.

Meta-packages provide composition helpers; choose the one appropriate to the packages you reference:

```csharp
DiscUtils.Complete.SetupHelper.SetupComplete();
DiscUtils.Containers.SetupHelper.SetupContainers();
DiscUtils.FileSystems.SetupHelper.SetupFileSystems();
DiscUtils.Transports.SetupHelper.SetupTransports();
```

These explicit registration calls are repeatable and compatible with trimming and Native AOT. That guarantee applies to registration, not every operation in every library or integration. No application-side generator or module initializer is required.

Reflection-based registration remains available for dynamic plugin discovery on suitable runtimes:

```csharp
DiscUtils.Setup.SetupHelper.RegisterAssembly(assembly);
```

See [format registration and Native AOT](docs/native-aot-format-registration.md) for registration scope, third-party providers and remaining limitations.

## Examples

Examples use modern C# syntax and local image files. Reference the packages listed for each example; their dependencies supply the shared abstractions. Keep backing streams alive while their filesystem or disk objects are in use.

### Create an ISO

Package: [LTRData.DiscUtils.Iso9660](Library/DiscUtils.Iso9660/README.md).

```csharp
using System.Text;
using DiscUtils.Iso9660;

var builder = new CDBuilder { UseJoliet = true, VolumeIdentifier = "A_SAMPLE_DISK" };
builder.AddFile(@"Folder\Hello.txt", Encoding.UTF8.GetBytes("Hello World!"));
builder.Build("sample.iso");
```

Files can come from byte arrays, local paths or streams. Build overloads can also return or write a stream.

### Extract a file from an ISO

Package: [LTRData.DiscUtils.Iso9660](Library/DiscUtils.Iso9660/README.md).

```csharp
using System.IO;
using DiscUtils.Iso9660;

using var image = File.OpenRead("sample.iso");
using var cd = new CDReader(image, true);
using var file = cd.OpenFile(@"Folder\Hello.txt", FileMode.Open, FileAccess.Read);
using var output = File.Create("Hello.txt");
file.CopyTo(output);
```

Browse the hierarchy through `cd.Root`.

### Create and format a VHD

Packages: [LTRData.DiscUtils.Vhd](Library/DiscUtils.Vhd/README.md) and [LTRData.DiscUtils.Fat](Library/DiscUtils.Fat/README.md).

```csharp
using System.IO;
using DiscUtils;
using DiscUtils.Fat;
using DiscUtils.Partitions;
using DiscUtils.Streams;

using var image = File.Create("mydisk.vhd");
using var disk = DiscUtils.Vhd.Disk.InitializeDynamic(
    image, Ownership.None, 64L * 1024 * 1024);
BiosPartitionTable.Initialize(disk, WellKnownPartitionType.WindowsFat);
using var fs = FatFileSystem.FormatPartition(disk, 0, null);
fs.CreateDirectory(@"TestDir\CHILD");
```

The VHD contains a partition table and a FAT filesystem; browse its files through `fs.Root`.

### Create a virtual floppy

Package: [LTRData.DiscUtils.Fat](Library/DiscUtils.Fat/README.md).

```csharp
using System.IO;
using DiscUtils;
using DiscUtils.Fat;

using var image = File.Create("myfloppy.vfd");
using var floppy = FatFileSystem.FormatFloppy(
    image, FloppyDiskType.HighDensity, "MY FLOPPY  ");
using var file = floppy.OpenFile("hello.txt", FileMode.Create, FileAccess.Write);
using var writer = new StreamWriter(file);
writer.WriteLine("Hello World!");
```

## Building NuGet release artifacts

NuGet package production is initiated by pushing a `publish/*` tag on a commit
that belongs to the default branch, `LTRData.DiscUtils-initial`. For example,
after reviewing and merging a change to that branch:

```sh
git switch LTRData.DiscUtils-initial
git pull --ff-only
git tag -a publish/1.0.89 -m "Prepare DiscUtils 1.0.89 packages"
git push origin publish/1.0.89
```

The [release packaging workflow](.github/workflows/publish-nuget.yml)
builds all projects using .NET 11 SDK tooling on Windows Server 2025,
tests the `net11.0` target, verifies local package READMEs and creates a
complete inventory of `.nupkg` and `.snupkg` files with SHA-256 hashes.
The generated GitHub Actions artifact is named `nuget-unsigned` and is
retained for 30 days. Pull requests that modify the packaging workflow
or package settings also validate the build and inventory.

The tag determines **when** to prepare packages, not their NuGet version.
The version remains defined by `FileVersion` in
[Directory.Build.props](Directory.Build.props) and inherited by all
packable library and integration projects. The release inventory checks
that each package and symbol package has that version and that no
expected package is missing. The `nuget-release-manifest.json` file records
the source commit, tag/ref, package IDs, versions, sizes and unsigned SHA-256
hashes for subsequent local verification.

**This workflow intentionally does not upload packages to NuGet.org.**
NuGet.org requires an author signature using the company's registered
hardware-protected EV certificate. The GitHub artifacts are therefore
unsigned inputs for review and offline signing on the trusted Windows
machine. After signing, separately verify the signed packages and stage
them for an explicitly authorized publication operation. The author
signing key must never be uploaded to GitHub. No `NUGET_KEY` secret or
NuGet.org API key is used by the build workflow.

Download the artifact for the selected release run with GitHub CLI:

```sh
gh run download RUN_ID --repo LTRData/DiscUtils --name nuget-unsigned --dir unsigned
```

Do not publish the unsigned packages: their hashes will change during
author signing, so the build manifest is for identifying the reviewed
**inputs**; a future signing/publishing workflow must independently
validate and record the signed outputs. The complete signed-asset
staging and OIDC upload workflow is intentionally outside this change.

## Repository layout and documentation

Contributors implementing new filesystems or virtual disk formats should read the [implementation guidelines](IMPLEMENTATION_GUIDELINES.md) before starting. They cover the shared architecture, standard interfaces, format registration, compatibility and testing expectations for both human and AI-assisted contributions.

| Directory | Contents |
| --- | --- |
| [Library](Library) | Reusable storage implementations, infrastructure and meta-packages |
| [Integrations](Integrations) | Optional adapters for external/platform facilities |
| [Utilities](Utilities) | Applications built using DiscUtils |
| [SourceGenerators](SourceGenerators) | Build-time provider-registration generator; not a separately published NuGet package |
| [Tests](Tests) | Library, registration, source-generator and Native AOT test projects |
| [docs](docs) | Focused development and architecture documentation |

See the [wiki](https://github.com/LTRData/DiscUtils/wiki), [migration guide](https://github.com/LTRData/DiscUtils/wiki/Migration-from-DiscUtils-to-LTRData.DiscUtils) and package READMEs for further details. When changing a package's capabilities or dependencies, update its local README and the relevant table here. Local package READMEs are checked in and packed as `README.md`; the repository overview is not copied into every package.

To check NuGet documentation after a Release build or pack, run:

```powershell
./tools/Verify-PackageReadmes.ps1
```

The check verifies that every library/integration package declares and contains its local README and matches its project description. Pass `-PackageDirectory` if packages are written outside the repository. The same check runs in CI after the Release build.

## Developer documentation

- [Build and test instructions](BUILD.md)
- [Architecture](ARCHITECTURE.md)
- [Contributing](CONTRIBUTING.md)
- [AI coding agent instructions](AGENTS.md)
