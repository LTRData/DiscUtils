using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Streams;
using LTRData.Extensions.Buffers;

namespace LibraryTests.Streams;

public class NonSparseStreamTest
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(long.MaxValue)]
    public void FullExtentCapturesLengthOnce(long length)
    {
        using var stream = new Probe(length);
        Assert.False(stream.CanSeek);
        var extents = stream.Extents;
        Assert.Equal(1, stream.LengthQueries);
        Assert.Equal(new StreamExtent(0, length), Assert.Single(extents));
        Assert.Equal(new StreamExtent(0, length), Assert.Single(extents));
        Assert.Equal(1, stream.LengthQueries);
        Assert.Equal(0, stream.Position);
    }

    [Fact]
    public void GrowthTruncationAndDisposalAffectOnlyNewQueries()
    {
        using var stream = new Probe(8);
        var original = stream.Extents;
        var clipped = stream.GetExtentsInRange(6, 4);
        Assert.Equal(2, stream.LengthQueries);
        stream.SetLength(10);
        Assert.Equal(new StreamExtent(6, 4), Assert.Single(stream.GetExtentsInRange(6, 4)));
        stream.SetLength(2);
        Assert.Empty(stream.GetExtentsInRange(6, 4));
        Assert.Equal(new StreamExtent(0, 2), Assert.Single(stream.Extents));

        stream.Dispose();
        Assert.Throws<ObjectDisposedException>(() => stream.Extents);
        Assert.Throws<ObjectDisposedException>(() => stream.GetExtentsInRange(0, 0));
        Assert.Equal(new StreamExtent(0, 8), Assert.Single(original));
        Assert.Equal(new StreamExtent(6, 2), Assert.Single(clipped));
        Assert.Equal(new StreamExtent(6, 2), Assert.Single(clipped));
    }

    [Theory]
    [InlineData(0, 0, 0, 0)]
    [InlineData(0, 0, 1, 0)]
    [InlineData(1, 0, 1, 1)]
    [InlineData(8, 3, 0, 0)]
    [InlineData(8, 3, 2, 2)]
    [InlineData(8, 3, 5, 5)]
    [InlineData(8, 7, 2, 1)]
    [InlineData(8, 8, 1, 0)]
    [InlineData(8, 9, 1, 0)]
    [InlineData(long.MaxValue, long.MaxValue - 1, 1, 1)]
    [InlineData(8, 0, long.MaxValue, 8)]
    public void RangeIsClippedToLogicalData(long length, long start, long count, long expected)
    {
        using var stream = new Probe(length);
        var extents = stream.GetExtentsInRange(start, count);
        if (expected == 0)
        {
            Assert.Empty(extents);
        }
        else
        {
            Assert.Equal(new StreamExtent(start, expected), Assert.Single(extents));
        }
        Assert.Equal(1, stream.LengthQueries);
        Assert.Equal(0, stream.Position);
    }

    [Theory]
    [InlineData(-1, 5)]
    [InlineData(long.MinValue, long.MaxValue)]
    [InlineData(1, -1)]
    [InlineData(1, long.MaxValue)]
    [InlineData(long.MaxValue, 1)]
    public void UnusualRangesPreserveSharedIntersection(long start, long count)
    {
        using var stream = new Probe(8);
        var expected = StreamExtent.Intersect(stream.Extents, new StreamExtent(start, count));
        Assert.Equal(expected, stream.GetExtentsInRange(start, count));
    }

    [Fact]
    public void RangeUsesVirtualMappingEvenWhenLengthIsUnavailable()
    {
        using var stream = new MappedProbe();
        Assert.Empty(stream.GetExtentsInRange(2, 6));
        stream.Mapping = SingleValueEnumerable.Get(new StreamExtent(3, 7));
        Assert.Equal(new StreamExtent(3, 5), Assert.Single(stream.GetExtentsInRange(2, 6)));
        stream.Mapping = [new(1, 2), new(7, 3)];
        Assert.Collection(stream.GetExtentsInRange(2, 6),
            extent => Assert.Equal(new StreamExtent(2, 1), extent),
            extent => Assert.Equal(new StreamExtent(7, 1), extent));
        Assert.Equal(3, stream.MappingQueries);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(512)]
    [InlineData(513)]
    public async Task ClearForwardsZeroesAndAwaitsWrites(int count)
    {
        using var stream = new Probe(0);
        stream.Clear(count);
        Assert.Equal(new byte[count], stream.LastWrite);
        Assert.Equal(count, stream.Position);
        using var source = new CancellationTokenSource();
        var pending = stream.ClearAsync(count, source.Token);
        Assert.False(pending.IsCompleted);
        Assert.Equal(source.Token, stream.Token);
        Assert.Equal(count, stream.Position);
        stream.Release.SetResult(true);
        await pending;
        Assert.Equal(new byte[count], stream.LastWrite);
        Assert.Equal(2, stream.Writes);
        Assert.Equal(2 * count, stream.Position);
        Assert.Equal(new StreamExtent(0, 2 * count), Assert.Single(stream.Extents));
    }

    [Fact]
    public async Task ClearPreservesValidationCancellationAndWriteRestrictions()
    {
        using var stream = new Probe(10, writable: false);
        using var source = new CancellationTokenSource();
        source.Cancel();
        Assert.Throws<ArgumentOutOfRangeException>(() => stream.Clear(-1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => stream.ClearAsync(-1, source.Token).AsTask());
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stream.ClearAsync(0, source.Token).AsTask());
        Assert.Equal(source.Token, error.CancellationToken);
        Assert.Throws<NotSupportedException>(() => stream.Clear(0));
        stream.Release.SetResult(true);
        await Assert.ThrowsAsync<NotSupportedException>(() => stream.ClearAsync(1, default).AsTask());
        Assert.Equal(0, stream.Position);
        Assert.Equal(0, stream.Writes);
    }

    [Fact]
    public void WrappersRetainOwnershipFlushAndMappingPolicies()
    {
        var stream = new Probe(10, guardLength: false);
        using (var borrowed = SparseStream.FromStream(stream, Ownership.None))
        {
            Assert.Equal(new StreamExtent(0, 10), Assert.Single(borrowed.Extents));
            borrowed.Flush(true);
            Assert.Equal(1, stream.Flushes);
        }
        Assert.Equal(2, stream.Flushes);
        Assert.False(stream.Closed);

        using (var view = SparseStream.FromStream(stream, Ownership.Dispose, [new StreamExtent(2, 3)]))
        {
            Assert.Equal(new StreamExtent(2, 3), Assert.Single(view.Extents));
            Assert.Throws<InvalidOperationException>(() => view.WriteByte(1));
        }
        Assert.True(stream.Closed);
        Assert.Equal(new StreamExtent(0, 10), Assert.Single(stream.Extents));
    }

    private sealed class MappedProbe() : Probe(0)
    {
        public IEnumerable<StreamExtent> Mapping { get; set; } = [];
        public int MappingQueries { get; private set; }

        public override long Length => throw new NotSupportedException();

        public override IEnumerable<StreamExtent> Extents
        {
            get
            {
                MappingQueries++;
                return Mapping;
            }
        }
    }

    // Any attempt to read or seek while computing extents fails the test.
    private class Probe(long length, bool writable = true, bool guardLength = true) : NonSparseStream
    {
        public int LengthQueries { get; private set; }
        public bool Closed { get; private set; }
        public int Flushes { get; private set; }
        public int Writes { get; private set; }
        public byte[]? LastWrite { get; private set; }
        public CancellationToken Token { get; private set; }
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override long Length
        {
            get
            {
                LengthQueries++;
                if (guardLength && Closed)
                {
                    throw new ObjectDisposedException(nameof(Probe));
                }
                return length;
            }
        }

        public override bool CanSeek => false;
        public override bool CanRead => true;
        public override bool CanWrite => writable;
        public override long Position { get; set; }
        public override void Flush() => Flushes++;
        public override void SetLength(long value) => length = value;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(Span<byte> buffer) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (!CanWrite)
            {
                throw new NotSupportedException();
            }
            Writes++;
            LastWrite = buffer.ToArray();
            Position += buffer.Length;
            length = Math.Max(length, Position);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Token = cancellationToken;
            await Release.Task.ConfigureAwait(false);
            Write(buffer.Span);
        }

        protected override void Dispose(bool disposing)
        {
            Closed = true;
            base.Dispose(disposing);
        }
    }
}
