using DiscUtils;
using DiscUtils.Ntfs;
using DiscUtils.Streams;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LibraryTests.Ntfs;

public class FaultedHandleTest
{
    private readonly IOException _cause = new("synthetic structural failure");

    private void Reject(Action operation) =>
        Assert.Same(_cause, Assert.Throws<IOException>(operation).InnerException!.InnerException);

    private async Task RejectAsync(Func<Task> operation) =>
        Assert.Same(_cause, (await Assert.ThrowsAsync<IOException>(operation)).InnerException!.InnerException);

    [Theory]
    [InlineData("resident", FileAccess.Read, false)]
    [InlineData("resident", FileAccess.Write, false)]
    [InlineData("nonresident", FileAccess.ReadWrite, false)]
    [InlineData("sparse", FileAccess.ReadWrite, false)]
    [InlineData("compressed", FileAccess.ReadWrite, false)]
    [InlineData("resident:named", FileAccess.ReadWrite, false)]
    [InlineData("resident", FileAccess.Read, true)]
    public async Task ExistingFileRejectsBeforeValidationOrDirtying(string path, FileAccess access, bool readOnly)
    {
        using var image = new MemoryStream();
        using var disk = new FaultedStorageTest.RecordingStorage(image);
        using var writable = NtfsTestVolume.Format(disk);
        writable.WriteAllBytes("resident", [42]);
        if (path == "sparse" || path == "compressed")
        {
            writable.WriteAllBytes(path, []);
            writable.SetAttributes(path, path == "sparse" ? FileAttributes.SparseFile : FileAttributes.Compressed);
        }
        writable.WriteAllBytes(path, path.StartsWith("resident", StringComparison.Ordinal) ? [42] : new byte[16384]);
        using var snapshot = readOnly ? NtfsTestVolume.RemountReadOnly(image) : null;
        var fs = snapshot ?? writable;
        using var file = fs.OpenFile(path, FileMode.Open, access);
        var owner = fs.GetFile(fs.GetDirectoryEntry(path.Split(':')[0])!.Value.Reference);
        var dirty = owner.MftRecordIsDirty;
        var bytes = new byte[1];
        var cancelled = new CancellationToken(true);
        var calls = disk.Calls;
        var persisted = image.ToArray();
        var extents = file.Extents;
        file.Position = 1;
        owner.Context.State.SetFault(path, _cause);

        Assert.False(fs.CanWrite);
        Assert.False(file.CanRead);
        Assert.False(file.CanWrite);
        Assert.False(file.CanSeek);
        Reject(() => Assert.Equal(0, file.Read(null!, -1, 0)));
        Reject(() => Assert.Equal(1, file.Read(bytes.AsSpan())));
        await RejectAsync(() => file.ReadAsync(null!, -1, 0, cancelled));
        await RejectAsync(() => file.ReadAsync(bytes.AsMemory(), cancelled).AsTask());
        Reject(() => file.Write(null!, -1, 0));
        Reject(() => file.Write(bytes.AsSpan()));
        await RejectAsync(() => file.WriteAsync(null!, -1, 0, cancelled));
        await RejectAsync(() => file.WriteAsync(bytes.AsMemory(), cancelled).AsTask());
        Reject(() => file.Clear(0));
        await RejectAsync(() => file.ClearAsync(-1, cancelled).AsTask());
        Reject(() => file.SetLength(-1));
        Reject(() => file.Position = 4);
        Reject(() => _ = file.Position);
        Reject(() => _ = file.Length);
        Reject(() => file.Seek(0, SeekOrigin.End));
        Reject(() => extents.ToArray());
        Reject(file.Flush);
        Reject(() => file.Flush(true));
        await RejectAsync(() => file.FlushAsync(cancelled));
        file.Dispose();
        Assert.Throws<ObjectDisposedException>(() => file.ReadByte());
        Assert.Equal(dirty, owner.MftRecordIsDirty);
        Assert.Equal(calls, disk.Calls);
        Assert.True(persisted.AsSpan().SequenceEqual(image.ToArray()));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(16384)]
    public async Task RetainedRecordBuffersAndAllocationCachesReject(int size)
    {
        using var disk = new MemoryStream();
        using var fs = NtfsTestVolume.Format(disk);
        fs.WriteAllBytes("file", new byte[size]);
        var file = fs.GetFile(fs.GetDirectoryEntry("file")!.Value.Reference);
        var context = file.Context;
        var mft = fs.GetMasterFileTable();
        var entry = mft[file.IndexInMft];
        var attribute = entry.EnumerateAttributes(AttributeType.Data).Single();
        var record = file.GetAttribute(attribute.Identifier, AttributeType.Data);
        var logical = record.GetDataBuffer();
        var raw = entry.GetRawBuffer(attribute);
        var content = attribute.Content;
        using var direct = record.Open(FileAccess.ReadWrite);
        using var publicStream = entry.Open(attribute, FileAccess.ReadWrite);
        using var iterator = entry.EnumerateAttributes(AttributeType.Data).GetEnumerator();
        Assert.True(iterator.MoveNext());
        var used = fs.UsedSpace;
        var bitmap = context.ClusterBitmap.Bitmap;
        var extents = logical.Extents;
        var runs = entry.GetCookedDataRuns(attribute);
        if (!attribute.IsResident)
        {
            var copy = runs.First()[0];
            var length = copy.Length;
            copy.Length++;
            Assert.Equal(length, runs.First()[0].Length);
        }
        byte[] bytes = [73];
        // Inspect the actual resident record as a test oracle for rejected memory-only writes.
        var resident = record.PrimaryRecord as ResidentAttributeRecord;
        var encoded = new byte[record.PrimaryRecord.Size];
        resident?.Write(encoded);
        var recordBuffer = record.PrimaryRecord.GetReadOnlyDataBuffer(context);
        var dirty = file.MftRecordIsDirty;
        context.State.SetFault("inspection", _cause);
        foreach (var buffer in new IBuffer[] { raw, logical, content, recordBuffer })
        {
            Assert.False(buffer.CanWrite);
            Reject(() => _ = buffer.Capacity);
            Reject(() => buffer.Read(size, bytes, 0, 0));
            Reject(() => buffer.Read(0, bytes.AsSpan()));
            await RejectAsync(() => buffer.ReadAsync(0, bytes, default).AsTask());
            Reject(() => buffer.Write(0, bytes.AsSpan()));
            await RejectAsync(() => buffer.WriteAsync(0, bytes, default).AsTask());
            Reject(() => buffer.Clear(0, 0));
            await RejectAsync(() => buffer.ClearAsync(0, 0, default).AsTask());
            Reject(() => buffer.SetCapacity(0));
            Reject(buffer.Flush);
        }
        Reject(() => direct.Position = 2);
        Reject(direct.Flush);
        Reject(publicStream.Flush);
        Reject(() => logical.MapPosition(0));
        Reject(() => extents.ToArray());
        Reject(() => iterator.MoveNext());
        Reject(() => runs.ToArray());
        Reject(() => _ = entry.Attributes);
        Reject(() => _ = attribute.Content);
        Reject(() => _ = mft[entry.Index]);
        Reject(() => fs.IsClusterInUse(0));
        Reject(() => _ = fs.UsedSpace);
        Reject(() => bitmap.MarkPresentRange(0, 0));
        Reject(() => context.ClusterBitmap.AllocateClusters(1, -1, false, 0));
        Reject(() => file.UpdateRecordInMft());
        if (resident != null)
        {
            Reject(() => resident.DataBuffer.Write(0, bytes.AsSpan()));
            var after = new byte[resident.Size];
            resident.Write(after);
            Assert.Equal(encoded, after);
        }
        Assert.Equal(dirty, file.MftRecordIsDirty);
        Assert.True(used > 0);
    }

