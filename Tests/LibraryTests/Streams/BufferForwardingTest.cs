using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Streams;

namespace LibraryTests.Streams;

public class BufferForwardingTest
{
    [Theory]
    [InlineData("read-array", 2)]
    [InlineData("read-memory", 3)]
    [InlineData("read-memory", 0)]
    [InlineData("write-array", 3)]
    [InlineData("write-memory", 3)]
    [InlineData("clear", 3)]
    public async Task CursorCommitsOnCompletion(string operation, int result)
    {
        using var buffer = new GatedBuffer(result);
        using var stream = new BufferStream(buffer, FileAccess.ReadWrite) { Position = 17 };
        using var source = new CancellationTokenSource();
        var bytes = new byte[] { 95, 4, 5, 6, 95 };
        var pending = Submit(stream, bytes, operation, source.Token);
        Assert.False(pending.IsCompleted);
        Assert.Equal(17, stream.Position);
        Assert.Equal(17, buffer.Start);
        Assert.Equal(source.Token, buffer.Token);
        Assert.Equal(operation.Split('-')[0], buffer.Operation);
        buffer.Resume.SetResult(true);
        Assert.Equal(result, await pending);
        Assert.Equal(17 + result, stream.Position);
        Assert.Equal(95, bytes[0]);
        Assert.Equal(95, bytes[4]);
        if (operation.StartsWith("read") && result > 0) Assert.Equal(42, bytes[1]);
    }

