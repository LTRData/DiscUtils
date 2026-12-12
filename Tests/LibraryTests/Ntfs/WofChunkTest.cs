using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Ntfs;
using DiscUtils.Ntfs.Internals;
using DiscUtils.Streams;
using LibraryTests.Compression;

namespace LibraryTests.Ntfs;

public class WofChunkTest
{
    private const int Chunk = 4096;

    // A one-bit Huffman tree for literals A and B. All payload bits select A.
    private static byte[] EncodedA(int count)
    {
        var encoded = new byte[256 + (count + 7) / 8 + 4];
        encoded[32] = 0x10;
        encoded[33] = 0x01;
        return encoded;
    }

    private static byte[] Pack(params byte[][] chunks)
    {
        using var buffer = new MemoryStream();
        int end = 0;
        foreach (var chunk in chunks.Take(chunks.Length - 1))
        {
            end += chunk.Length;
            byte[] field = new byte[4];
            EndianUtilities.WriteBytesLittleEndian(end, field);
            buffer.Write(field, 0, field.Length);
        }
        foreach (var chunk in chunks) buffer.Write(chunk, 0, chunk.Length);
        return buffer.ToArray();
    }

    private static SparseStream Storage(byte[] packed) =>
        SparseStream.FromStream(new MemoryStream(packed, writable: false), Ownership.Dispose);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task MixedLiteralAndEncodedChunksReadInFull(int overload)
    {
        var literal = new byte[Chunk];
        new Random(85).NextBytes(literal);
        var tail = new byte[] { 1, 2, 3 };
        var expected = literal.Concat(Enumerable.Repeat((byte)'A', Chunk)).Concat(tail).ToArray();
        using var source = new ShortSource(Pack(literal, EncodedA(Chunk), tail));
        using var stream = WofStream.Open(source, expected.Length, Wof.CompressionFormat.XPress4K);
        Assert.Equal(new StreamExtent(0, expected.Length), Assert.Single(stream.Extents));
        Assert.Equal(new StreamExtent(2 * Chunk, tail.Length), Assert.Single(stream.GetExtentsInRange(2 * Chunk, Chunk)));
        source.PayloadAsyncOnly = overload == 2;
        var buffer = new byte[expected.Length + 2];
        int read = overload switch
        {
            0 => stream.Read(buffer, 1, expected.Length),
            1 => stream.Read(buffer.AsSpan(1, expected.Length)),
            _ => await stream.ReadAsync(buffer.AsMemory(1, expected.Length))
        };
        Assert.Equal(expected.Length, read);
        Assert.Equal(expected, buffer.Skip(1).Take(read));
        Assert.Equal(0, buffer[0]);
        Assert.Equal(0, buffer[buffer.Length - 1]);
        Assert.Equal(0, stream.Read(buffer, 0, 1));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FailedOrShortDecodeCannotCompleteAChunk(bool lzx, bool asyncIo)
    {
        // An LZX block-type terminator returns success with no output. XPRESS refuses the short header.
        using var stream = WofStream.Open(Storage([0, 0]), 1000,
            lzx ? Wof.CompressionFormat.LZX : Wof.CompressionFormat.XPress4K);
        var buffer = new byte[1000];
        if (asyncIo)
            await Assert.ThrowsAsync<InvalidDataException>(() => stream.ReadAsync(buffer.AsMemory()).AsTask());
        else
            Assert.Throws<InvalidDataException>(() => stream.Read(buffer, 0, buffer.Length));
        Assert.Equal(0, stream.Position);
        Assert.Equal(new StreamExtent(0, 1000), Assert.Single(stream.Extents));
        Assert.Empty(stream.GetExtentsInRange(1000, 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrematureLiteralEofFails(bool asyncIo)
    {
        using var source = new ShortSource([1, 2, 3]) { ReportedLength = 8 };
        using var stream = WofStream.Open(source, 8, Wof.CompressionFormat.XPress4K);
        var result = new byte[8];
        if (asyncIo) await Assert.ThrowsAsync<EndOfStreamException>(() => stream.ReadAsync(result.AsMemory()).AsTask());
        else Assert.Throws<EndOfStreamException>(() => stream.Read(result.AsSpan()));
        Assert.Equal(0, stream.Position);
    }

    [Fact]
    public async Task CancelledPayloadRetainsCallerTokenAndPosition()
    {
        using var source = new ShortSource([1, 2, 3]);
        using var stream = WofStream.Open(source, 3, Wof.CompressionFormat.XPress4K);
        using var cts = new CancellationTokenSource();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Gate = gate.Task;
        var pending = stream.ReadAsync(new byte[3].AsMemory(), cts.Token).AsTask();
        Assert.False(pending.IsCompleted);
        cts.Cancel();
        gate.SetResult(true);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.Equal(0, stream.Position);
        source.Gate = null;
        pending = stream.ReadAsync(new byte[3].AsMemory(), cts.Token).AsTask();
        Assert.Equal(cts.Token, (await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending)).CancellationToken);
    }

    [Theory]
    [InlineData(2147483647L)]
    [InlineData(2147483648L)]
    [InlineData(2147483665L)]
    [InlineData(4294967295L)]
    [InlineData(4294967296L)]
    [InlineData(4294967313L)]
    public async Task LargeLogicalStreamsUseWideOffsetsAndLengths(long length)
    {
        const int unit = 32768;
        int entries = (int)((length - 1) / unit);
        int width = length > uint.MaxValue ? 8 : 4;
        var table = new byte[entries * width];
        for (int i = 0; i < entries; ++i)
        {
            long end = ((long)i + 1) * unit;
            if (width == 8) EndianUtilities.WriteBytesLittleEndian(end, table.AsSpan(i * width));
            else EndianUtilities.WriteBytesLittleEndian((uint)end, table.AsSpan(i * width));
        }
        using var sparse = new SparseMemoryStream();
        sparse.Write(table, 0, table.Length);
        sparse.SetLength(table.Length + length);
        sparse.WriteByte(42);
        sparse.Position = table.Length + length - 1;
        sparse.WriteByte(73);
        sparse.Position = 0;
        using var stream = WofStream.Open(sparse, length, Wof.CompressionFormat.LZX);
        var first = new byte[2 * unit];
        Assert.Equal(first.Length, await stream.ReadAsync(first.AsMemory()));
        Assert.Equal(42, first[0]);
        stream.Position = 0;
        Assert.Equal(first.Length, stream.Read(first.AsSpan()));
        stream.Position = 0;
        Assert.Equal(first.Length, stream.Read(first, 0, first.Length));
        int last = (int)((length - 1) % unit + 1);
        stream.Position = length - last;
        Assert.Equal(last, stream.Read(first, 0, last));
        Assert.Equal(73, first[last - 1]);
        Assert.Equal(length, stream.Position);
    }

    [Fact]
    public void EmptyAndInvalidTablesHaveDefinedBoundaries()
    {
        using var empty = WofStream.Open(Storage([]), 0, Wof.CompressionFormat.XPress4K);
        Assert.Equal(-1, empty.ReadByte());
        foreach (byte[] table in new byte[][] { [1], [5, 0, 0, 0, 2, 0, 0, 0, 1, 2, 3, 4, 5], [6, 0, 0, 0, 6, 0, 0, 0, 1] })
        {
            var storage = Storage(table);
            Assert.Throws<InvalidDataException>(() => WofStream.Open(storage, 3L * Chunk, Wof.CompressionFormat.XPress4K));
            Assert.False(storage.CanRead);
        }
    }

    [Fact]
    public void EqualOffsetsCannotSilentlyTruncateTheFile()
    {
        using var stream = WofStream.Open(Storage(Pack(new byte[Chunk], [], [42])), 2 * Chunk + 1L, Wof.CompressionFormat.XPress4K);
        stream.Position = Chunk;
        Assert.Throws<NotSupportedException>(() => stream.Read(new byte[Chunk].AsSpan()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicHandlerKeepsTheSourceUntilMaterializationCompletes(bool fail)
    {
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        fs.WriteAllBytes("sample", []);
        fs.SetAttributes("sample", fs.GetAttributes("sample") | FileAttributes.SparseFile);
        var literal = Enumerable.Repeat((byte)77, Chunk).ToArray();
        // Let CopyTo write a decoded prefix before it reaches the damaged final chunk.
        int validChunks = fail ? 64 : 1;
        using (var file = fs.OpenFile("sample", FileMode.Open)) file.SetLength(validChunks * Chunk + 1000);
        var packed = Pack(new[] { literal }.Concat(Enumerable.Repeat(EncodedA(Chunk), validChunks - 1))
            .Concat(new[] { fail ? new byte[3] : EncodedA(1000) }).ToArray());
        fs.WriteAllBytes("sample:WofCompressedData", packed);
        byte[] provider = new byte[16];
        provider[0] = provider[8] = 1;
        provider[4] = 2;
        fs.SetReparsePoint("sample", new DiscUtils.ReparsePoint(unchecked((int)Wof.ReparsePointTagWofCompressed), provider));
        var owner = fs.GetFile(fs.GetDirectoryEntry("sample")!.Value.Reference);
        var primary = owner.GetAttribute(AttributeType.Data, null);
        long initialized = primary.PrimaryRecord.InitializedDataLength;
        using (var view = fs.OpenFile("sample", FileMode.Open, FileAccess.Read))
        {
            view.Position = validChunks * Chunk - 1;
            var bytes = new byte[3];
            if (fail)
                await Assert.ThrowsAsync<InvalidDataException>(() => view.ReadAsync(bytes.AsMemory()).AsTask());
            else
            {
                Assert.Equal(3, await view.ReadAsync(bytes.AsMemory()));
                Assert.Equal(new byte[] { 77, 65, 65 }, bytes);
            }
            view.Position = view.Length + 1;
            Assert.Equal(0, await view.ReadAsync(bytes.AsMemory()));
            Assert.Equal(0, view.Read(bytes.AsSpan()));
            Assert.Equal(0, view.Read(bytes, 0, bytes.Length));
        }
        Assert.Equal(initialized, primary.PrimaryRecord.InitializedDataLength);
        if (fail)
        {
            Assert.Throws<InvalidDataException>(() => fs.OpenFile("sample", FileMode.Open, FileAccess.ReadWrite));
            Assert.NotNull(owner.GetAttribute(AttributeType.Data, "WofCompressedData"));
            Assert.InRange(primary.PrimaryRecord.InitializedDataLength, 1, (long)validChunks * Chunk);
            owner.UpdateRecordInMft();
            fs.Dispose();
            Assert.True(image.CanRead);
            using var cold = NtfsTestVolume.RemountReadOnly(image);
            var reparse = cold.GetReparsePoint("sample");
            Assert.Equal(unchecked((int)Wof.ReparsePointTagWofCompressed), reparse.Tag);
            Assert.Equal(provider, reparse.Content);
            Assert.Equal(packed, cold.ReadAllBytes("sample:WofCompressedData"));
            using var selected = cold.OpenFile("sample", FileMode.Open, FileAccess.Read);
            Assert.Equal(validChunks * Chunk + 1000L, selected.Length);
            selected.Position = validChunks * Chunk - 1;
            Assert.Equal((int)'A', selected.ReadByte());
            await Assert.ThrowsAsync<InvalidDataException>(() => selected.ReadAsync(new byte[1].AsMemory()).AsTask());
            return;
        }

        using (var materialized = fs.OpenFile("sample", FileMode.Open, FileAccess.ReadWrite))
        {
            Assert.Equal(0, materialized.Position);
            Assert.Equal(77, materialized.ReadByte());
            materialized.Flush();
        }
        using var copy = NtfsTestVolume.RemountReadOnly(image);
        Assert.Equal(literal.Concat(Enumerable.Repeat((byte)65, 1000)), copy.ReadAllBytes("sample"));
        Assert.False(copy.FileExists("sample:WofCompressedData"));
    }

    [WindowsOnlyFact]
    public void WindowsEncodedPartialFinalChunk()
    {
        var bytes = Enumerable.Repeat((byte)'X', 1000).ToArray();
        var encoded = NativeCompression.NativeCompress(bytes, 0, bytes.Length, Chunk, NativeCompression.CompressionFormat.XpressHuff);
        using var stream = WofStream.Open(Storage(encoded), bytes.Length, Wof.CompressionFormat.XPress4K);
        Assert.Equal(bytes, stream.ReadExactly(bytes.Length));
    }

    private sealed class ShortSource(byte[] data) : WrappingStream(Storage(data), Ownership.Dispose)
    {
        public long? ReportedLength;
        public bool PayloadAsyncOnly;
        public Task? Gate;
        public override long Length => ReportedLength ?? base.Length;
        public override int Read(byte[] buffer, int offset, int count) =>
            base.Read(buffer, offset, PayloadAsyncOnly ? throw new IOException("Synchronous payload read") : Math.Min(count, 7));
        public override int Read(Span<byte> buffer) =>
            base.Read(buffer.Slice(0, PayloadAsyncOnly ? throw new IOException("Synchronous payload read") : Math.Min(buffer.Length, 7)));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
        {
            if (Gate != null) await Gate.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return await base.ReadAsync(buffer.Slice(0, Math.Min(buffer.Length, 7)), token);
        }
    }
}