    [Fact]
    public void NamespaceAndDeferredStepsRejectWhileAnotherMountRemainsUsable()
    {
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        fs.WriteAllBytes("first", [1]);
        fs.WriteAllBytes("second", [2]);
        using var otherImage = new MemoryStream();
        using var other = NtfsTestVolume.Format(otherImage);
        var mount = fs.GetFile(fs.GetDirectoryEntry("first")!.Value.Reference).Context;
        using var ambient = NtfsTransaction.Begin(mount);
        var caller = NtfsTransaction.CurrentFor(mount);
        using var entries = fs.GetFiles("").GetEnumerator();
        var deferred = fs.GetFileSystemEntries("");
        Assert.True(entries.MoveNext());
        mount.State.SetFault("directory", _cause);
        Reject(() => entries.MoveNext());
        Reject(() => deferred.ToArray());
        Reject(() => fs.OpenFile("first", FileMode.Open));
        Reject(() => fs.OpenFile("third", FileMode.Create));
        Reject(() => fs.OpenFile("first", FileMode.Truncate));
        Reject(() => fs.MoveFile("first", "third"));
        Reject(() => fs.DeleteFile("first"));
        Reject(() => fs.CreateDirectory("dir"));
        Reject(() => fs.CreateHardLink("first", "alias"));
        Reject(() => fs.SetLastWriteTimeUtc("first", DateTime.UtcNow));
        Reject(() => fs.SetAttributes("first", FileAttributes.Hidden));
        Reject(() => fs.SetReparsePoint("first", new ReparsePoint(13, [])));
        Reject(() => fs.VolumeLabel = "restricted");
        Reject(() => fs.FileExists("first"));
        Reject(() => fs.GetFileInfo("first"));
        entries.Dispose();
        other.WriteAllBytes("live", [3]);
        Assert.Equal(3, other.ReadAllBytes("live")[0]);
        using var reopened = NtfsTestVolume.RemountReadOnly(image);
        Assert.Equal(1, reopened.ReadAllBytes("first")[0]);
        Assert.Same(caller, NtfsTransaction.CurrentFor(mount));
    }

