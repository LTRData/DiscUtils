using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Streams;
using DiscUtils.Streams.Compatibility;

namespace LibraryTests.Streams;

public class AsyncFallbackTest
{
    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public async Task StreamFallbackHonorsCancellationAndVirtualWrites(int count)
    {
        var buffer = new RecordingBuffer();
        using var stream = new RecordingStream(buffer);
        Stream asStream = stream;
        var bytes = new byte[] { 95, 95, 95, 95 };
        var token = new CancellationToken(true);
        await Canceled(asStream.ReadAsync(bytes, 0, count, token), token);
        await Canceled(asStream.ReadAsync(bytes.AsMemory(0, count), token).AsTask(), token);
        await Canceled(asStream.WriteAsync(bytes, 0, count, token), token);
        await Canceled(asStream.WriteAsync(bytes.AsMemory(0, count), token).AsTask(), token);
        await Canceled(stream.ClearAsync(count, token).AsTask(), token);
        Assert.Equal(0, stream.Reads + stream.Writes + buffer.Reads + buffer.Writes);
        Assert.Equal(95, bytes[0]);
        Assert.Equal(0, stream.Position);

        var read = asStream.ReadAsync(bytes.AsMemory());
        Assert.True(read.IsCompleted);
        Assert.Equal(1, await read);
        Assert.Equal(42, bytes[0]);
        var write = asStream.WriteAsync(bytes.AsMemory());
        Assert.True(write.IsCompleted);
        await write;
        await stream.ClearAsync(4, default);
        Assert.Equal(1, stream.Reads);
        Assert.Equal(2, stream.Writes);
        Assert.Equal(0, buffer.Reads + buffer.Writes);
    }

    [Fact]
    public async Task BufferFallbackRunsExistingSpanMethodsInline()
    {
        using var buffer = new RecordingBuffer();
        var bytes = new byte[] { 95 };
        var token = new CancellationToken(true);
        await Canceled(buffer.ReadAsync(0, bytes, token).AsTask(), token);
        await Canceled(buffer.WriteAsync(0, bytes, token).AsTask(), token);
        await Canceled(buffer.ClearAsync(0, 2048, token).AsTask(), token);
        Assert.Equal(0, buffer.Reads + buffer.Writes);
        Assert.Equal(95, bytes[0]);
        var read = buffer.ReadAsync(0, bytes, default);
        Assert.True(read.IsCompleted);
        Assert.Equal(1, await read);
        Assert.Equal(42, bytes[0]);
        var write = buffer.WriteAsync(0, bytes, default);
        Assert.True(write.IsCompleted);
        await write;
        await buffer.ClearAsync(0, 1, default);
        Assert.Equal(1, buffer.Reads);
        Assert.Equal(2, buffer.Writes);
    }

    [Fact]
    public async Task ArrayBridgeKeepsAnIndependentAsyncOverride()
    {
        using var stream = new AsyncOverride(new RecordingBuffer());
        var bytes = new byte[] { 95 };
        Assert.Equal(0, await stream.ReadAsync(bytes, 0, 1, default));
        Assert.Equal(1, stream.AsyncReads);
        Assert.Equal(0, stream.Reads);
        Assert.Equal(95, bytes[0]);
    }

    [Fact]
    public async Task BufferAndAdapterValidateEmptyAndInvalidMutations()
    {
        var buffer = new SparseMemoryBuffer(1024);
        using var stream = new BufferStream(buffer, FileAccess.ReadWrite);
        stream.Position = 4096;
        stream.Write([], 0, 0);
        stream.Write(ReadOnlySpan<byte>.Empty);
        await stream.ClearAsync(0, default);
        stream.Clear(0);
        buffer.Write(4096, [], 0, 0);
        buffer.Write(4096, ReadOnlySpan<byte>.Empty);
        await buffer.ClearAsync(4096, 0, default);
        Assert.Equal(4096, stream.Position);
        Assert.Equal(0, buffer.Capacity);
        Assert.Empty(buffer.AllocatedChunks);
        Assert.Throws<ArgumentOutOfRangeException>(() => stream.Clear(-1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => stream.ClearAsync(-1, new(true)).AsTask());
        Assert.ThrowsAny<ArgumentException>(() => stream.Write(new byte[1], int.MaxValue, 1));
        using var reader = new BufferStream(buffer, FileAccess.Read);
        Assert.Throws<IOException>(() => reader.Write([], 0, 0));
        Assert.Throws<IOException>(() => reader.Clear(0));
        Assert.Throws<IOException>(() => reader.SetLength(2048));
        await Assert.ThrowsAsync<IOException>(() => reader.WriteAsync(ReadOnlyMemory<byte>.Empty, new(true)).AsTask());
        await Assert.ThrowsAsync<IOException>(() => reader.ClearAsync(0, new(true)).AsTask());
        reader.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => reader.ReadAsync(Memory<byte>.Empty, new(true)).AsTask());
        Assert.Equal(0, buffer.Capacity);
    }

#if !NETSTANDARD2_1_OR_GREATER && !NETCOREAPP
    [Fact]
    public async Task LegacyStreamBridgeStopsBeforeTheArrayOverload()
    {
        using Stream stream = new RejectArrays();
        var token = new CancellationToken(true);
        var bytes = new byte[] { 95 };
        await Canceled(stream.ReadAsync(bytes.AsMemory(), token).AsTask(), token);
        await Canceled(stream.WriteAsync(bytes.AsMemory(), token).AsTask(), token);
        Assert.Equal(0, stream.Position);
        Assert.Equal(95, bytes[0]);
    }

    private sealed class RejectArrays : MemoryStream
    {
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            throw new InvalidOperationException("Unexpected legacy read");
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            throw new InvalidOperationException("Unexpected legacy write");
    }
#endif

    private static async Task Canceled(Task task, CancellationToken token)
    {
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(token, error.CancellationToken);
        Assert.True(task.IsCanceled);
    }

    private class RecordingStream(IBuffer buffer) : BufferStream(buffer, FileAccess.ReadWrite)
    {
        public int Reads, Writes;
        public override int Read(Span<byte> buffer)
        {
            Reads++;
            buffer[0] = 42;
            return 1;
        }
        public override void Write(ReadOnlySpan<byte> buffer) => Writes++;
    }

    private sealed class AsyncOverride(IBuffer buffer) : RecordingStream(buffer)
    {
        public int AsyncReads;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
        {
            AsyncReads++;
            return new(0);
        }
    }

    private sealed class RecordingBuffer : DiscUtils.Streams.Buffer
    {
        public int Reads, Writes;
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override long Capacity => 4;
        public override int Read(long pos, Span<byte> data)
        {
            Reads++;
            data[0] = 42;
            return 1;
        }
        public override void Write(long pos, ReadOnlySpan<byte> data) => Writes++;
        public override void SetCapacity(long value) => throw new NotSupportedException();
        public override IEnumerable<StreamExtent> GetExtentsInRange(long start, long count) => [];
    }
}
