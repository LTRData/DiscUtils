using System;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public sealed class OpenFileLifetimeTest
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void FinalUnlinkAndOverwriteRejectOpenVictim(bool namedStream, bool overwrite)
    {
        using var image = new MemoryStream();
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.WriteAllBytes("victim", [1, 2, 3]);
            fs.WriteAllBytes("victim:stream", [4, 5, 6]);
            fs.WriteAllBytes("source", [7, 8, 9]);
            using (var handle = fs.OpenFile(namedStream ? "victim:stream" : "victim", FileMode.Open, FileAccess.Read))
            {
                var before = image.ToArray();
                if (overwrite)
                {
                    Assert.Throws<IOException>(() => fs.CopyFile("source", "victim", true));
                    Assert.Throws<IOException>(() => fs.MoveFile("source", "victim", true));
                }
                else
                {
                    Assert.Throws<IOException>(() => fs.DeleteFile("victim"));
                }

                Assert.Equal(before, image.ToArray());
                Assert.Equal(namedStream ? 4 : 1, handle.ReadByte());

                using var freshImage = new MemoryStream(before, writable: false);
                using var fresh = new NtfsFileSystem(freshImage);
                Assert.Equal([1, 2, 3], fresh.ReadAllBytes("victim"));
                Assert.Equal([4, 5, 6], fresh.ReadAllBytes("victim:stream"));
                Assert.Equal([7, 8, 9], fresh.ReadAllBytes("source"));
            }

            if (overwrite)
            {
                fs.MoveFile("source", "victim", true);
            }
            else
            {
                fs.DeleteFile("victim");
            }
        }

        using var reopened = NtfsTestVolume.RemountReadOnly(image);
        if (overwrite)
        {
            Assert.Equal([7, 8, 9], reopened.ReadAllBytes("victim"));
        }
        else
        {
            Assert.False(reopened.FileExists("victim"));
        }
    }

    [Theory]
    [InlineData(false, 8)]
    [InlineData(true, 16384)]
    public void OpenAlternateStreamIsProtectedAcrossEntryPointsAndLinks(bool mftOpen, int size)
    {
        using var image = new MemoryStream();
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.NtfsOptions.ShortNameCreation = ShortFileNameOption.Disabled;
            var expected = new byte[size];
            expected[0] = 17;
            fs.WriteAllBytes("original", [1]);
            fs.WriteAllBytes("original:protected", expected);
            fs.WriteAllBytes("original:other", [8]);
            fs.CreateHardLink("original", "alias");
            var entry = fs.GetMasterFileTable()[fs.GetFileId("original") & 0x0000ffffffffffffL];
            var attribute = entry.EnumerateAttributes(AttributeType.Data).Single(attr => attr.Name == "protected");
            using (var handle = mftOpen
                ? entry.Open(attribute, FileAccess.ReadWrite)
                : fs.OpenFile("original:protected", FileMode.Open, FileAccess.ReadWrite))
            {
                Assert.Throws<IOException>(() => fs.DeleteFile("alias:protected:$DATA"));
                fs.DeleteFile("alias:other");
                fs.DeleteFile("original");
                Assert.False(fs.FileExists("original"));
                Assert.Throws<IOException>(() => fs.DeleteFile("alias"));
                Assert.Equal(17, handle.ReadByte());
                handle.SetLength(2);
                handle.Flush();
                using var snapshot = NtfsTestVolume.RemountReadOnly(image);
                Assert.Equal([17, 0], snapshot.ReadAllBytes("alias:protected"));
                Assert.False(snapshot.FileExists("alias:other"));
            }

            fs.DeleteFile("alias:protected");
            fs.WriteAllBytes("alias:protected", [99]);
        }

        using var reopened = NtfsTestVolume.RemountReadOnly(image);
        Assert.Equal([1], reopened.ReadAllBytes("alias"));
        Assert.Equal([99], reopened.ReadAllBytes("alias:protected"));
    }

    [Fact]
    public void RecursiveDeleteChecksProjectedLastLinkBeforeChangingTree()
    {
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        fs.NtfsOptions.ShortNameCreation = ShortFileNameOption.Disabled;
        fs.CreateDirectory("tree");
        fs.CreateDirectory("tree/sub");
        fs.WriteAllBytes("tree/first", [9]);
        fs.WriteAllBytes("tree/original", [27]);
        fs.CreateHardLink("tree/original", "tree/sub/alias");
        using (var handle = fs.OpenFile("tree/original", FileMode.Open, FileAccess.Read))
        {
            var before = image.ToArray();
            Assert.Throws<IOException>(() => fs.DeleteDirectory("tree", recursive: true));
            Assert.Equal(before, image.ToArray());
            Assert.Equal(27, handle.ReadByte());
        }

        fs.DeleteDirectory("tree", recursive: true);
        using var reopened = NtfsTestVolume.RemountReadOnly(image);
        Assert.False(reopened.DirectoryExists("tree"));
    }

    [Fact]
    public void LegacyRawStreamKeepsItsAttributeOpen()
    {
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        fs.WriteAllBytes("file:stream", [7, 8]);
#pragma warning disable CS0618 // Cover the legacy public access path.
        using (var handle = fs.OpenRawStream("file", AttributeType.Data, "stream", FileAccess.Read))
#pragma warning restore CS0618
        {
            Assert.Throws<IOException>(() => fs.DeleteFile("file:stream"));
            Assert.Equal(7, handle.ReadByte());
        }

        fs.DeleteFile("file:stream");
        using var reopened = NtfsTestVolume.RemountReadOnly(image);
        Assert.Empty(reopened.GetAlternateDataStreams("file"));
    }

    [Fact]
    public void FailedHandlerCloseReleasesTheLeaseExactlyOnce()
    {
        const int tag = 0x125725;
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        fs.WriteAllBytes("file", [3]);
        fs.SetReparsePoint("file", new ReparsePoint(tag, []));
        var selected = new FailingCloseStream();
        Assert.True(NtfsFileSystem.ReparsePlugins.TryAdd(tag, (_, _, _, _, _, _) => selected));
        try
        {
            using var handle = fs.OpenFile("file", FileMode.Open, FileAccess.Read);
            Assert.Throws<IOException>(() => fs.DeleteFile("file"));
            Assert.Same(selected.Failure, Assert.Throws<IOException>(() => handle.Dispose()));
            Assert.Throws<ObjectDisposedException>(() => _ = handle.Length);
            handle.Dispose();
            Assert.Equal(1, selected.CloseCount);
            fs.DeleteFile("file");
            using var reopened = NtfsTestVolume.RemountReadOnly(image);
            Assert.False(reopened.FileExists("file"));
        }
        finally
        {
            NtfsFileSystem.ReparsePlugins.TryRemove(tag, out _);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectedBackingWriteDuringDeletionRetiresOtherHandles(bool named)
    {
        using var image = new MemoryStream();
        using (var seed = NtfsTestVolume.Format(image))
        {
            seed.WriteAllBytes("victim", [1, 2]);
            seed.WriteAllBytes("victim:stream", [3, 4]);
            seed.WriteAllBytes("neighbor", [5, 6]);
        }

        using var disk = new AllocationOwnershipTest.Device(image);
        using var fs = new NtfsFileSystem(disk);
        var state = fs.GetFile(fs.GetDirectoryEntry("neighbor")!.Value.Reference).State;
        using var other = fs.OpenFile("neighbor", FileMode.Open, FileAccess.ReadWrite);
        disk.BeforeWrite = (_, _) => throw disk.Error;
        Assert.Same(disk.Error, Assert.Throws<IOException>(() => fs.DeleteFile(named ? "victim:stream" : "victim")));
        disk.BeforeWrite = null;
        Assert.False(other.CanWrite);
        var rejected = Assert.Throws<IOException>(() => other.WriteByte(9));
        Assert.True(state.IsFaultRejection(rejected));
        var after = image.ToArray();
        other.Dispose();
        Assert.Equal(after, image.ToArray());
        using var reopened = NtfsTestVolume.RemountReadOnly(image);
        Assert.Equal([5, 6], reopened.ReadAllBytes("neighbor"));
    }

    private sealed class FailingCloseStream() : BufferStream(new SparseMemoryBuffer(1024), FileAccess.Read)
    {
        internal readonly IOException Failure = new("injected selected-stream close failure");
        internal int CloseCount;

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                CloseCount++;
                throw Failure;
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClosingMountRetiresResidentFileAndRawBuffer(bool readOnly)
    {
        using var image = new MemoryStream();
        using (var seed = NtfsTestVolume.Format(image))
        {
            seed.WriteAllBytes("file", [4, 5, 6]);
        }

        using var readOnlyView = SparseStream.ReadOnly(SparseStream.FromStream(image, Ownership.None), Ownership.Dispose);
        using var fs = new NtfsFileSystem(readOnly ? readOnlyView : image);
        var entry = fs.GetMasterFileTable()[fs.GetFileId("file") & 0x0000ffffffffffffL];
        var attr = entry.EnumerateAttributes(AttributeType.Data).Single();
        var raw = entry.GetRawBuffer(attr);
        using var handle = fs.OpenFile("file", FileMode.Open, FileAccess.Read);
        Assert.Equal(3, raw.Capacity);
        Assert.Equal(4, handle.ReadByte());
        if (readOnly)
        {
            Assert.Throws<IOException>(() => fs.DeleteFile("file"));
            Assert.True(handle.CanRead);
        }

        fs.Dispose();
        Assert.False(handle.CanRead);
        Assert.False(raw.CanRead);
        Assert.Throws<ObjectDisposedException>(() => _ = handle.Length);
        Assert.Throws<ObjectDisposedException>(() => handle.ReadByte());
        Assert.Throws<ObjectDisposedException>(() => _ = raw.Capacity);
        var before = image.ToArray();
        handle.Dispose();
        handle.Dispose();
        Assert.Equal(before, image.ToArray());
        using var reopened = NtfsTestVolume.RemountReadOnly(image);
        Assert.Equal([4, 5, 6], reopened.ReadAllBytes("file"));
    }
}
