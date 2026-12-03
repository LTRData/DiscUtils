using System;
using System.IO;
using System.Reflection;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class ResourceReleaseTest
{
    [Fact]
    public void FaultedCloseFinishesAfterMetadataReleaseFailure()
    {
        using var image = new MemoryStream();
        using var disk = new FaultedStorageTest.RecordingStorage(image);
        using var fs = NtfsTestVolume.Format(disk);
        var context = fs.GetFile(0).Context;
        var field = typeof(MasterFileTable).GetField("_recordStream", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var error = new IOException("injected MFT resource release failure");
        var failing = new FailingRelease((SparseStream)field.GetValue(context.Mft)!, error);
        field.SetValue(context.Mft, failing);
        var calls = disk.Calls;
        var raw = fs.RawStream;
        context.State.SetFault("test activation", new IOException());
        Assert.Same(error, Assert.Throws<IOException>(fs.Dispose));
        Assert.Null(context.ClusterBitmap.Bitmap);
        Assert.Null(context.Mft);
        Assert.Throws<ObjectDisposedException>(() => raw.ReadByte());
        fs.Dispose();
        Assert.Equal(1, failing.Closes);
        Assert.Equal(calls, disk.Calls);
        Assert.True(disk.CanRead);
    }

    private sealed class FailingRelease(SparseStream wrapped, IOException error)
        : WrappingMappedStream<SparseStream>(wrapped, Ownership.Dispose, null)
    {
        internal int Closes;
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && ++Closes == 1) throw error;
        }
    }
}
