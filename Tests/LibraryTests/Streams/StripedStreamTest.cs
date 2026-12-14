using DiscUtils.Streams;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace LibraryTests.Streams;

public class StripedStreamTest
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task UnexpectedMemberEofStopsAtFirstUnreadByteAndAllowsRetry(int path)
    {
        using var first = new MemoryStream([1, 2, 5, 6]);
        using var second = new MemoryStream([3, 4, 7, 8]);
        using var stream = new StripedStream(2, Ownership.Dispose,
            [new SubStream(first, 0, 4), new InterruptedMember(second)]);
        var buffer = new byte[10];

        Task<int> Read(int offset, int count) => path switch
        {
            0 => Task.FromResult(stream.Read(buffer, offset, count)),
            1 => Task.FromResult(stream.Read(buffer.AsSpan(offset, count))),
            2 => stream.ReadAsync(buffer, offset, count, CancellationToken.None),
            _ => stream.ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask()
        };

        await Assert.ThrowsAsync<EndOfStreamException>(() => Read(1, 8));
        Assert.Equal(2, stream.Position);
        Assert.Equal(6, await Read(3, 6));
        Assert.Equal(new byte[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 0 }, buffer);
        Assert.Equal(0, await Read(0, 1));
    }

    // One unexpected zero followed by short reads. An accidental retry fails the test without hanging.
    private sealed class InterruptedMember(Stream parent) : SubStream(parent, 0, 4)
    {
        private bool _interrupt = true;

        private int Next(int count)
        {
            if (_interrupt && count != 0)
            {
                _interrupt = false;
                return 0;
            }

            return Math.Min(count, 1);
        }

        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Next(count));

        public override int Read(Span<byte> buffer) => base.Read(buffer[..Next(buffer.Length)]);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            await Task.Yield();
            return await base.ReadAsync(buffer[..Next(buffer.Length)], cancellationToken);
        }
    }
}
