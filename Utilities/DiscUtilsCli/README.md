# DiscUtilsCli (experimental)

DiscUtilsCli was developed to demonstrate and exercise the ReFS and Windows Data Deduplication readers. It also explores whether a unified CLI could eventually replace some of the existing DiscUtils tools. The existing utilities remain supported, with no deprecation in this contribution.

DiscUtilsCli is not intended for production use. Its commands, supported operations, output, implementation and platform requirements may change without notice. The library packages have their own support and qualification status. Further CLI development and platform qualification are separate work.

## Disk sets and Storage Spaces

Every command that opens an image takes `--disk <path>` (repeatable) for the other disks of a set: Storage Spaces pools, dynamic disks and LVM need every member. Volumes are numbered across the set: the partitions of every disk first, in disk order, then the volumes built from several partitions (Storage Spaces spaces, dynamic volumes, LVM). The partitions a pool or dynamic disk group is made of are not volumes themselves, so they get no number; `info` lists the numbers `--volume` takes.

When the disks belong to Storage Spaces pools, `info` names the space and pool of each space's volume and shows every pool found: its name and id, drives recorded, present and missing, whether it has quorum, and each space with its resiliency, size, status and volume numbers. A status other than healthy is followed by the reason: a missing drive, stale copies, column copies that are not active, copies without an extent, and so on, for the space itself and for its journal or write-back cache. A pool that does not open, and a space that does not open, are shown with the reason. `info --detail` adds the pool's sector sizes and record versions, every drive (the disk it was found on, or missing; usage, media type, size, model and serial number where the drive's record stores them; whether it holds a metadata copy) and each space's columns, copies, interleave, provisioning, allocated size, tiers, journal, dirty-region table and write-back cache. `info` still exits with 0 when no volume holds a file system.

`browse <image> --disk <path> ...` starts the interactive mode on a disk set. Started without arguments, the interactive mode asks for one image; its volume list can then add another disk of the set, or the numbered files beside the image (for example `pool.d1.vhdx` and `pool.d2.vhdx` beside `pool.d0.vhdx`) when there are any, and shows the Storage Spaces pools of the set. The menu of an opened volume shows the pools too.

## Host extraction

The utility reads the source image and publishes each completed file to a host directory. Normal extraction requires an unused output name. Force permits replacing an existing final entry. A failed read or cancellation before publication leaves the previous file intact. Earlier completed files and newly created directories may remain. Extracted files receive their source timestamps where supported. Directories and Linux file creation times use host defaults.

| Host | Current extraction requirements |
| --- | --- |
| Windows | Local drive paths. The implementation opens components relative to directory handles and checks reparse points. UNC destinations are unsupported. |
| Linux x64 and Arm64 | Landlock ABI 3 or later, `openat2`, `/proc/self/fd` and a destination filesystem supporting `O_TMPFILE`. New files and directories use owner-only permissions. |
| macOS, Mono and other unsupported hosts | Extraction is refused. |

The local extraction qualification exercised Linux x64. Further native Windows and Linux Arm64 coverage and adversarial namespace-race testing are deferred. The project targets .NET Framework 4.8, .NET 10 and .NET 11.

The shared Windows device helper also serves DiskClone. Code that referenced the former `DiskClone.UnbufferedNativeStream` executable type requires a source change. Published-library API compatibility covers the library packages.
