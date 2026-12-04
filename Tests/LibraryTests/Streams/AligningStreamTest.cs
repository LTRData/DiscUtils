using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Streams;

namespace LibraryTests.Streams;

/// <summary>
///     The array overloads of ReadAsync and WriteAsync, which Stream.CopyToAsync and BeginRead/BeginWrite use on .NET Framework, must align like
///     the other overloads instead of passing the caller's buffer and position straight to the wrapped stream.
/// </summary>
public class AligningStreamTest
{
    private const int Block = 4096;

    /// <summary>A wrapped stream that refuses reads not aligned to whole blocks, as WofStream does.</summary>
    private sealed class BlockOnlyStream(byte[] data) : WrappingStream(FromStream(new MemoryStream(data, writable: false), Ownership.Dispose), Ownership.Dispose)
    {
        private void Check(int count)
        {
            if (Position % Block != 0 || (count % Block != 0 && Position + count < Length))
            {
                throw new InvalidOperationException($"Unaligned read of {count} bytes at {Position}");
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Check(count);
            return base.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            Check(buffer.Length);
            return base.Read(buffer);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, System.Threading.CancellationToken cancellationToken)
        {
            Check(buffer.Length);
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    [Fact]
    public async Task ArrayReadAsyncIsAligned()
    {
        var data = new byte[2 * Block];
        new Random(17).NextBytes(data);
        using var aligned = new AligningStream(new BlockOnlyStream(data), Ownership.Dispose, Block);
        aligned.Position = Block - 1;
        var buffer = new byte[5];

        Assert.Equal(3, await aligned.ReadAsync(buffer, 1, 3));
        Assert.Equal(data.Skip(Block - 1).Take(3), buffer.Skip(1).Take(3));
        Assert.Equal(Block + 2, aligned.Position);
    }

    [Fact]
    public async Task ArrayWriteAsyncIsAligned()
    {
        var wrapped = new SparseMemoryStream();
        wrapped.SetLength(2 * Block);
        using var aligned = new AligningStream(wrapped, Ownership.Dispose, Block);
        aligned.Position = Block - 1;

        await aligned.WriteAsync([1, 2, 3, 4], 1, 3);

        var content = new byte[2 * Block];
        wrapped.Position = 0;
        wrapped.ReadExactly(content, 0, content.Length);
        Assert.Equal(new byte[] { 2, 3, 4 }, content.Skip(Block - 1).Take(3));
        Assert.Equal(3, content.Count(b => b != 0));
        Assert.Equal(Block + 2, aligned.Position);
    }

    private sealed class ShortReader(MemoryStream storage, bool strict)
        : WrappingStream(FromStream(storage, Ownership.None), Ownership.None)
    {
        public int Reads { get; private set; }

        private int Limit(int count)
        {
            Reads++;
            if (strict)
            {
                Assert.Equal(0, Position % 8);
                Assert.Equal(0, count % 8);
            }
            return Math.Min(count, 2);
        }

        public override int Read(Span<byte> buffer) => base.Read(buffer[..Limit(buffer.Length)]);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token) =>
            base.ReadAsync(buffer[..Limit(buffer.Length)], token);
    }

    // iSCSI segment reads use the submitted position and may return just one segment.
    private sealed class SegmentedDevice(byte[] data)
        : WrappingStream(FromStream(new MemoryStream(data), Ownership.Dispose), Ownership.Dispose)
    {
        public override int Read(Span<byte> buffer)
        {
            Assert.Equal(0, Position % 8);
            Assert.Equal(0, buffer.Length % 8);
            data.AsSpan((int)Position, 8).CopyTo(buffer);
            return 8;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token) =>
            new(Read(buffer.Span));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AlignedContinuationsUseTheNextDeviceOffset(bool asyncIo)
    {
        var data = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        using var stream = new AligningStream(new SegmentedDevice(data), Ownership.Dispose, 8);
        stream.Position = 5;
        var result = new byte[16];
        var count = asyncIo ? await stream.ReadAsync(result, 0, result.Length) : stream.Read(result, 0, result.Length);
        Assert.Equal(result.Length, count);
        Assert.Equal(data.Skip(5).Take(result.Length), result);
        Assert.Equal(21, stream.Position);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApmReportsRefusedOperations(bool passState)
    {
        var original = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        using var storage = new MemoryStream(original.ToArray());
        using var stream = new AligningStream(new ShortReader(storage, true), Ownership.Dispose, 8);
        stream.Position = 3;
        object? state = passState ? new object() : null;
        var callback = new TaskCompletionSource<IAsyncResult>();
        var write = stream.BeginWrite(new byte[1], 0, 1, r => callback.SetResult(r), state);
        Assert.Same(write, await callback.Task);
        Assert.Same(state, write.AsyncState);
        Assert.Throws<IOException>(() => stream.EndWrite(write));
        var read = stream.BeginRead(new byte[1], 0, 1, null, state);
        Assert.Throws<IOException>(() => stream.EndRead(read));
        Assert.Equal(3, stream.Position);
        Assert.Equal(original, storage.ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PartialBlocksPreserveNeighborsAndLength(bool asyncIo)
    {
        using var storage = new MemoryStream();
        var expected = Enumerable.Range(0, 19).Select(i => (byte)i).ToArray();
        storage.Write(expected, 0, expected.Length);
        using var backing = new ShortReader(storage, false);
        using (var stream = new AligningStream(backing, Ownership.None, 8, allowUnalignedReadContinuation: true))
        {
            stream.Position = 3;
            stream.Write(Array.Empty<byte>(), 0, 0);
            await stream.WriteAsync(Array.Empty<byte>(), 0, 0);
            Assert.Equal(0, stream.Read(Array.Empty<byte>(), 0, 0));
            Assert.Equal(0, await stream.ReadAsync(Array.Empty<byte>(), 0, 0));
            Assert.Equal(0, backing.Reads);
            Assert.Equal(3, stream.Position);
            byte[] data = [111, 101, 102, 103, 104];
            if (asyncIo)
            {
                await stream.WriteAsync(data, 1, 4);
            }
            else
            {
                stream.Write(data.AsSpan(1));
            }
            Array.Copy(data, 1, expected, 3, 4);
            Assert.Equal(7, stream.Position);
            Assert.Equal(expected, storage.ToArray());

            stream.Position = 17;
            stream.EndWrite(stream.BeginWrite(data, 2, 1, null, null));
            expected[17] = 102;
            stream.Position = 17;
            var read = new byte[3];
            Assert.Equal(1, stream.EndRead(stream.BeginRead(read, 1, 1, null, null)));
            Assert.Equal(102, read[1]);
            Assert.Equal(expected, storage.ToArray());
            using var dest = new MemoryStream();
            stream.Position = 3;
            await stream.CopyToAsync(dest, 8);
            Assert.Equal(expected.Skip(3), dest.ToArray());
            Assert.Equal(0, await stream.ReadAsync(read, 0, 2));
            stream.Position = 21;
            if (asyncIo)
            {
                await stream.WriteAsync(data, 0, 1);
            }
            else
            {
                stream.Write(data, 0, 1);
            }
            Assert.Equal(22, stream.Length);
            Assert.Equal(expected.Concat(new byte[] { 0, 0, 111 }), storage.ToArray());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                stream.WriteAsync(data, 0, 0, new CancellationToken(true)));
        }
        Assert.True(backing.CanRead);
    }

    [Fact]
    public void StrictDeviceRefusesAnUnalignedFinalSubmissionBeforeWritingTheMiddle()
    {
        using var device = new SparseMemoryStream();
        device.SetLength(10);
        using var stream = new AligningStream(device, Ownership.None, 8);
        Assert.Throws<IOException>(() => stream.Write(new byte[9], 0, 9));
        Assert.Equal(10, device.Length);
        Assert.Equal(0, stream.Position);
        Assert.Empty(device.Extents);
    }

    [Fact]
    public async Task StrictShortReadRefusesBeforeWritingAnyBlock()
    {
        var original = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        using var storage = new MemoryStream(original.ToArray());
        using var backing = new ShortReader(storage, true);
        using var stream = new AligningStream(backing, Ownership.None, 8);
        stream.Position = 0;
        await Assert.ThrowsAsync<IOException>(() => stream.WriteAsync(new byte[17], 0, 17));
        Assert.Equal(0, stream.Position);
        Assert.Equal(original, storage.ToArray());
        stream.Position = 3;
        await Assert.ThrowsAsync<IOException>(() => stream.ReadAsync(new byte[1], 0, 1));
        Assert.Equal(3, stream.Position);
    }
}
