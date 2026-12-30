# LTRData.DiscUtils.Ntfs

Managed .NET implementation for reading, formatting and modifying NTFS filesystems, including NTFS-specific file metadata.

Part of the [LTRData DiscUtils fork](https://github.com/LTRData/DiscUtils). Package IDs use `LTRData.DiscUtils`; C# namespaces remain `DiscUtils`.

## Installation

```sh
dotnet add package LTRData.DiscUtils.Ntfs
```

## Capabilities

| Capability | Support |
| --- | --- |
| Read files and directories | Yes |
| Create / format a filesystem | Yes |
| Modify files and directories | Yes, with a writable backing stream |
| Generic access rights on inherited ACEs | Maps generic read, write, execute and all access to file rights on effective ACEs. Inherit-only ACEs retain the generic mask. Explicit descriptors and creator SIDs are unchanged. |
| NTFS `$LogFile` journal analysis and recovery | Yes, for supported records and safe recovery states |
| WOF-compressed files (`compact /exe`: XPRESS 4K/8K/16K, LZX) | Read, decompressed transparently; WIM-backed (WIMBoot) files read as their stubs |
| Files optimized by Windows Server Data Deduplication | Transparent read-only access to the unnamed stream through `LTRData.DiscUtils.DeduplicationRole`. Set `NtfsOptions.ReadDeduplicatedFiles` to `false` for raw stub access |

## Usage notes

Supports alternate data streams, security descriptors, reparse points, hard links and allocation metadata through NTFS-specific APIs. Formatting is available through NtfsFileSystem.Format. Support for these APIs does not imply support for every Windows NTFS feature.

When creating entries without an explicit security descriptor, directories inherit container-inheritable ACEs and carry object-only ACEs as inherit-only for descendant files. Files receive effective object-inheritable ACEs. No-propagate entries stop at the immediate child. Creating an existing directory leaves its security descriptor unchanged.

### Files optimized by Data Deduplication

| Operation on an existing optimized file | Default NTFS behavior |
| --- | --- |
| Open or open-or-create the unnamed stream for reading | Read reconstructed data |
| Open the unnamed stream for write or read/write, create, truncate or append | Reject before changing the file |
| Create a new file at the same name | Report that the file exists |
| Open a named data stream | Apply ordinary NTFS access and mode rules |
| Copy an optimized source with `CopyFile`, or overwrite an optimized destination with a copy or move | Reject before copying physical attributes or replacing the destination |
| Delete an optimized file, including through recursive directory deletion | Reject while transparent handling is enabled |
| Change the sparse or compressed attribute of an optimized file | Reject the representation change |

`ReadDeduplicatedFiles = false` exposes the physical stub, including locally stored or recalled ranges. Raw reads of holes return zeros. Raw writes, edits to reparse points, and direct access to the chunk store require the caller to manage consistency. DiscUtils does not implement rehydration, chunk reference-count maintenance or garbage collection. Rename and hard-link APIs use ordinary NTFS namespace semantics. Their interaction with the Windows deduplication service has not been qualified.

The Windows Server 2025 NTFS fixture provides independent checks of ten optimized unnamed streams and an alternate stream against Windows lengths and SHA-256 hashes. The transplanted chunk-store test is additional coverage.

### NTFS journal recovery

DiscUtils can inspect the NTFS `$LogFile` journal after an unclean shutdown and replay supported metadata changes. `NtfsJournal.Analyze(volumeStream)` reports the recovery state without writing; `NtfsFileSystem.JournalInfo` describes what happened when opening a filesystem.

- **Default writable open:** `new NtfsFileSystem(stream)` refuses a journal requiring recovery or reset, or one it cannot safely interpret. It does not automatically change the volume.
- **Default read-only open:** supported journal changes are replayed in memory, leaving the source unchanged. If recovery is unsupported, the filesystem opens without replay and `JournalInfo.Status` reports `Unsupported`; callers must not assume its metadata is current.
- **Explicit recovery:** `new NtfsFileSystem(stream, NtfsJournalMode.Replay)` or `NtfsJournal.Replay(stream)` performs supported persistent recovery on a writable stream. `NtfsJournalMode.Refuse` rejects volumes requiring recovery; `Ignore` bypasses journal handling and can expose stale metadata.

**Limitations:** Persistent replay is not atomic and is refused when metadata undo is required; such undo is supported only in memory. The hibernation check covers local evidence, not suspended Windows installations holding the volume from elsewhere. Before persistent replay, ensure the volume is offline and exclusively owned. The `SparseStream.Flush(true)` durability barriers depend on the runtime, all stream wrappers and the underlying storage honoring them.

See [recovery and undo qualification](../../docs/ntfs-journal-recovery-qualification.md), [hibernation safeguards](../../docs/ntfs-journal-hibernation.md) and [replay durability](../../docs/ntfs-journal-replay-durability.md).

## Registration

For automatic discovery, register the providers implemented by this package:

```csharp
DiscUtils.Ntfs.Formats.Register();
```

Direct use of the concrete APIs in this package does not require discovery registration. Each registration call covers only its own assembly. Register `DiscUtils.Core.Formats.Register()` as well when using generic disk opening through the local-file transport, and register other disk/filesystem providers as needed. These registration calls support trimming and Native AOT; this is not a guarantee for every operation in the package.

## Example

```csharp
using System.IO;
using DiscUtils.Ntfs;

// An existing NTFS volume image, starting at the filesystem boot sector.
using var image = File.Open("ntfs.img", FileMode.Open, FileAccess.ReadWrite);
// A writable open requires a clean journal by default; recovery needs explicit opt-in.
using var fs = new NtfsFileSystem(image);
fs.CreateDirectory("Reports");
using var file = fs.OpenFile(@"Reports\hello.txt", FileMode.Create, FileAccess.Write);
using var writer = new StreamWriter(file);
writer.WriteLine("Hello from DiscUtils!");
```

## Related packages

- [LTRData.DiscUtils](https://www.nuget.org/packages/LTRData.DiscUtils)
- [LTRData.DiscUtils.Core](https://www.nuget.org/packages/LTRData.DiscUtils.Core)

## Documentation

[Repository and capability matrix](https://github.com/LTRData/DiscUtils) · [Wiki](https://github.com/LTRData/DiscUtils/wiki) · [Migration guide](https://github.com/LTRData/DiscUtils/wiki/Migration-from-DiscUtils-to-LTRData.DiscUtils) · [Format registration and Native AOT](https://github.com/LTRData/DiscUtils/blob/HEAD/docs/native-aot-format-registration.md)

## Open files and alternate data streams

Operations on one filesystem instance must be serialized, including operations
on different streams. An open data stream follows its file across rename and
removal of a hard link when another link survives. Removing the final link to
an open file throws an `IOException`. This also applies to an overwrite by copy
or move and to a recursive delete. Removing an open alternate data stream
throws while other alternate streams remain independently removable. Close the
relevant handles before retrying. Logical WOF readers also keep their
compressed payload open. Writable materialization and payload deletion require
those readers and any direct payload handles to be closed first.

Flush and close streams before disposing the filesystem. Disposing the filesystem
retires its outstanding handles and inspection views. A subsequent handle close
releases its resources without publishing metadata. The filesystem does not
implement deferred deletion after the last unlink or rollback of a partially
completed backing write.
