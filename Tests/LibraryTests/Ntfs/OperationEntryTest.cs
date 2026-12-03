using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class OperationEntryTest
{
    private static readonly DateTime Earlier = new(2001, 2, 3, 0, 0, 0, DateTimeKind.Utc);
    private static readonly CancellationToken Canceled = new(true);

    [Theory]
    [InlineData(FileMode.Create)]
    [InlineData(FileMode.Truncate)]
    public void OpenModeCanTruncateAndReturnAReadOnlyHandle(FileMode mode)
    {
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        fs.WriteAllBytes("file", new byte[8192]);
        using var handle = fs.OpenFile("file", mode, FileAccess.Read);
        Assert.Equal(0, handle.Length);
        Assert.Equal(-1, handle.ReadByte());
        Assert.False(handle.CanWrite);
        Assert.Throws<IOException>(() => handle.SetLength(8192));
        Assert.Throws<IOException>(() => handle.WriteByte(1));
        using var copy = NtfsTestVolume.RemountReadOnly(image);
        Assert.Equal(0, copy.GetFileLength("file"));
    }

    [Theory]
    [InlineData("resident", false)]
    [InlineData("resident", true)]
    [InlineData("nonresident", false)]
    [InlineData("nonresident", true)]
    [InlineData("sparse", false)]
    [InlineData("sparse", true)]
    [InlineData("compressed", false)]
    [InlineData("compressed", true)]
    [InlineData("named", false)]
    [InlineData("named", true)]
    public async Task EmptyAndCanceledOperationsPreserveFileAndDirtyState(string layout, bool dirty)
    {
        using var image = new MemoryStream();
        using var disk = new RecordingDisk(image);
        using var fs = NtfsTestVolume.Format(disk);
        using (fs.OpenFile("file", FileMode.CreateNew, FileAccess.ReadWrite,
            new NewFileOptions(layout == "compressed", false, null))) { }
        if (layout == "sparse")
            fs.SetAttributes("file", fs.GetAttributes("file") | FileAttributes.SparseFile);
        var path = layout == "named" ? "file:alternate" : "file";
        int length = layout is "resident" or "named" ? 9 : 65536;
        byte[] expected = Enumerable.Repeat((byte)42, length).ToArray();
        fs.WriteAllBytes(path, expected);
        fs.SetLastWriteTimeUtc("file", Earlier);
        using var handle = fs.OpenFile(path, FileMode.Open);
        if (dirty)
        {
            expected[0] = 77;
            handle.WriteByte(77);
        }
        var file = fs.GetFile(fs.GetDirectoryEntry("file")!.Value.Reference);
        var attr = file.GetAttribute(AttributeType.Data, layout == "named" ? "alternate" : null);
        var state = State(fs, attr);
        var before = image.ToArray();
        var bytes = new byte[] { 95 };
        foreach (long position in new long[] { 0, 3, length, length + 8192 })
        {
            handle.Position = position;
            int calls = disk.Calls;
            handle.Write(bytes, 1, 0);
            handle.Write(ReadOnlySpan<byte>.Empty);
            await handle.WriteAsync(bytes, 1, 0);
            await handle.WriteAsync(ReadOnlyMemory<byte>.Empty);
            handle.Clear(0);
            await handle.ClearAsync(0, default);
            foreach (int count in new[] { 0, 1 })
            {
                await IsCanceled(handle.ReadAsync(bytes, 0, count, Canceled));
                await IsCanceled(handle.ReadAsync(bytes.AsMemory(0, count), Canceled).AsTask());
                await IsCanceled(handle.WriteAsync(bytes, 0, count, Canceled));
                await IsCanceled(handle.WriteAsync(bytes.AsMemory(0, count), Canceled).AsTask());
                await IsCanceled(handle.ClearAsync(count, Canceled).AsTask());
            }
            Assert.Equal(95, bytes[0]);
            Assert.Equal(position, handle.Position);
            Assert.Equal(calls, disk.Calls);
            Assert.Null(NtfsTransaction.CurrentFor(file.Context));
        }
        Assert.Equal(state, State(fs, attr));
        Assert.True(before.AsSpan().SequenceEqual(image.ToArray()));
        await handle.FlushAsync();
        using var copy = NtfsTestVolume.RemountReadOnly(image);
        Assert.Equal(expected, copy.ReadAllBytes(path));
        Assert.Equal(!dirty, copy.GetLastWriteTimeUtc("file") == Earlier);
    }

    [Theory]
    [InlineData(false, FileAccess.Read)]
    [InlineData(true, FileAccess.Read)]
    [InlineData(true, FileAccess.ReadWrite)]
    public async Task WritesAreRejectedBeforeConversion(bool readOnlyVolume, FileAccess access)
    {
        using var image = new MemoryStream();
        using var writer = NtfsTestVolume.Format(image);
        writer.WriteAllBytes("file", [42]);
        writer.SetLastWriteTimeUtc("file", Earlier);
        using var copy = readOnlyVolume ? NtfsTestVolume.RemountReadOnly(image) : null;
        var fs = copy ?? writer;
        using var handle = fs.OpenFile("file", FileMode.Open, access);
        var file = fs.GetFile(fs.GetDirectoryEntry("file")!.Value.Reference);
        var attr = file.GetAttribute(AttributeType.Data, null);
        var state = State(fs, attr);
        var before = image.ToArray();
        var destination = new byte[] { 95 };
        await IsCanceled(handle.ReadAsync(destination, 0, 1, Canceled));
        await IsCanceled(handle.ReadAsync(destination.AsMemory(), Canceled).AsTask());
        Assert.Equal(95, destination[0]);
        Assert.Equal(0, handle.Position);
        handle.Position = 8192;
        var bytes = new byte[] { 88 };
        foreach (int count in new[] { 0, 1 })
        {
            Assert.Throws<IOException>(() => handle.Write(bytes, 0, count));
            Assert.Throws<IOException>(() => handle.Write(bytes.AsSpan(0, count)));
            Assert.Throws<IOException>(() => handle.Clear(count));
            foreach (var token in new[] { CancellationToken.None, Canceled })
            {
                await Assert.ThrowsAsync<IOException>(() => handle.WriteAsync(bytes, 0, count, token));
                await Assert.ThrowsAsync<IOException>(() => handle.WriteAsync(bytes.AsMemory(0, count), token).AsTask());
                await Assert.ThrowsAsync<IOException>(() => handle.ClearAsync(count, token).AsTask());
            }
        }
        Assert.Throws<IOException>(() => handle.SetLength(8193));
        Assert.False(handle.CanWrite);
        Assert.False(attr.IsNonResident);
        Assert.Equal(8192, handle.Position);
        Assert.Equal(state, State(fs, attr));
        Assert.True(before.AsSpan().SequenceEqual(image.ToArray()));
        if (!readOnlyVolume)
        {
            handle.Flush();
            using var after = NtfsTestVolume.RemountReadOnly(image);
            Assert.Equal(Earlier, after.GetLastWriteTimeUtc("file"));
            Assert.Equal(new byte[] { 42 }, after.ReadAllBytes("file"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidArgumentsAndWriteOnlyReadsPreserveState(bool inner)
    {
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        fs.WriteAllBytes("file", [42]);
        fs.SetLastWriteTimeUtc("file", Earlier);
        var file = fs.GetFile(fs.GetDirectoryEntry("file")!.Value.Reference);
        using var handle = inner ? file.OpenStream(AttributeType.Data, null, FileAccess.Write)
            : fs.OpenFile("file", FileMode.Open, FileAccess.Write);
        handle.Position = 8192;
        var bytes = new byte[] { 95 };
        var before = image.ToArray();
        Assert.Throws<IOException>(() => handle.Read(bytes, 0, 0));
        Assert.Throws<IOException>(() => handle.Read(bytes.AsSpan()));
        await Assert.ThrowsAsync<IOException>(() => handle.ReadAsync(bytes.AsMemory(), Canceled).AsTask());
        await Assert.ThrowsAsync<IOException>(() => handle.ReadAsync(bytes, 0, 1, Canceled));
        foreach (var (offset, count) in new[] { (-1, 1), (0, -1), (1, 1), (int.MaxValue, 1) })
        {
            Assert.ThrowsAny<ArgumentException>(() => handle.Write(bytes, offset, count));
            await Assert.ThrowsAnyAsync<ArgumentException>(() => handle.WriteAsync(bytes, offset, count, Canceled));
            await Assert.ThrowsAnyAsync<ArgumentException>(() => handle.ReadAsync(bytes, offset, count, Canceled));
        }
        Assert.Throws<ArgumentNullException>(() => handle.Write(null!, 0, 0));
        await Assert.ThrowsAsync<ArgumentNullException>(() => handle.WriteAsync(null!, 0, 0, Canceled));
        await Assert.ThrowsAsync<ArgumentNullException>(() => handle.ReadAsync(null!, 0, 0, Canceled));
        Assert.Throws<ArgumentOutOfRangeException>(() => handle.Clear(-1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => handle.ClearAsync(-1, Canceled).AsTask());
        Assert.Equal(95, bytes[0]);
        Assert.Equal(8192, handle.Position);
        Assert.False(file.GetAttribute(AttributeType.Data, null).IsNonResident);
        Assert.True(before.AsSpan().SequenceEqual(image.ToArray()));
        handle.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => handle.WriteAsync(bytes.AsMemory(), Canceled).AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => handle.ClearAsync(0, Canceled).AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => handle.ReadAsync(bytes.AsMemory(), Canceled).AsTask());
        if (!inner)
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(() => handle.WriteAsync(null!, 0, 0, Canceled));
            await Assert.ThrowsAsync<ArgumentNullException>(() => handle.ReadAsync(null!, 0, 0, Canceled));
        }
        Assert.Equal(Earlier, fs.GetLastWriteTimeUtc("file"));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task DirectBufferCancellationPrecedesAccessToData(bool logical, bool resident)
    {
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        fs.WriteAllBytes("file", new byte[resident ? 9 : 8192]);
        using var handle = fs.OpenFile("file", FileMode.Open);
        // The nonresident logical reader would return zeros in this tail.
        if (!resident) handle.SetLength(16384);
        handle.Flush();
        var file = fs.GetFile(fs.GetDirectoryEntry("file")!.Value.Reference);
        var attr = file.GetAttribute(AttributeType.Data, null);
        IBuffer buffer = logical ? attr.GetDataBuffer() : attr.RawBuffer;
        var before = image.ToArray();
        var state = State(fs, attr);
        var bytes = new byte[] { 95 };
        foreach (int count in new[] { 0, 1 })
        {
            await IsCanceled(buffer.ReadAsync(resident ? 0 : 8192, bytes.AsMemory(0, count), Canceled).AsTask());
            await IsCanceled(buffer.WriteAsync(32768, bytes.AsMemory(0, count), Canceled).AsTask());
            await IsCanceled(buffer.ClearAsync(32768, count, Canceled).AsTask());
        }
        if (buffer is NonResidentAttributeBuffer raw)
            await IsCanceled(raw.SetCapacityAsync(32768, Canceled).AsTask());
        Assert.Equal(95, bytes[0]);
        Assert.Equal(state, State(fs, attr));
        Assert.True(before.AsSpan().SequenceEqual(image.ToArray()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectedRequestsStopBeforePluginDispatch(bool publicHandle)
    {
        const int tag = 0x125722;
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        fs.WriteAllBytes("file", [42]);
        fs.SetReparsePoint("file", new DiscUtils.ReparsePoint(tag, []));
        var file = fs.GetFile(fs.GetDirectoryEntry("file")!.Value.Reference);
        Assert.True(NtfsFileSystem.ReparsePlugins.TryAdd(tag, (_, _, attr, access, _, _) =>
            new RejectIo(attr.Open(access))));
        try
        {
            using var handle = publicHandle ? fs.OpenFile("file", FileMode.Open)
                : file.OpenStream(AttributeType.Data, null, FileAccess.ReadWrite);
            var bytes = new byte[] { 95 };
            handle.Position = 16384;
            await IsCanceled(handle.ReadAsync(bytes, 0, 1, Canceled));
            await IsCanceled(handle.ReadAsync(bytes.AsMemory(), Canceled).AsTask());
            await IsCanceled(handle.WriteAsync(bytes, 0, 1, Canceled));
            await IsCanceled(handle.WriteAsync(bytes.AsMemory(), Canceled).AsTask());
            await IsCanceled(handle.ClearAsync(1, Canceled).AsTask());
            await handle.WriteAsync(bytes, 0, 0, default);
            await handle.WriteAsync(ReadOnlyMemory<byte>.Empty);
            await handle.ClearAsync(0, default);
            Assert.Equal(95, bytes[0]);
            Assert.Equal(16384, handle.Position);
            Assert.False(file.GetAttribute(AttributeType.Data, null).IsNonResident);
        }
        finally
        {
            NtfsFileSystem.ReparsePlugins.TryRemove(tag, out _);
        }
    }

    private sealed class RejectIo(SparseStream wrapped)
        : WrappingMappedStream<SparseStream>(wrapped, Ownership.Dispose, null)
    {
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            throw new InvalidOperationException("Unexpected array read");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token) =>
            throw new InvalidOperationException("Unexpected memory read");
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            throw new InvalidOperationException("Unexpected array write");
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token) =>
            throw new InvalidOperationException("Unexpected memory write");
    }

    private static (bool, long, long, long, long) State(NtfsFileSystem fs, NtfsAttribute attr) =>
        (attr.IsNonResident, attr.Length, attr.PrimaryRecord.InitializedDataLength, attr.PrimaryRecord.AllocatedLength, fs.UsedSpace);

    private static async Task IsCanceled(Task task)
    {
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(Canceled, error.CancellationToken);
        Assert.True(task.IsCanceled);
    }

    private sealed class RecordingDisk(MemoryStream image)
        : WrappingMappedStream<MemoryStream>(image, Ownership.None, null)
    {
        public int Calls;
        public override int Read(byte[] data, int offset, int count) { Calls++; return base.Read(data, offset, count); }
        public override int Read(Span<byte> data) { Calls++; return base.Read(data); }
        public override void Write(byte[] data, int offset, int count) { Calls++; base.Write(data, offset, count); }
        public override void Write(ReadOnlySpan<byte> data) { Calls++; base.Write(data); }
    }
}