    [Fact]
    public async Task ActivationDuringFlushPreservesPendingMetadataAndCursor()
    {
        using var image = new MemoryStream();
        using var device = new FaultedStorageTest.RecordingStorage(image);
        using var fs = NtfsTestVolume.Format(device);
        fs.WriteAllBytes("file", [1, 2]);
        var file = fs.GetFile(fs.GetDirectoryEntry("file")!.Value.Reference);
        var selected = new MemoryStream(new byte[8]);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handle = NtfsTestVolume.WrapFile(fs, "file", data => new PendingFlush(data, selected, release.Task));
        handle.WriteByte(3);
        var pending = handle.FlushAsync();
        Assert.False(pending.IsCompleted);
        var position = selected.Position;
        var before = image.ToArray();
        var calls = device.Calls;
        var dirty = file.MftRecordIsDirty;
        file.State.SetFault("suspended flush", _cause);
        Reject(() => handle.Position = 5);
        Reject(() => handle.WriteByte(4));
        Reject(() => handle.Clear(1));
        Assert.Equal(position, selected.Position);
        release.SetResult(true);
        await RejectAsync(() => pending);
        Assert.Equal(dirty, file.MftRecordIsDirty);
        handle.Dispose();
        Assert.False(selected.CanRead);
        Assert.Equal(calls, device.Calls);
        Assert.True(before.AsSpan().SequenceEqual(image.ToArray()));
    }

    private sealed class PendingFlush(SparseStream attribute, MemoryStream cursor, Task release)
        : WrappingMappedStream<SparseStream>(attribute, Ownership.Dispose, null)
    {
        public override long Position { get => cursor.Position; set => cursor.Position = value; }
        public override void Write(ReadOnlySpan<byte> buffer) => cursor.Write(buffer.ToArray(), 0, buffer.Length);
        public override Task FlushAsync(CancellationToken token) => release;
        protected override void Dispose(bool disposing)
        {
            if (disposing) cursor.Dispose();
            base.Dispose(disposing);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HandlerIsReleasedOnceAndIndependentReleaseErrorsSurvive(bool failRelease)
    {
        uint tag = failRelease ? 0x125731u : 0x125730u;
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        fs.WriteAllBytes("file", [1]);
        fs.SetReparsePoint("file", new ReparsePoint((int)tag, []));
        var state = fs.GetFile(fs.GetDirectoryEntry("file")!.Value.Reference).Context.State;
        int opens = 0, closes = 0, seeks = 0;
        var releaseError = new IOException("handler resource release");
        Assert.True(NtfsFileSystem.ReparsePlugins.TryAdd(tag, (_, _, attr, access, _, _) =>
        {
            opens++;
            return new Handler(attr.Open(access), () => seeks++, () =>
            {
                closes++;
                if (failRelease) throw releaseError;
            });
        }));
        try
        {
            using var stream = fs.OpenFile("file", FileMode.Open);
            state.SetFault("handler", _cause);
            Reject(() => fs.OpenFile("file", FileMode.Open));
            Reject(() => stream.Seek(1, SeekOrigin.Begin));
            if (failRelease)
                Assert.Same(releaseError, Assert.Throws<IOException>(stream.Dispose));
            stream.Dispose();
            Assert.Equal(1, opens);
            Assert.Equal(1, closes);
            Assert.Equal(0, seeks);
        }
        finally
        {
            NtfsFileSystem.ReparsePlugins.TryRemove(tag, out _);
        }
    }

    private sealed class Handler(SparseStream owned, Action seek, Action close)
        : WrappingMappedStream<SparseStream>(owned, Ownership.Dispose, null)
    {
        public override long Seek(long offset, SeekOrigin origin)
        {
            seek();
            return base.Seek(offset, origin);
        }

        protected override void Dispose(bool disposing)
        {
            try
            {
                if (disposing)
                {
                    close();
                    WrappedStream.Flush();
                }
            }
            finally
            {
                base.Dispose(disposing);
            }
        }
    }
}
