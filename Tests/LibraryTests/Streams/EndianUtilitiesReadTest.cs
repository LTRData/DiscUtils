using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Streams;

namespace LibraryTests.Streams;

public class EndianUtilitiesReadTest
{
    [Theory]
    [InlineData(false, 1, false)]
    [InlineData(true, 1, false)]
    [InlineData(false, 3, true)]
    [InlineData(true, 3, true)]
    public async Task ReadLittleEndianAsyncLeavesAdjacentValues(bool signed, int chunkSize, bool wrapped)
    {
        byte[] fields = [0xA5, 0x78, 0x56, 0x34, 0x80, 0, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF, 0x5A];
        var bytes = new byte[40];
        fields.CopyTo(bytes, 0);
        using var sync = new MemoryStream(bytes) { Position = 1 };
        using var raw = new ArrayReadStream(bytes, chunkSize) { Position = 1 };
        using var wrapper = wrapped ? SparseStream.FromStream(raw, Ownership.None) : null;
        Stream stream = wrapper is null ? raw : wrapper;

        long[] expected = [signed ? unchecked((int)0x80345678u) : 0x80345678L, 0, signed ? -1 : 0xFFFFFFFFL];
        int[] requests = chunkSize == 1 ? [4, 3, 2, 1] : [4, 1];
        foreach (var value in expected)
        {
            var start = stream.Position;
            Assert.Equal(value, Read(sync, signed));
            Assert.Equal(value, await ReadAsync(stream, signed));
            Assert.Equal(start + 4, stream.Position);
            Assert.Equal(sync.Position, stream.Position);
            Assert.Equal(requests, raw.Requests);
            raw.Requests.Clear();
        }

        Assert.Equal(0x5A, await ReadByteAsync(stream));
        Assert.True(raw.CanRead);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadLittleEndianAsyncSucceedsWithExactlyFourBytes(bool signed)
    {
        using var stream = new ArrayReadStream([0x78, 0x56, 0x34, 0x12]);
        Assert.Equal(0x12345678, await ReadAsync(stream, signed));
        Assert.Equal(4, stream.Position);
        Assert.Equal([4], stream.Requests);
        Assert.True(stream.CanRead);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(false, 3)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    [InlineData(true, 3)]
    public async Task ReadLittleEndianAsyncReportsEofAfterAvailableBytes(bool signed, int available)
    {
        var bytes = new byte[1 + available];
        using var sync = new MemoryStream(bytes) { Position = 1 };
        using var stream = new ArrayReadStream(bytes) { Position = 1 };

        Assert.Throws<EndOfStreamException>(() => Read(sync, signed));
        await Assert.ThrowsAsync<EndOfStreamException>(() => ReadAsync(stream, signed));
        Assert.Equal(1 + available, sync.Position);
        Assert.Equal(sync.Position, stream.Position);
        Assert.Equal(available == 0 ? [4] : new[] { 4, 4 - available }, stream.Requests);
        Assert.True(stream.CanRead);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ReadLittleEndianAsyncWaitsForPendingRead(bool signed, bool cancel)
    {
        using var source = new CancellationTokenSource();
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stream = new ArrayReadStream([0x78, 0x56, 0x34, 0x12], 2, completion.Task);
        using var wrapper = SparseStream.FromStream(stream, Ownership.None);
        var read = ReadAsync(wrapper, signed, source.Token);

        try
        {
            Assert.False(read.IsCompleted);
            Assert.Equal(2, stream.Position);
            Assert.Equal(source.Token, stream.LastToken);

            if (cancel)
            {
                source.Cancel();
                Assert.True(stream.CancellationObserved);
                Assert.False(read.IsCompleted);
            }
        }
        finally
        {
            completion.SetResult(true);
        }

        if (cancel)
        {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
            Assert.Equal(source.Token, error.CancellationToken);
            Assert.True(read.IsCanceled);
            Assert.Equal(2, stream.Position);
        }
        else
        {
            Assert.Equal(0x12345678, await read);
            Assert.Equal(4, stream.Position);
            Assert.Equal([4, 2], stream.Requests);
        }

        Assert.True(stream.CanRead);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadLittleEndianAsyncPropagatesFaultAfterProgress(bool signed)
    {
        var fault = new IOException("Backing stream failed");
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stream = new ArrayReadStream([0x78, 0x56, 0x34, 0x12], 2, completion.Task);
        var read = ReadAsync(stream, signed);

        try
        {
            Assert.False(read.IsCompleted);
            Assert.Equal(2, stream.Position);
        }
        finally
        {
            completion.SetException(fault);
        }

        Assert.Same(fault, await Assert.ThrowsAsync<IOException>(() => read));
        Assert.Equal(2, stream.Position);
        Assert.True(stream.CanRead);
    }

    private static long Read(Stream stream, bool signed)
        => signed ? EndianUtilities.ReadInt32LittleEndian(stream) : EndianUtilities.ReadUInt32LittleEndian(stream);

    private static async Task<long> ReadAsync(Stream stream, bool signed, CancellationToken token = default)
        => signed
            ? await EndianUtilities.ReadInt32LittleEndianAsync(stream, token)
            : await EndianUtilities.ReadUInt32LittleEndianAsync(stream, token);

    private static async Task<byte> ReadByteAsync(Stream stream)
    {
        var bytes = new byte[1];
        Assert.Equal(1, await stream.ReadAsync(bytes, 0, bytes.Length));
        return bytes[0];
    }

    // Only the array async overload is implemented, so the memory overload must forward to it.
    private sealed class ArrayReadStream(byte[] bytes, int chunkSize = int.MaxValue, Task? secondRead = null) : Stream
    {
        private readonly MemoryStream _data = new(bytes, writable: false);

        public List<int> Requests { get; } = [];
        public CancellationToken LastToken { get; private set; }
        public bool CancellationObserved { get; private set; }

        public override bool CanRead => _data.CanRead;
        public override bool CanSeek => _data.CanSeek;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position
        {
            get => _data.Position;
            set => _data.Position = value;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Requests.Add(count);
            LastToken = cancellationToken;
            return secondRead is not null && Requests.Count == 2
                ? ReadAfterCompletionAsync(secondRead, buffer, offset, count, cancellationToken)
                : Task.FromResult(_data.Read(buffer, offset, Math.Min(count, chunkSize)));
        }

        private async Task<int> ReadAfterCompletionAsync(Task completion, byte[] buffer, int offset, int count,
            CancellationToken cancellationToken)
        {
            using var registration = cancellationToken.Register(() => CancellationObserved = true);
            await completion.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return _data.Read(buffer, offset, Math.Min(count, chunkSize));
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("Unexpected synchronous read");
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => _data.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _data.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
