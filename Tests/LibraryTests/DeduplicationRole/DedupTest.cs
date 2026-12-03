using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using DiscUtils.Internal;
using DiscUtils.DeduplicationRole;
using DiscUtils.DeduplicationRole.ChunkStore;
using DiscUtils.DeduplicationRole.Compression;
using DiscUtils.DeduplicationRole.Reparse;
using DiscUtils.DeduplicationRole.Reparse.Enums;
using DiscUtils.DeduplicationRole.Streams;
using DiscUtils.Streams;
using Xunit;

namespace LibraryTests.DeduplicationRole;

/// <summary>Data Deduplication: reparse data, chunk store records and stream maps. The chunk decoders are tested in <c>Compression</c>.</summary>
public class DedupTest
{
    // The reparse data of d\a.bin on the lab image w2025-dedup (Server 2025, ReFS 3.14), after the 8-byte buffer header.
    private const string ReparseHex =
        "0301040146655270A5B3905BFC000000000009000A0004005C0000000A000400580000000C001000600000000B0008007000000006000800780000000500040080000000" +
        "090004008400000000000000000000000D0074008800000000000000010000004BF0E17051E4904A9D19912A2BA408A3FC88CAAEE578DD01000010000000000000000000" +
        "0200000044645270A5838A6774000000000003000A000400280000000E0008002C0000000D00400034000000010000000100000000000100010000000000010000500000" +
        "0100000001000000080800008803000000000000992625F8F0BB5CB9F95CF2EDDEC56830000010000000000000000000000000002608ADE5";

    private static readonly Guid StoreId = new("70E1F04B-E451-4A90-9D19-912A2BA408A3");

    [Fact]
    public void TheReparseDataOfAnOptimizedFileNamesItsChunkStoreAndStreamMap()
    {
        var data = new DedupReparseData(FromHex(ReparseHex));
        Assert.Equal(StoreId, data.StoreId);
        Assert.Equal(0x100000UL, data.FileSize);
        Assert.Equal(Reference(1, 0x10000, 0x5000, 1, 0, 0x100000), Assert.Single(data.Ranges));
    }

    [Fact]
    public void DamagedReparseDataIsRefused()
    {
        var data = FromHex(ReparseHex);
        data[0x70] ^= 1;
        Assert.Throws<DedupFormatException>(() => new DedupReparseData(data));
    }

    [Fact]
    public void ADamagedRedirectionTableFallsBackToItsBackup()
    {
        var first = Encoding.ASCII.GetBytes("plain chunk data ");
        var second = Encoding.ASCII.GetBytes("second");
        var files = Files(first, second, second, streamMapAt: 0x5100);
        var stream = files[@"Stream\00010000.00000001.ccc"];

        // A valid copy of the table at 0x4000, then a primary at 0x3000 that fails its CRC-64.
        Array.Copy(stream, 0x3000, stream, 0x4000, 0x28);
        stream[0x3018] ^= 1;

        using var store = Store(files);
        Assert.Equal(2, store.ReadStreamMap(Reference(7, 0x10000, 0x5000, 1, 0, (ulong)(first.Length + second.Length))).Count());
    }

