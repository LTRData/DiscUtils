# LTRData.DiscUtils.DeduplicationRole

Reads files optimized by the **Windows Server Data Deduplication** role. NTFS and ReFS provide transparent read access. Explicit reconstruction needs the file’s deduplication reparse data, its stored stream and access to its chunk store. **Read-only.**

Part of the [LTRData DiscUtils fork](https://github.com/LTRData/DiscUtils). Package IDs use `LTRData.DiscUtils`; C# namespaces remain `DiscUtils`.

## What Data Deduplication does to a file

When the role optimizes a file, Windows moves its data into a chunk store under `System Volume Information\Dedup\ChunkStore\{GUID}.ddp` and
leaves a sparse stub with a reparse point (tag `IO_REPARSE_TAG_DEDUP`, `0x80000013`). The stub can contain locally written or recalled data. Its sparse holes read as zeros on raw access. A logical read combines the local ranges with data from the chunk store.

The pinned [Windows fixture dataset](https://github.com/LTRData/Test-Fixtures/tree/52dc653e3c985b43495be41fd823ea47fec600c3) includes independently optimized Server 2025 NTFS and ReFS images. Materialize Git LFS objects with `git lfs pull` and set `DISCUTILS_DATASET` to the checkout's `dataset` directory.

## Capabilities

| Capability | Support |
| --- | --- |
| Reparse data (property blocks `FeRp`/`DdRp`, the short form) | Yes, checked against their CRC-32 |
| Stream maps, data chunks, the redirection table of moved stream maps | Yes |
| Chunk compression: none, LZNT1, XPRESS, XPRESS Huffman | Yes, with the DiscUtils decoders |
| Locally stored and recalled data | Yes: the blocks the recall bitmap marks, else the stub's `SparseStream.Extents`; bytes past the deduplicated size from the stub |
| Verification of chunk hashes (SHA-512) and record checksums (CRC-64) | Yes, can be turned off |
| Recall bitmap (`RbRp`, partly recalled files; bitmap type 0) | Yes: one bit per 2^`RbRp[1]` bytes (4 KiB on the lab image), checked against its CRC-32. Refused: bitmap pages on disk (depth 1, 2), the volume-default block size (shift 0), the legacy form, bitmap type 1 |
| Optimizing files, writing to the chunk store, garbage collection | No |

## Usage

**NTFS and ReFS read optimized files by themselves**: `NtfsFileSystem` and `ReFsFileSystem` use this library when a deduplicated file is
opened for reading (`NtfsOptions.ReadDeduplicatedFiles` and `ReFsFileSystemOptions.ReadDeduplicatedFiles`, both on by default). With the
option off they return the physical stub, including its locally stored or recalled ranges. Both implement `IDedupAwareFileSystem`, so
`DedupFileSystemReader` returns what they open as it is when the option is on, and reads the chunk store itself when it is off.

For explicit reconstruction, `DedupFileSystemReader` uses `IWindowsFileSystem.GetReparsePoint` on a `DiscFileSystem`. The filesystem must expose the stored stream and allow the reader to enumerate and open the volume’s chunk-store files. Without a supported recall bitmap, reconstruction uses the stub’s sparse extents to identify local ranges. A filesystem without `IWindowsFileSystem` supplies its ordinary stream contents.

```csharp
using DiscUtils.DeduplicationRole;

// fs: an NtfsFileSystem (or another DiscFileSystem that implements IWindowsFileSystem).
using var reader = new DedupFileSystemReader(fs);

if (reader.IsDeduplicated(@"Shares\big.iso"))
    Console.WriteLine("optimized by Data Deduplication");

// The content as Windows reads it; a file that is not optimized opens as stored.
using var data = reader.OpenRead(@"Shares\big.iso");
```

## Ownership and read failures

Keep one reader per volume and serialize access to it and its streams. The reader borrows the filesystem or `IDedupSource`. The caller owns each returned stream. Close the consumer streams first, then the reader, filesystem and backing volume in that order. On a mount that already handles deduplication, `DedupFileSystemReader.OpenRead` passes the filesystem stream to the caller. Disposing that wrapper leaves the stream with the caller.

For a custom chunk store, implement `IDedupSource` and call `DedupReader.Open(reparseData, stub)` with the bytes after the 8-byte reparse header. This call takes ownership of the stub, including if initialization fails. Each reconstructed stream owns its stub and last decoded chunk. The reader owns the shared container handles and redirection tables. Disposing it invalidates reads through its reconstructed streams. Independently opened streams can be closed in any order.

An absent container in the directory listing, invalid stream map, bad checksum or malformed compressed chunk raises `DedupFormatException`. An unsupported compression method or layout raises `NotSupportedException`. Underlying I/O errors propagate, including premature end of a stub or container. Failed reads do not install a decoded chunk in the consumer's cache. The reader can retry a missing container or reopen a handle after a record read fails. Disabling checksum verification explicitly skips the associated integrity checks.

## Tested

- Synthetic containers, stream maps and the redirection table, and damaged reparse data and chunks (`Tests/LibraryTests/DeduplicationRole`).
- The chunk decoders against Windows' own compressor (`Tests/LibraryTests/Compression`).
- A Windows Server 2025 ReFS volume with deduplicated files (lab image `w2025-dedup` in the ReFS dataset): every optimized file read on
  the ReFS volume, and on an NTFS volume built from it (the chunk store, the sparse stubs and the reparse points copied), matches the content
  Windows reports, both through `DedupFileSystemReader` and through `NtfsFileSystem.OpenFile`.
- On the Windows Server 2025 NTFS `w2025-dedup` image, all ten optimized unnamed streams and the named data stream match the lengths and SHA-256 hashes in the Windows manifest. The test exercises transparent NTFS access and explicit generic reconstruction. Set `DISCUTILS_DATASET` to the Test-Fixtures `dataset` directory to run both filesystem fixtures.

## Provenance

The code is an independent implementation written for this project; it contains no source code from other projects. It was split out of the
ReFS reader (`DiscUtils.ReFs`).

The format knowledge comes from these sources:

- **Microsoft's published specifications:** the reparse tag `IO_REPARSE_TAG_DEDUP` and the reparse point buffer ([MS-FSCC]), and the LZNT1,
  XPRESS and XPRESS Huffman chunk compression ([MS-XCA], through the DiscUtils decoders).
- **Standard algorithms:** CRC-32, CRC-64 (NVMe polynomial) and SHA-512.
- **Interoperability facts:** Microsoft does not document the chunk store layout (containers, stream maps, the redirection table). Its
  record layouts were described from the publicly available readers ntfs-3g-dedup-plugin and DedupInspector, which are credited here as
  references.
- **Observation:** every layout detail the reader relies on was checked against volumes deduplicated by Windows Server 2025. The reader's
  output was compared with the file content Windows returns.
