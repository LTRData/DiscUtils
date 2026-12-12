using DiscUtils.Iso9660;
using DiscUtils.Streams;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LibraryTests.Iso9660;

public class ExtentStreamTest
{
    private const int SectorSize = 2048;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAcrossRecordBoundary(bool multiExtent)
    {
        var first = Enumerable.Range(0, SectorSize).Select(static i => (byte)(i % 239)).ToArray();
        byte[] last = [33, 44, 55, 66, 77];
        var expected = multiExtent ? first.Concat(last).ToArray() : first;
        using var image = new GatedImage(BuildImage(first, last, multiExtent));
        using var reader = new CDReader(image, false, true);
        using var other = reader.OpenFile("ONE.BIN", FileMode.Open, FileAccess.Read);
        using (var file = reader.OpenFile("ONE.BIN", FileMode.Open, FileAccess.Read))
        {
            Assert.True(file.CanRead);
            Assert.True(file.CanSeek);
            Assert.False(file.CanWrite);
            Assert.Throws<IOException>(() => file.WriteByte(0));
            Assert.Throws<IOException>(() => file.SetLength(0));
            Assert.Equal(expected.Length, file.Length);
            Assert.Equal(multiExtent ? 2 : 1, reader.PathToExtents("ONE.BIN").Count());
            Assert.Equal(expected.Length, file.Extents.Sum(static extent => extent.Length));
            Assert.Empty(file.GetExtentsInRange(file.Length, 1));

            var contents = new byte[expected.Length];
            Assert.Equal(contents.Length, file.Read(contents, 0, contents.Length));
            Assert.Equal(expected, contents);
            Assert.Equal(-1, file.ReadByte());
            Assert.Equal(0, other.Position);

            const int start = SectorSize - 2;
            Assert.Equal(start, file.Seek(start, SeekOrigin.Begin));
            var buffer = new byte[9];
            using var source = new CancellationTokenSource();
            var gate = image.BlockReads();
            var pending = file.ReadAsync(buffer.AsMemory(), source.Token);
            Assert.False(pending.IsCompleted);
            Assert.Equal(source.Token, image.LastToken);
            Assert.Equal(start, file.Position);
            gate.SetResult(true);
            var count = await pending;
            Assert.Equal(expected.Skip(start), buffer.Take(count));
            Assert.Equal(file.Length, file.Position);
        }

        Assert.True(image.CanRead);
        Assert.Equal(first[0], other.ReadByte());
        other.Position = SectorSize;
        Assert.Equal(multiExtent ? last[0] : -1, other.ReadByte());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedAndCanceledReadsCanBeRetried(bool multiExtent)
    {
        using var image = new GatedImage(BuildImage(new byte[SectorSize], [7], multiExtent));
        using var reader = new CDReader(image, false, true);
        using var file = reader.OpenFile("ONE.BIN", FileMode.Open, FileAccess.Read);
        var buffer = new byte[2];
        file.Position = SectorSize - 1;
        var gate = image.BlockReads();
        var failed = file.ReadAsync(buffer, 0, buffer.Length);
        gate.SetException(new IOException("Injected image read failure"));
        await Assert.ThrowsAsync<IOException>(() => failed);
        Assert.Equal(SectorSize - 1, file.Position);

        using var source = new CancellationTokenSource();
        image.BlockReads();
        var canceled = file.ReadAsync(buffer, 0, buffer.Length, source.Token);
        Assert.False(canceled.IsCompleted);
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        Assert.Equal(SectorSize - 1, file.Position);

        image.BlockReads().SetResult(true);
        Assert.Equal(multiExtent ? 2 : 1, await file.ReadAsync(buffer, 0, buffer.Length));
        Assert.Equal(multiExtent ? 7 : 0, buffer[1]);
    }

    [Fact]
    public void EmptyRecordHasNoReadableRange()
    {
        using var image = new MemoryStream(BuildImage([], [7], false));
        using var reader = new CDReader(image, false, true);
        using var file = reader.OpenFile("ONE.BIN", FileMode.Open, FileAccess.Read);
        Assert.Equal(0, file.Length);
        Assert.Equal(new StreamExtent(0, 0), Assert.Single(file.Extents));
        Assert.Empty(file.GetExtentsInRange(0, 1));
        Assert.Equal(-1, file.ReadByte());
    }

    private static byte[] BuildImage(byte[] first, byte[] last, bool multiExtent)
    {
        var builder = new CDBuilder { UseJoliet = false, VolumeIdentifier = "TEST" };
        builder.AddFile("ONE.BIN", first);
        builder.AddFile("TWO.BIN", last);
        using var disc = builder.Build();
        using var output = new MemoryStream();
        disc.CopyTo(output);
        var image = output.ToArray();
        if (multiExtent)
        {
            // ECMA-119 (5th ed.), 10.1 and table 10. Join two adjacent records by
            // setting bit 7 at byte 26 and matching the identifiers at byte 34.
            var one = image.AsSpan().IndexOf("ONE.BIN"u8);
            var two = image.AsSpan().IndexOf("TWO.BIN"u8);
            Assert.True(one >= 33);
            Assert.Equal(one + image[one - 33], two);
            image[one - 8] |= 0x80;
            "ONE"u8.CopyTo(image.AsSpan(two));
        }

        return image;
    }

    private sealed class GatedImage(byte[] data) : MemoryStream(data, writable: false)
    {
        private TaskCompletionSource<bool>? _gate;

        public CancellationToken LastToken { get; private set; }

        public TaskCompletionSource<bool> BlockReads()
            => _gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await WaitForReadAsync(cancellationToken).ConfigureAwait(false);
            return base.Read(buffer, offset, count);
        }

#if NETCOREAPP
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await WaitForReadAsync(cancellationToken).ConfigureAwait(false);
            return base.Read(buffer.Span);
        }
#endif

        private async Task WaitForReadAsync(CancellationToken cancellationToken)
        {
            LastToken = cancellationToken;
            if (_gate is { } gate)
            {
                using var registration = cancellationToken.Register(() => gate.TrySetCanceled());
                await gate.Task.ConfigureAwait(false);
            }
        }
    }
}