    [Fact]
    public void AFileReadsFromItsChunksAndFindsAMovedStreamMapThroughTheRedirectionTable()
    {
        var first = Encoding.ASCII.GetBytes("plain chunk data ");
        var second = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("abc", 15)).Substring(0, 43));
        byte[] compressed = [0xFF, 0xFF, 0xFF, 0x1F, (byte)'a', (byte)'b', (byte)'c', 0x17, 0x00, 0x0F, 0x05, 0x17, 0x00];
        var files = Files(first, second, compressed, streamMapAt: 0x5100);
        using var store = Store(files);

        // The reference names 0x5000; the record is at 0x5100 and the Rrtl table says so.
        var chunks = store.ReadStreamMap(Reference(7, 0x10000, 0x5000, 1, 0, (ulong)(first.Length + second.Length))).ToList();
        using var stream = new DedupFileStream(new MemoryStream(new byte[first.Length + second.Length]), store, chunks, first.Length + second.Length);
        using var read = new MemoryStream();
        stream.CopyTo(read);
        Assert.Equal(first.Concat(second).ToArray(), read.ToArray());
    }

    [Fact]
    public void AChunkThatDoesNotMatchItsHashIsRefused()
    {
        var first = Encoding.ASCII.GetBytes("plain chunk data ");
        var second = Encoding.ASCII.GetBytes("second");
        var files = Files(first, second, second, streamMapAt: 0x5000, damageSecondHash: true);
        using var store = Store(files);
        var chunks = store.ReadStreamMap(Reference(7, 0x10000, 0x5000, 1, 0, (ulong)(first.Length + second.Length))).ToList();
        Assert.Equal(first, store.ReadChunk(chunks[0]));
        Assert.Throws<DedupFormatException>(() => store.ReadChunk(chunks[1]));
    }

    [Fact]
    public void ARecordThatFailsItsCrc64IsRefused()
    {
        var first = Encoding.ASCII.GetBytes("plain chunk data ");
        var second = Encoding.ASCII.GetBytes("second");
        var files = Files(first, second, second, streamMapAt: 0x5000);
        files[@"Data\00000001.00000001.ccc"][0x5058] ^= 0xFF; // a byte of the first chunk's payload, its CRC-64 left as it was
        using var store = Store(files);
        var chunks = store.ReadStreamMap(Reference(7, 0x10000, 0x5000, 1, 0, (ulong)(first.Length + second.Length))).ToList();

        Assert.Contains("CRC-64", Assert.Throws<DedupFormatException>(() => store.ReadChunk(chunks[0])).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheReaderRefusesANullSource()
    {
        Assert.Throws<ArgumentNullException>(() => new DedupReader(null!));
    }

    [Fact]
    public void AnOutOfRangeFileTimeInTheReparseDataIsClamped()
    {
        var reparse = FromHex(ReparseHex);
        EndianUtilities.WriteBytesLittleEndian(ulong.MaxValue, reparse, FeRpAt + 0x70); // FeRp property 3, the optimization time

        var data = new DedupReparseData(Reseal(reparse));

        Assert.Equal(StoreId, data.StoreId);
    }

    [Fact]
    public void TheReparseDataOfFormat0x0102IsReadLike0x0103()
    {
        var reparse = FromHex(ReparseHex);
        Assert.Equal(DedupReparseFormat.Properties3, new DedupReparseData(reparse).Format);
        reparse[0] = 0x02;

        var data = new DedupReparseData(Reseal(reparse));

        Assert.Equal(DedupReparseFormat.Properties, data.Format);
        Assert.Equal((StoreId, 0x100000UL), (data.StoreId, data.FileSize));
        Assert.Equal(Reference(1, 0x10000, 0x5000, 1, 0, 0x100000), Assert.Single(data.Ranges));
    }

    [Fact]
    public void TheShortReparseFormatNamesOneRangeForTheWholeFile()
    {
        var reparse = ShortReparse(0x3000);
        var data = new DedupReparseData(reparse);

        Assert.Equal(DedupReparseFormat.Short, data.Format);
        Assert.Equal((StoreId, 0x3000UL), (data.StoreId, data.FileSize));
        Assert.Equal(Reference(7, 0x10000, 0x5000, 1, 0, 0x3000), Assert.Single(data.Ranges));
    }

    [Theory]
    [InlineData(0x0102, 7)] // shorter than the format header and the CRC-32
    [InlineData(0x0201, 0x57)] // the short format, one byte short of its fixed fields
    public void ReparseDataTooShortForItsFormatIsRefused(ushort format, int length)
    {
        var reparse = new byte[length];
        EndianUtilities.WriteBytesLittleEndian(format, reparse, 0);

        var error = Assert.Throws<DedupFormatException>(() => new DedupReparseData(reparse));

        Assert.Contains("reparse data is too short", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AReparseFormatThatIsNotKnownIsNotSupported()
    {
        var reparse = FromHex(ReparseHex);
        reparse[0] = 0x04;

        var error = Assert.Throws<NotSupportedException>(() => new DedupReparseData(Reseal(reparse)));

        Assert.Contains("reparse format 0x0104 is not supported", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRecallBitmapBlockIsReadOnlyForBitmapType0()
    {
        // FeRp property 7 (empty on the ReFS lab file): point it at four bytes of the FeRp block itself, which are no RbRp block.
        var reparse = FromHex(ReparseHex);
        var property = FeRpAt + 0x10 + 7 * 8;
        EndianUtilities.WriteBytesLittleEndian((ushort)13, reparse, property); // Blob
        EndianUtilities.WriteBytesLittleEndian((ushort)4, reparse, property + 2);
        EndianUtilities.WriteBytesLittleEndian(0x5Cu, reparse, property + 4);

        // The lab file's bitmap type is 2 (the file system's allocation): the filter does not use the block, and neither does the reader.
        Assert.Equal(2u, EndianUtilities.ToUInt32LittleEndian(reparse, BitmapTypeAt(reparse)));
        Assert.Null(new DedupReparseData(Reseal(reparse)).RecallBitmap);

        EndianUtilities.WriteBytesLittleEndian(0u, reparse, BitmapTypeAt(reparse));
        var error = Assert.Throws<DedupFormatException>(() => new DedupReparseData(Reseal(reparse)));
        Assert.Contains("RbRp", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BitmapType1IsNotSupported()
    {
        var reparse = FromHex(ReparseHex);
        EndianUtilities.WriteBytesLittleEndian(1u, reparse, BitmapTypeAt(reparse));

        var error = Assert.Throws<NotSupportedException>(() => new DedupReparseData(Reseal(reparse)));

        Assert.Contains("bitmap type 1", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARangeThatDoesNotStartWhereThePreviousOneEndsIsRefused()
    {
        var reparse = FromHex(ReparseHex);
        EndianUtilities.WriteBytesLittleEndian(0x10UL, reparse, 0xF8); // the only range starts at 0x10, not 0

        var error = Assert.Throws<DedupFormatException>(() => new DedupReparseData(Reseal(reparse)));

        Assert.Contains("ranges are not contiguous at byte 16", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RangesThatEndPastTheFileOrNoRangesAtAllAreRefused(bool noRanges)
    {
        var reparse = FromHex(ReparseHex);
        if (noRanges)
        {
            EndianUtilities.WriteBytesLittleEndian((ushort)0, reparse, DdRpAt + 0x10 + 2 * 8 + 2); // DdRp property 2, the range entry, empty
        }
        else
        {
            EndianUtilities.WriteBytesLittleEndian(0xFFFFFUL, reparse, FeRpAt + 0x78); // FeRp property 4, the file size: one byte less than the range
        }

        var error = Assert.Throws<DedupFormatException>(() => new DedupReparseData(Reseal(reparse)));

        Assert.Contains("does not describe the file's ranges", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void APropertyBlockGivesItsValuesByIndexTypeAndSize()
    {
        var block = new DedupPropertyBlock(PropertyBlock(), FeRpSignature, "FeRp");

        Assert.Equal(2, block.Count);
        Assert.True(block.Has(1));
        Assert.False(block.Has(2));
        Assert.Equal(0x11223344u, EndianUtilities.ToUInt32LittleEndian(block.Get(0, DedupPropertyType.Version, 4).ToArray(), 0));
        Assert.Equal(StoreId, EndianUtilities.ToGuidLittleEndian(block.Get(1, DedupPropertyType.Guid).Span));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APropertyBlockWithAnotherSignatureOrShorterThanItsHeaderIsNotFound(bool shortened)
    {
        var block = PropertyBlock();
        if (shortened)
        {
            block = block.Take(0x0F).ToArray();
        }
        else
        {
            block[0] ^= 1;
        }

        Assert.Contains("Data Deduplication FeRp block not found", BlockError(block), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0x0Fu)] // smaller than the header
    [InlineData(0x3Du)] // larger than the bytes
    public void APropertyBlockWhoseSizeIsOutOfRangeIsDamaged(uint size)
    {
        var block = PropertyBlock();
        EndianUtilities.WriteBytesLittleEndian(size, block, 8);

        Assert.Contains("FeRp block is damaged", BlockError(block), StringComparison.Ordinal);
    }

    [Fact]
    public void APropertyBlockThatFailsItsCrc32IsDamaged()
    {
        var block = PropertyBlock();
        block[0x20] ^= 1;

        Assert.Contains("FeRp block is damaged", BlockError(block), StringComparison.Ordinal);
    }

    [Fact]
    public void APropertyBlockThatListsMorePropertiesThanFitIsRefused()
    {
        var block = PropertyBlock();
        EndianUtilities.WriteBytesLittleEndian((ushort)6, block, 0x0E); // 0x10 + 6 x 8 > 0x3C

        Assert.Contains("FeRp block lists more properties than it holds", BlockError(Seal(block)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0x08u)] // inside the header
    [InlineData(0x30u)] // 16 bytes from 0x30 run past the size of 0x3C
    public void APropertyOutsideItsBlockIsRefused(uint offset)
    {
        var block = PropertyBlock();
        EndianUtilities.WriteBytesLittleEndian(offset, block, 0x1C);

        Assert.Contains("FeRp property 1 lies outside its block", BlockError(Seal(block)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(2, 10, 4)] // no property 2
    [InlineData(0, 12, 4)] // property 0 is a Version
    [InlineData(0, 10, 8)] // property 0 has 4 bytes
    public void APropertyThatIsMissingOrOfAnotherTypeOrSizeIsRefused(int index, ushort type, int size)
    {
        var block = new DedupPropertyBlock(PropertyBlock(), FeRpSignature, "FeRp");

        var error = Assert.Throws<DedupFormatException>(() => block.Get(index, (DedupPropertyType)type, size));

        Assert.Contains($"reparse property {index} is missing or is not a {size}-byte", error.Message, StringComparison.Ordinal);
    }

    // The decoder cases the ReFS repository's own decoders were made to refuse (its commit f91cb37). Windows' dedup filter decodes chunks with
    // RtlDecompressBuffer, so the DiscUtils decoders (Windows-compatible modes) must give what it gives; checked with RtlDecompressBufferEx on
    // Windows 11 26200 (2026-11-29): the unused Huffman code and the bad LZNT1 signature decode, the huge match length is refused.
    [Fact]
    public void XpressHuffmanDecodesAnUnusedCodeAsWindowsDoes()
    {
        // Only symbol 0 has code length 1 (bit 0); the stream starts with bit 1, an unused code. RtlDecompressBufferEx: success, 4 zero bytes.
        var input = new byte[256 + 4];
        input[0] = 0x01; // symbol 0 length = 1, symbol 1 length = 0
        input[257] = 0x80; // first 16-bit word = 0x8000: the MSB is 1 (unused code)
        var output = new byte[4];
        output[0] = 0xAA;

        DedupDecompressors.XpressHuffman(input, output);

        Assert.Equal(new byte[4], output);
    }

    [Fact]
    public void XpressHuffmanRefusesAMatchLengthAboveIntMax()
    {
        // Symbol 0 (literal) has length 1 (bit 0); symbol 256 + 15 (match, offset bits 0, length 15) has length 1 (bit 1).
        var input = new byte[256 + 4 + 1 + 2 + 4];
        input[0] = 0x01; // symbol 0 length = 1
        input[(256 + 15) / 2] = 0x10; // symbol 271 (odd) length = 1
        input[257] = 0x40; // first u16 word 0x4000: bit 0 (literal 0), then bit 1 (match 271)
        // Extra length bytes after the two initial u16 words (at offset 260): 0xFF, u16 0x0000, u32 0xFFFFFFFF.
        input[260] = 0xFF;
        input[263] = 0xFF;
        input[264] = 0xFF;
        input[265] = 0xFF;
        input[266] = 0xFF;

        Assert.Throws<DedupFormatException>(() => DedupDecompressors.XpressHuffman(input, new byte[8]));
    }

    [Fact]
    public void Lznt1DecodesAChunkHeaderWithAnInvalidSignatureAsWindowsDoes()
    {
        byte[] input = [0x03, 0x10, 0x01, 0x02, 0x03, 0x04]; // header 0x1003: signature bits 1 instead of 3. RtlDecompressBufferEx: 01 02 03 04
        var output = new byte[4];

        DedupDecompressors.Lznt1(input, output);

        Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04 }, output);
    }

    // Offsets in the quoted reparse data: FeRp at 4 (0xFC bytes, properties from 0x14), DdRp at 0x8C (0x74 bytes, properties from 0x9C), its range
    // entry at 0xC0 (end at 0xF0, start at 0xF8), the outer CRC-32 in the last 4 bytes.
    private const int FeRpAt = 4;
    private const int DdRpAt = 0x8C;
    private const uint FeRpSignature = 0x70526546; // "FeRp"

    /// <summary>Recomputes the CRC-32s of the quoted reparse data from the inside out: DdRp, FeRp, then the whole.</summary>
    private static byte[] Reseal(byte[] reparse)
    {
        foreach (var block in new[] { DdRpAt, FeRpAt })
        {
            var size = (int)EndianUtilities.ToUInt32LittleEndian(reparse, block + 8);
            EndianUtilities.WriteBytesLittleEndian(Crc32LittleEndian.Compute(Crc32Algorithm.Common, reparse.AsSpan(block + 8, size - 8)), reparse, block + 4);
        }

        EndianUtilities.WriteBytesLittleEndian(Crc32LittleEndian.Compute(Crc32Algorithm.Common, reparse.AsSpan(0, reparse.Length - 4)), reparse, reparse.Length - 4);
        return reparse;
    }

    /// <summary>Where the value of FeRp property 6 (the bitmap type) lies in the reparse data.</summary>
    private static int BitmapTypeAt(byte[] reparse)
    {
        return FeRpAt + (int)EndianUtilities.ToUInt32LittleEndian(reparse, FeRpAt + 0x10 + 6 * 8 + 4);
    }

    /// <summary>
    /// A property block "FeRp" with a u32 Version property (0x11223344) and a 16-byte Guid property: header 0x10 bytes, the table, then the values;
    /// the size covers them all and the CRC-32 is set.
    /// </summary>
    private static byte[] PropertyBlock()
    {
        var block = new byte[0x10 + 2 * 8 + 4 + 16];
        EndianUtilities.WriteBytesLittleEndian(FeRpSignature, block, 0);
        EndianUtilities.WriteBytesLittleEndian((uint)block.Length, block, 8);
        EndianUtilities.WriteBytesLittleEndian((ushort)2, block, 0x0E);
        EndianUtilities.WriteBytesLittleEndian((ushort)10, block, 0x10); // Version
        EndianUtilities.WriteBytesLittleEndian((ushort)4, block, 0x12);
        EndianUtilities.WriteBytesLittleEndian(0x20u, block, 0x14);
        EndianUtilities.WriteBytesLittleEndian((ushort)12, block, 0x18); // Guid
        EndianUtilities.WriteBytesLittleEndian((ushort)16, block, 0x1A);
        EndianUtilities.WriteBytesLittleEndian(0x24u, block, 0x1C);
        EndianUtilities.WriteBytesLittleEndian(0x11223344u, block, 0x20);
        StoreId.ToByteArray().CopyTo(block, 0x24);
        return Seal(block);
    }

    private static byte[] Seal(byte[] block)
    {
        var size = (int)EndianUtilities.ToUInt32LittleEndian(block, 8);
        EndianUtilities.WriteBytesLittleEndian(Crc32LittleEndian.Compute(Crc32Algorithm.Common, block.AsSpan(8, size - 8)), block, 4);
        return block;
    }

    private static string BlockError(byte[] block)
    {
        return Assert.Throws<DedupFormatException>(() => new DedupPropertyBlock(block, FeRpSignature, "FeRp")).Message;
    }

    private static byte[] FromHex(string hex)
    {
        var bytes = new byte[hex.Length / 2];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
        }

        return bytes;
    }

    private static byte[] Sha512Prefix(byte[] data)
    {
        using var sha = SHA512.Create();
        return sha.ComputeHash(data).Take(32).ToArray();
    }

    /// <summary>A range entry of a DdRp block, parsed.</summary>
    private static DedupStreamReference Reference(uint streamMapId, uint containerId, uint offset, uint generation, ulong begin, ulong end)
    {
        var entry = new byte[DedupStreamReference.EntryLength];
        EndianUtilities.WriteBytesLittleEndian(streamMapId, entry, 0);
        EndianUtilities.WriteBytesLittleEndian(containerId, entry, 4);
        EndianUtilities.WriteBytesLittleEndian(offset, entry, 8);
        EndianUtilities.WriteBytesLittleEndian(generation, entry, 0xC);
        EndianUtilities.WriteBytesLittleEndian(end, entry, 0x30);
        EndianUtilities.WriteBytesLittleEndian(begin, entry, 0x38);
        return new DedupStreamReference(entry);
    }

    private sealed class TrackedStream(byte[] bytes, bool failClose = false) : MemoryStream(bytes, writable: false)
    {
        internal int Closes { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Closes++;
            base.Dispose(disposing);
            if (disposing && failClose) throw new IOException("injected close failure");
        }
    }

    [Fact]
    public void IndependentConsumersOwnStubsAndReaderOwnsContainers()
    {
        byte[] first = [65, 66], second = [67];
        var files = Files(first, second, second, 0x5000);
        var handles = new List<TrackedStream>();
        using var reader = new DedupReader(new MemoryDedupSource(files, (_, bytes) =>
        {
            var stream = new TrackedStream(bytes);
            handles.Add(stream);
            return stream;
        }));
        var stub1 = new TrackedStream(new byte[3]);
        var stub2 = new TrackedStream(new byte[3]);
        var a = reader.Open(ShortReparse(3), stub1);
        using var b = reader.Open(ShortReparse(3), stub2);
        Assert.Equal(65, a.ReadByte());
        a.Dispose();
        a.Dispose();
        Assert.Equal(1, stub1.Closes);
        Assert.Equal(65, b.ReadByte());
        Assert.Equal(2, handles.Count);
        Assert.All(handles, h => Assert.Equal(0, h.Closes));
        reader.Dispose();
        reader.Dispose();
        Assert.All(handles, h => Assert.Equal(1, h.Closes));
        Assert.False(b.CanRead);
        Assert.Throws<ObjectDisposedException>(() => b.ReadByte()); // warm chunk
        Assert.Throws<ObjectDisposedException>(() => b.Seek(0, SeekOrigin.End));
        Assert.Throws<ObjectDisposedException>(() => b.Length);
        Assert.Equal(0, stub2.Closes);
        b.Dispose();
        Assert.Equal(1, stub2.Closes);
    }

    [Fact]
    public void FailedOpenReleasesEachOwnerAndRetainsTheOriginalError()
    {
        byte[] first = [1], second = [2];
        var files = Files(first, second, second, 0x5000);
        // Valid record, but its map ends at 2 rather than the requested 3.
        var handles = new List<TrackedStream>();
        using var reader = new DedupReader(new MemoryDedupSource(files, (_, bytes) =>
        {
            var handle = new TrackedStream(bytes);
            handles.Add(handle);
            return handle;
        }));
        var stub = new TrackedStream(new byte[3], failClose: true);
        var failures = Assert.Throws<AggregateException>(() => reader.Open(ShortReparse(3), stub));
        Assert.IsType<DedupFormatException>(failures.InnerExceptions[0]);
        Assert.IsType<IOException>(failures.InnerExceptions[1]);
        Assert.Equal(1, stub.Closes);
        Assert.Equal(1, Assert.Single(handles).Closes);
        using var valid = reader.Open(ShortReparse(2), new MemoryStream(new byte[2]));
        Assert.Equal(1, valid.ReadByte());
    }

    [Fact]
    public void ClosingOneContainerCannotStrandTheOthers()
    {
        byte[] first = [1], second = [2];
        var files = Files(first, second, second, 0x5000);
        var handles = new List<TrackedStream>();
        using var reader = new DedupReader(new MemoryDedupSource(files, (name, bytes) =>
        {
            var handle = new TrackedStream(bytes, failClose: name.StartsWith("Stream", StringComparison.Ordinal));
            handles.Add(handle);
            return handle;
        }));
        using var file = reader.Open(ShortReparse(2), new MemoryStream(new byte[2]));
        Assert.Equal(1, file.ReadByte());
        Assert.Throws<IOException>(() => reader.Dispose());
        reader.Dispose();
        Assert.Equal(2, handles.Count);
        Assert.All(handles, h => Assert.Equal(1, h.Closes));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingOrTruncatedContainerCanBeRetried(bool missing)
    {
        byte[] first = [65], second = [66];
        const string data = @"Data\00000001.00000001.ccc";
        var files = Files(first, second, second, 0x5000);
        var good = files[data];
        if (missing) files.Remove(data); else files[data] = new byte[0x5020];
        using var reader = new DedupReader(new MemoryDedupSource(files));
        using var file = reader.Open(ShortReparse(2), new MemoryStream(new byte[2]));
        Assert.Throws<DedupFormatException>(() => file.ReadByte());
        Assert.Equal(0, file.Position);
        files[data] = good;
        Assert.Equal(65, file.ReadByte());
        Assert.Equal(66, file.ReadByte());
    }

    [Theory]
    [InlineData(2u)]
    [InlineData(99u)]
    public void InvalidCompressedChunkCannotPoisonAnotherRead(uint format)
    {
        byte[] first = [65], second = [66];
        var files = Files(first, second, second, 0x5000);
        var data = files[@"Data\00000001.00000001.ccc"];
        var next = WriteRecord(data, 0x5000, 1, 1, DataHeader(first, 0), first);
        WriteRecord(data, next, 2, 1, DataHeader(second, format), [0]);
        using var reader = new DedupReader(new MemoryDedupSource(files));
        using var a = reader.Open(ShortReparse(2), new MemoryStream(new byte[2]));
        using var b = reader.Open(ShortReparse(2), new MemoryStream(new byte[2]));
        Assert.Equal(65, a.ReadByte());
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (format == 2) Assert.Throws<DedupFormatException>(() => a.ReadByte());
            else Assert.Throws<NotSupportedException>(() => a.ReadByte());
            Assert.Equal(1, a.Position);
        }
        Assert.Equal(65, b.ReadByte());
        a.Position = 0;
        Assert.Equal(65, a.ReadByte());
    }

    [Fact]
    public void CachedReadPropagatesAnNtfsMountFault()
    {
        using var image = new MemoryStream();
        using var fs = Ntfs.NtfsTestVolume.Format(image);
        fs.WriteAllBytes("stub", []);
        fs.SetAttributes("stub", FileAttributes.SparseFile);
        using (var stub = fs.OpenFile("stub", FileMode.Open, FileAccess.Write))
            stub.SetLength(8192);

        byte[] first = [65, 66], second = [67];
        using var reader = new DedupReader(new MemoryDedupSource(Files(first, second, second, 0x5000)));
        using var file = reader.Open(ShortReparse(3), fs.OpenFile("stub", FileMode.Open, FileAccess.Read));
        Assert.Equal(65, file.ReadByte());
        var cause = new IOException("injected mount fault");
        fs.GetFile(fs.GetDirectoryEntry("stub")!.Value.Reference).Context.State.SetFault("stub", cause);
        Assert.False(file.CanRead);
        Assert.Same(cause, Assert.Throws<IOException>(() => file.ReadByte()).InnerException!.InnerException);
        Assert.Same(cause, Assert.Throws<IOException>(() => file.Seek(0, SeekOrigin.End)).InnerException!.InnerException);
    }

    [Fact]
    public void UnexpectedEndOfStubIsAnError()
    {
        byte[] first = [1], second = [2];
        var stub = new MemoryStream(new byte[4]);
        using var reader = new DedupReader(new MemoryDedupSource(Files(first, second, second, 0x5000)));
        using var file = reader.Open(ShortReparse(2), stub);
        stub.SetLength(3);
        file.Position = 2;
        Assert.Throws<EndOfStreamException>(() => file.Read(new byte[2], 0, 2));
        Assert.Equal(2, file.Position);
    }

    private static byte[] ShortReparse(int length)
    {
        var reparse = new byte[0x58];
        EndianUtilities.WriteBytesLittleEndian((ushort)0x0201, reparse, 0);
        EndianUtilities.WriteBytesLittleEndian((ushort)0x50, reparse, 2);
        EndianUtilities.WriteBytesLittleEndian((ulong)length, reparse, 8);
        StoreId.ToByteArray().CopyTo(reparse, 0x18);
        EndianUtilities.WriteBytesLittleEndian(7u, reparse, 0x38);
        EndianUtilities.WriteBytesLittleEndian(0x10000u, reparse, 0x3C);
        EndianUtilities.WriteBytesLittleEndian(0x5000u, reparse, 0x40);
        EndianUtilities.WriteBytesLittleEndian(1u, reparse, 0x44);

        return reparse;
    }

    private static DedupChunkStore Store(Dictionary<string, byte[]> files)
    {
        return new DedupChunkStore(StoreId, new MemoryDedupSource(files), verify: true);
    }

    private sealed class MemoryDedupSource(Dictionary<string, byte[]> files, Func<string, byte[], Stream>? open = null) : IDedupSource
    {
        private readonly string root = $@"System Volume Information\Dedup\ChunkStore\{{{StoreId.ToString().ToUpperInvariant()}}}.ddp\";

        public IReadOnlyList<string> ListFiles(string directory)
        {
            return files.Keys.Where(k => k.StartsWith(directory.Substring(root.Length) + @"\", StringComparison.Ordinal))
                .Select(k => k.Substring(k.IndexOf('\\') + 1)).ToList();
        }

        public Stream OpenFile(string path)
        {
            string name = path.Substring(root.Length);
            return open?.Invoke(name, files[name]) ?? new MemoryStream(files[name]);
        }
    }

    /// <summary>A stream container with one stream map (id 7) of two chunks, and a data container with them (the second XPRESS-compressed when it differs).</summary>
    private static Dictionary<string, byte[]> Files(byte[] first, byte[] second, byte[] secondStored, int streamMapAt, bool damageSecondHash = false)
    {
        var data = new byte[0x6000];
        var firstAt = 0x5000;
        var secondAt = WriteRecord(data, firstAt, 1, 1, DataHeader(first, 0), first);
        WriteRecord(data, secondAt, 2, 1, DataHeader(second, secondStored == second ? 0u : 2u, damageSecondHash), secondStored);

        var map = new byte[8 + 2 * 64];
        Encoding.ASCII.GetBytes("Smap").CopyTo(map, 0);
        MapEntry(map, 8, 1, firstAt, (ulong)first.Length, first, first.Length);
        MapEntry(map, 72, 2, secondAt, (ulong)(first.Length + second.Length), second, secondStored.Length);

        var stream = new byte[0x6000];
        WriteRecord(stream, streamMapAt, 7, 2, new byte[0x38], map);
        Encoding.ASCII.GetBytes("Rrtl").CopyTo(stream, 0x3000);
        EndianUtilities.WriteBytesLittleEndian(1u, stream, 0x3008);
        EndianUtilities.WriteBytesLittleEndian(8u, stream, 0x300C);
        EndianUtilities.WriteBytesLittleEndian(7u, stream, 0x3020);
        EndianUtilities.WriteBytesLittleEndian((uint)streamMapAt, stream, 0x3024);
        EndianUtilities.WriteBytesLittleEndian(Crc64LittleEndian.Compute(Crc64Algorithm.Nvme, 0, stream.AsSpan(0x3000, 0x18)), stream, 0x3018);
        return new Dictionary<string, byte[]> { [@"Stream\00010000.00000001.ccc"] = stream, [@"Data\00000001.00000001.ccc"] = data };
    }

    private static byte[] DataHeader(byte[] chunk, uint format, bool damageHash = false)
    {
        // Record bytes +0x20 to +0x58: the compression format at +0x20, the hash at +0x28, then the two CRC-64s.
        var extra = new byte[0x38];
        EndianUtilities.WriteBytesLittleEndian(format, extra, 0);
        Sha512Prefix(chunk).CopyTo(extra, 8);
        if (damageHash)
        {
            extra[8] ^= 1;
        }

        return extra;
    }

    private static void MapEntry(byte[] map, int at, uint id, int offset, ulong end, byte[] chunk, int stored)
    {
        EndianUtilities.WriteBytesLittleEndian(id, map, at);
        EndianUtilities.WriteBytesLittleEndian(1u, map, at + 4);
        EndianUtilities.WriteBytesLittleEndian((uint)offset, map, at + 8);
        EndianUtilities.WriteBytesLittleEndian(1u, map, at + 12);
        EndianUtilities.WriteBytesLittleEndian(end, map, at + 16);
        Sha512Prefix(chunk).CopyTo(map, at + 0x18);
        EndianUtilities.WriteBytesLittleEndian((uint)stored, map, at + 0x38);
    }

    /// <summary>
    /// A "Ckhr" record at <paramref name="at"/>: 0x20 fixed bytes, then <paramref name="extra"/> (which ends with the payload's and the header's CRC-64,
    /// filled in here), then the payload. Returns the next 8-aligned offset.
    /// </summary>
    private static int WriteRecord(byte[] container, int at, uint id, ushort type, byte[] extra, byte[] payload)
    {
        var headerLength = 0x20 + extra.Length;
        Encoding.ASCII.GetBytes("Ckhr").CopyTo(container, at);
        EndianUtilities.WriteBytesLittleEndian(id, container, at + 8);
        EndianUtilities.WriteBytesLittleEndian((uint)payload.Length, container, at + 0xC);
        EndianUtilities.WriteBytesLittleEndian(type, container, at + 0x10);
        EndianUtilities.WriteBytesLittleEndian((ushort)(headerLength - 0x30), container, at + 0x12);
        extra.CopyTo(container, at + 0x20);
        EndianUtilities.WriteBytesLittleEndian(Crc64LittleEndian.Compute(Crc64Algorithm.Nvme, 0, payload), container, at + headerLength - 16);
        EndianUtilities.WriteBytesLittleEndian(Crc64LittleEndian.Compute(Crc64Algorithm.Nvme, 0, container.AsSpan(at, headerLength - 8)), container, at + headerLength - 8);
        payload.CopyTo(container, at + headerLength);
        return (at + headerLength + payload.Length + 7) & ~7;
    }
}
