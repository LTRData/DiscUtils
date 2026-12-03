using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class BufferFlushIntegrationTest
{
    [Theory]
    [InlineData(2)]
    [InlineData(16384)]
    public async Task RewrappedAttributeBuffersRejectEvenWhenForwardingIsSuppressed(int length)
    {
        using var image = new MemoryStream();
        using var disk = new FaultedStorageTest.RecordingStorage(image);
        using var fs = NtfsTestVolume.Format(disk);
        fs.WriteAllBytes("sample", new byte[length]);
        var file = fs.GetFile(fs.GetDirectoryEntry("sample")!.Value.Reference);
        var entry = fs.GetMasterFileTable()[file.IndexInMft];
        var attribute = entry.EnumerateAttributes(AttributeType.Data).Single();
        var record = file.GetAttribute(attribute.Identifier, AttributeType.Data);
        using var handle = fs.OpenFile("sample", FileMode.Open);
        using var inner = file.OpenStream(AttributeType.Data, null, FileAccess.ReadWrite);
        using var publicAttribute = entry.Open(attribute, FileAccess.ReadWrite);
        using var handleBuffer = new StreamBuffer(handle, Ownership.None);
        using var innerBuffer = new StreamBuffer(inner, Ownership.None);
        using var attributeBuffer = new StreamBuffer(publicAttribute, Ownership.None);
        using var deviceBuffer = new StreamBuffer(file.Context.RawStream, Ownership.None);
        var buffers = new IBuffer[] { entry.GetRawBuffer(attribute), attribute.Content, record.GetDataBuffer(),
            record.PrimaryRecord.GetReadOnlyDataBuffer(file.Context), handleBuffer, innerBuffer, attributeBuffer, deviceBuffer };
        using var slice = new SubBuffer(buffers[0], 0, length);
        using var retained = new BufferStream(slice, FileAccess.Read);
        using var nested = new StreamBuffer(retained, Ownership.None);
        var views = (from buffer in buffers.Concat(new IBuffer[] { slice, nested })
                     from access in new[] { FileAccess.Read, FileAccess.ReadWrite }
                     select new BufferStream(buffer, access)).ToArray();
        var cause = new IOException("structural failure");
        var before = image.ToArray();
        var calls = disk.Calls;
        try
        {
            file.State.SetFault("retained buffer", cause);
            foreach (var view in views)
            {
                Assert.Same(cause, Assert.Throws<IOException>(view.Flush).InnerException!.InnerException);
                foreach (var token in new[] { CancellationToken.None, new CancellationToken(true) })
                {
                    var task = view.FlushAsync(token);
                    Assert.Same(cause, (await Assert.ThrowsAsync<IOException>(() => task)).InnerException!.InnerException);
                    Assert.True(task.IsFaulted);
                }
            }
        }
        finally
        {
            foreach (var view in views) view.Dispose();
        }
        publicAttribute.Dispose();
        inner.Dispose();
        handle.Dispose();
        fs.Dispose();
        Assert.Equal(calls, disk.Calls);
        Assert.True(before.AsSpan().SequenceEqual(image.ToArray()));
        Assert.True(image.CanWrite);
    }

    [Fact]
    public async Task WriteOnlyHandlePublishesAndReadOnlyRemountCanFlush()
    {
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        using var file = fs.OpenFile("sample", FileMode.Create, FileAccess.Write);
        await file.WriteAsync(new byte[] { 42 }.AsMemory());
        await file.FlushAsync();
        using var copy = NtfsTestVolume.RemountReadOnly(image);
        using var read = copy.OpenFile("sample", FileMode.Open, FileAccess.Read);
        read.Flush();
        await read.FlushAsync();
        Assert.Equal(42, read.ReadByte());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SubmittedBitmapEditRequiresOneOrdinaryFlush(bool asyncIo, bool fail)
    {
        var state = new NtfsMountState();
        using var buffer = new BitmapStorage();
        using var stream = new BufferStream(buffer, FileAccess.ReadWrite);
        using var guarded = new NtfsStorageStream(state, stream, Ownership.None);
        using var bitmap = new Bitmap(guarded, 512, state);
        using var source = new CancellationTokenSource();
        var cause = new IOException("required ordinary flush");
        buffer.Submitted = source.Cancel;
        buffer.Failure = fail ? cause : null;
        async Task Edit(bool present, CancellationToken token)
        {
            if (asyncIo)
            {
                if (present) await bitmap.MarkPresentRangeAsync(8, 8, token);
                else await bitmap.MarkAbsentRangeAsync(8, 8, token);
            }
            else if (present) bitmap.MarkPresentRange(8, 8);
            else bitmap.MarkAbsentRange(8, 8);
        }

        if (fail)
        {
            Assert.Same(cause, await Assert.ThrowsAsync<IOException>(() => Edit(true, source.Token)));
            Assert.Same(cause, Assert.Throws<IOException>(state.ThrowIfFaulted).InnerException!.InnerException);
            bitmap.Dispose();
        }
        else
        {
            await Edit(true, source.Token);
            Assert.False(state.IsFaulted);
        }
        Assert.Equal(255, buffer.Bytes[1]);
        Assert.Equal("WF", string.Concat(buffer.Calls));
        Assert.True(source.IsCancellationRequested);
        if (!fail)
        {
            await Edit(false, default);
            Assert.Equal(0, buffer.Bytes[1]);
            Assert.Equal("WFWF", string.Concat(buffer.Calls));
        }
    }

    private sealed class BitmapStorage : DiscUtils.Streams.Buffer
    {
        public readonly byte[] Bytes = new byte[64];
        public readonly List<char> Calls = new();
        public Action? Submitted;
        public IOException? Failure;
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override long Capacity => Bytes.Length;
        public override int Read(long pos, Span<byte> data)
        {
            var bytes = Bytes.AsSpan((int)pos);
            int length = Math.Min(bytes.Length, data.Length);
            bytes.Slice(0, length).CopyTo(data);
            return length;
        }
        public override void Write(long pos, ReadOnlySpan<byte> data)
        {
            data.CopyTo(Bytes.AsSpan((int)pos));
            Calls.Add('W');
            Submitted?.Invoke();
        }
        public override ValueTask WriteAsync(long pos, ReadOnlyMemory<byte> data, CancellationToken token)
        {
            Assert.False(token.CanBeCanceled);
            Write(pos, data.Span);
            return default;
        }
        public override void Flush()
        {
            Calls.Add('F');
            if (Failure != null) throw Failure;
        }
        public override void SetCapacity(long value) => throw new NotSupportedException();
        public override IEnumerable<StreamExtent> GetExtentsInRange(long start, long count) => [new(start, count)];
    }
}
