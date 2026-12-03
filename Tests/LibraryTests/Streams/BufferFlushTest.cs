using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.OpticalDisk;
using DiscUtils.Streams;

namespace LibraryTests.Streams;

public class BufferFlushTest
{
    [Theory]
    [InlineData(FileAccess.ReadWrite, true, 1)]
    [InlineData(FileAccess.Write, true, 1)]
    [InlineData(FileAccess.Read, true, 0)]
    [InlineData(FileAccess.Read, false, 0)]
    [InlineData(FileAccess.Write, false, 0)]
    public async Task ConfiguredAccessAndBufferCapability(FileAccess access, bool writable, int perCall)
    {
        using var buffer = new Probe(writable);
        using var stream = new BufferStream(buffer, access) { Position = 17 };
        stream.Flush();
        Assert.Equal(perCall, buffer.Flushes);
        await stream.FlushAsync();
        Assert.Equal(2 * perCall, buffer.Flushes);
        Assert.Equal(17, stream.Position);
        Assert.Equal(32, stream.Length);
    }

    [Fact]
    public async Task DisposedAdapterKeepsBorrowedBufferAlive()
    {
        using var buffer = new Probe(true);
        var stream = new BufferStream(buffer, FileAccess.ReadWrite);
        stream.Dispose();
        stream.Dispose();
        Assert.Equal(0, buffer.Flushes);
        Assert.False(buffer.Disposed);
        Assert.Throws<ObjectDisposedException>(stream.Flush);
        foreach (var token in new[] { CancellationToken.None, new CancellationToken(true) })
        {
            Task result = stream.FlushAsync(token);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => result);
            Assert.True(result.IsFaulted);
        }
        buffer.Flush();
        Assert.Equal(1, buffer.Flushes);
    }

    [Fact]
    public async Task CancellationSkipsVirtualWorkAndSuccessCommitsInline()
    {
        using var source = new CancellationTokenSource();
        using var buffer = new Probe(true);
        using var stream = new SyncOverride(buffer, FileAccess.ReadWrite);
        var cancelled = new CancellationToken(true);
        var skipped = stream.FlushAsync(cancelled);
        Assert.True(skipped.IsCanceled);
        Assert.Equal(cancelled, (await Assert.ThrowsAnyAsync<OperationCanceledException>(() => skipped)).CancellationToken);
        Assert.Equal(0, stream.Calls);
        int issuer = Environment.CurrentManagedThreadId;
        stream.OnFlush = source.Cancel;
        var completed = stream.FlushAsync(source.Token);
        Assert.Equal(TaskStatus.RanToCompletion, completed.Status);
        await completed;
        Assert.Equal(issuer, stream.Thread);
        Assert.True(source.IsCancellationRequested);
        Assert.Equal(1, stream.Calls);
        Assert.Equal(0, buffer.Flushes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExceptionsStayWithTheirEntryPoint(bool derived)
    {
        using var buffer = new Probe(true);
        var cause = new IOException("ordinary flush");
        buffer.OnFlush = () => throw cause;
        using BufferStream stream = derived
            ? new SyncOverride(buffer, FileAccess.ReadWrite) { OnFlush = () => throw cause }
            : new BufferStream(buffer, FileAccess.ReadWrite);
        Assert.Same(cause, Assert.Throws<IOException>(stream.Flush));
        Task result = stream.FlushAsync();
        Assert.Same(cause, await Assert.ThrowsAsync<IOException>(() => result));
        Assert.True(result.IsFaulted);
        Assert.Equal(derived ? 0 : 2, buffer.Flushes);
    }

    [Fact]
    public async Task ExplicitAsyncOverrideOwnsCompletion()
    {
        using var buffer = new Probe(true);
        using var only = new AsyncOverride(buffer);
        using var both = new BothOverrides(buffer);
        foreach (var stream in new AsyncOverride[] { only, both })
        {
            using var source = new CancellationTokenSource();
            var pending = stream.FlushAsync(source.Token);
            Assert.Equal(source.Token, stream.Token);
            Assert.Same(stream.Gate.Task, pending);
            Assert.False(pending.IsCompleted);
            stream.Gate.SetResult(true);
            await pending;
        }
        Assert.Equal(0, buffer.Flushes);
    }

    [Theory]
    [InlineData(FileAccess.Read, true, 0)]
    [InlineData(FileAccess.Write, false, 0)]
    [InlineData(FileAccess.Write, true, 1)]
    public async Task DerivedCapabilityCanRestrictConfiguredAccess(FileAccess access, bool capability, int expected)
    {
        using var buffer = new Probe(true);
        using var stream = new Restricted(buffer, access, capability);
        await stream.FlushAsync();
        Assert.Equal(expected, buffer.Flushes);
    }

    [Fact]
    public async Task NestedExplicitAndBorrowedCloseReachStreamOnceEach()
    {
        using var device = new Device();
        using var streamBuffer = new StreamBuffer(device, Ownership.None);
        using var first = new SubBuffer(streamBuffer, 0, 32);
        using var second = new SubBuffer(first, 3, 10);
        using var stream = new BufferStream(second, FileAccess.ReadWrite);
        stream.Flush();
        Assert.Equal(1, device.Ordinary);
        await stream.FlushAsync();
        Assert.Equal(2, device.Ordinary);
        stream.Flush(true);
        Assert.Equal(3, device.Ordinary);
        Assert.Equal(0, device.Durable);
        using (new WrappingStream(stream, Ownership.None)) { }
        Assert.Equal(4, device.Ordinary);
        stream.Dispose();
        Assert.Equal(4, device.Ordinary);
        streamBuffer.Dispose();
        Assert.Equal(5, device.Ordinary);
        Assert.True(device.CanWrite);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationFromOverrideUsesTheSuppliedToken(bool matches)
    {
        using var buffer = new Probe(true);
        using var stream = new SyncOverride(buffer, FileAccess.ReadWrite);
        using var source = new CancellationTokenSource();
        var error = new OperationCanceledException(matches ? source.Token : new CancellationToken(true));
        stream.OnFlush = () => { source.Cancel(); throw error; };
        Task result = stream.FlushAsync(source.Token);
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result);
        Assert.Equal(matches, result.IsCanceled);
        if (matches) Assert.Equal(source.Token, thrown.CancellationToken);
        else Assert.Same(error, thrown);
    }

    [Fact]
    public async Task DefaultMemoryBufferFlushKeepsContentsAndCursor()
    {
        using var stream = new SparseMemoryStream();
        stream.WriteByte(42);
        stream.Flush();
        await stream.FlushAsync();
        Assert.Equal(1, stream.Position);
        Assert.Equal(1, stream.Length);
        stream.Position = 0;
        Assert.Equal(42, stream.ReadByte());
    }

    [Fact]
    public async Task Mode2ReadOnlyViewAllowsOrdinaryFlush()
    {
        using var data = new MemoryStream(new byte[2 * 2352], false);
        using var disc = new Disc(data, Ownership.None, OpticalFormat.Mode2);
        var stream = disc.Content;
        stream.Position = 9;
        stream.Flush();
        await stream.FlushAsync();
        Assert.Equal(9, stream.Position);
        Assert.False(stream.CanWrite);
    }

    private sealed class Probe(bool writable) : DiscUtils.Streams.Buffer
    {
        public int Flushes;
        public bool Disposed;
        public Action? OnFlush;
        public override bool CanRead => true;
        public override bool CanWrite => writable;
        public override long Capacity => 32;
        public override void Flush()
        {
            if (!writable || Disposed) throw new NotSupportedException();
            ++Flushes;
            OnFlush?.Invoke();
        }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
        public override int Read(long pos, Span<byte> data) => throw new NotSupportedException();
        public override void Write(long pos, ReadOnlySpan<byte> data) => throw new NotSupportedException();
        public override void SetCapacity(long value) => throw new NotSupportedException();
        public override IEnumerable<StreamExtent> GetExtentsInRange(long start, long count) => [];
    }

    private sealed class Device() : BufferStream(new SparseMemoryBuffer(1024), FileAccess.ReadWrite)
    {
        public int Ordinary, Durable;
        public override long Length => 32;
        public override void Flush() => ++Ordinary;
        public override void Flush(bool durable) => ++Durable;
    }

    private sealed class SyncOverride(IBuffer buffer, FileAccess access) : BufferStream(buffer, access)
    {
        public int Thread, Calls;
        public Action? OnFlush;
        public override void Flush()
        {
            ++Calls;
            Thread = Environment.CurrentManagedThreadId;
            OnFlush?.Invoke();
        }
    }

    private class AsyncOverride(IBuffer buffer) : BufferStream(buffer, FileAccess.ReadWrite)
    {
        public readonly TaskCompletionSource<bool> Gate = new();
        public CancellationToken Token;
        public override Task FlushAsync(CancellationToken token) { Token = token; return Gate.Task; }
    }

    private sealed class BothOverrides(IBuffer buffer) : AsyncOverride(buffer)
    {
        public override void Flush() => throw new InvalidOperationException();
    }

    private sealed class Restricted(IBuffer buffer, FileAccess access, bool writable) : BufferStream(buffer, access)
    {
        public override bool CanWrite => writable;
        public override void Write(ReadOnlySpan<byte> data) => throw new NotSupportedException();
    }
}
