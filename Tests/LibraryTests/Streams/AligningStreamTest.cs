using System;
using System.IO;
using System.Linq;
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
    private sealed class BlockOnlyStream(byte[] data) : WrappingStream(SparseStream.FromStream(new MemoryStream(data, writable: false), Ownership.Dispose), Ownership.Dispose)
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
}