    [Theory]
    [InlineData("read-array", true)]
    [InlineData("read-memory", false)]
    [InlineData("write-array", false)]
    [InlineData("write-memory", true)]
    [InlineData("clear", false)]
    [InlineData("clear", true)]
    public async Task FailedSubmissionKeepsCursor(string operation, bool cancel)
    {
        using var buffer = new GatedBuffer(2);
        using var stream = new BufferStream(buffer, FileAccess.ReadWrite) { Position = 17 };
        using var source = new CancellationTokenSource();
        var pending = Submit(stream, new byte[] { 95, 4, 5, 6, 95 }, operation, source.Token);
        Assert.False(pending.IsCompleted);
        if (cancel)
        {
            source.Cancel();
            buffer.Resume.SetResult(true);
            Assert.Equal(source.Token, (await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending)).CancellationToken);
        }
        else
        {
            var failure = new IOException();
            buffer.Resume.SetException(failure);
            Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => pending));
        }
        Assert.Equal(17, stream.Position);
    }

    [Fact]
    public async Task SynchronousBufferFailureCanLeavePartialData()
    {
        using var buffer = new ImmediateBuffer();
        using var stream = new BufferStream(buffer, FileAccess.ReadWrite) { Position = 3 };
        byte[] bytes = { 0, 7 };
        Assert.Same(buffer.Failure, await Assert.ThrowsAsync<IOException>(() => stream.ReadAsync(bytes, 0, 1)));
        Assert.Equal(42, bytes[0]);
        Assert.Equal(3, stream.Position);
        Assert.Same(buffer.Failure, await Assert.ThrowsAsync<IOException>(() => stream.WriteAsync(bytes, 1, 1)));
        Assert.Equal(7, buffer.Accepted);
        Assert.Equal(3, stream.Position);

        var empty = stream.ReadAsync(Memory<byte>.Empty);
        Assert.True(empty.IsCompleted);
        Assert.Equal(0, await empty);
        Assert.Equal(3, stream.Position);
    }

    private sealed class ImmediateBuffer : DiscUtils.Streams.Buffer
    {
        internal readonly IOException Failure = new("partial submission");
        internal byte Accepted;
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override long Capacity => 9;
        public override ValueTask<int> ReadAsync(long pos, Memory<byte> data, CancellationToken token)
        {
            if (data.IsEmpty) return new ValueTask<int>(0);
            data.Span[0] = 42;
            throw Failure;
        }
        public override ValueTask WriteAsync(long pos, ReadOnlyMemory<byte> data, CancellationToken token)
        {
            Accepted = data.Span[0];
            throw Failure;
        }
        public override int Read(long pos, Span<byte> data) => throw new InvalidOperationException();
        public override void Write(long pos, ReadOnlySpan<byte> data) => throw new InvalidOperationException();
        public override void SetCapacity(long value) => throw new NotSupportedException();
        public override IEnumerable<StreamExtent> GetExtentsInRange(long start, long count) => [];
    }

    [Fact]
    public async Task SparseMemoryStreamReleasesWholeChunks()
    {
        using var buffer = new SparseMemoryBuffer(1024);
        using var stream = new SparseMemoryStream(buffer, FileAccess.ReadWrite);
        await stream.WriteAsync(new byte[3072].AsMemory());
        stream.Position = 1024;
        await stream.ClearAsync(1024, default);
        Assert.Equal(new[] { 0, 2 }, buffer.AllocatedChunks.ToArray());
        Assert.Equal(2048, stream.Position);
    }

    [Fact]
    public async Task UnknownSubclassRetainsArraySpanAndClearDispatch()
    {
        using var buffer = new SparseMemoryBuffer(1024);
        using var stream = new ArrayOverrides(buffer);
        byte[] bytes = { 7 };
        await stream.WriteAsync(bytes, 0, 1, default);
        Assert.Equal(1, stream.AsyncArrays);
        await stream.WriteAsync(bytes.AsMemory());
        await stream.ClearAsync(1, default);
        stream.Position = 0;
        Assert.Equal(1, await stream.ReadAsync(bytes, 0, 1, default));
        Assert.Equal(7, bytes[0]);
        Assert.Equal(0, stream.SyncCalls);
        Assert.Equal(2, buffer.Capacity);
    }

    private sealed class ArrayOverrides(IBuffer buffer) : BufferStream(buffer, FileAccess.ReadWrite)
    {
        internal int AsyncArrays, SyncCalls;
        public override Task WriteAsync(byte[] bytes, int offset, int count, CancellationToken token)
        {
            ++AsyncArrays;
            return Task.CompletedTask;
        }
        public override int Read(byte[] bytes, int offset, int count) { ++SyncCalls; return 0; }
        public override void Write(byte[] bytes, int offset, int count) => ++SyncCalls;
        public override void Clear(int count) => ++SyncCalls;
    }

    private static async Task<int> Submit(BufferStream stream, byte[] bytes, string op, CancellationToken token)
    {
        switch (op)
        {
            case "read-array": return await stream.ReadAsync(bytes, 1, 3, token);
            case "read-memory": return await stream.ReadAsync(bytes.AsMemory(1, 3), token);
            case "write-array": await stream.WriteAsync(bytes, 1, 3, token); break;
            case "write-memory": await stream.WriteAsync(bytes.AsMemory(1, 3), token); break;
            default: await stream.ClearAsync(3, token); break;
        }
        return 3;
    }

    private sealed class GatedBuffer(int result) : DiscUtils.Streams.Buffer
    {
        internal readonly TaskCompletionSource<bool> Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal long Start;
        internal CancellationToken Token;
        internal string? Operation;
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override long Capacity => 100;
        public override int Read(long pos, Span<byte> data) => throw new InvalidOperationException();
        public override void Write(long pos, ReadOnlySpan<byte> data) => throw new InvalidOperationException();
        public override void SetCapacity(long value) => throw new NotSupportedException();
        public override IEnumerable<StreamExtent> GetExtentsInRange(long start, long count) => [];

        private async Task Wait(string operation, long pos, int count, CancellationToken token)
        {
            Assert.Null(Operation);
            Operation = operation;
            Start = pos;
            Token = token;
            Assert.Equal(3, count);
            await Resume.Task.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }

        public override async ValueTask<int> ReadAsync(long pos, Memory<byte> data, CancellationToken token)
        {
            await Wait("read", pos, data.Length, token);
            data.Span[..result].Fill(42);
            return result;
        }
        public override async ValueTask WriteAsync(long pos, ReadOnlyMemory<byte> data, CancellationToken token)
        {
            Assert.Equal(new byte[] { 4, 5, 6 }, data.ToArray());
            await Wait("write", pos, data.Length, token);
        }
        public override ValueTask ClearAsync(long pos, int count, CancellationToken token) =>
            new(Wait("clear", pos, count, token));
    }
}
