#if NET48 || NET10_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.ReFs;
using DiscUtils.Streams;
using DiscUtilsCli;
using LibraryTests.Dataset;
using LibraryTests.ReFs;
using static LibraryTests.ReFs.ReFsFixtureTest;

namespace LibraryTests.Cli;

public class OpenedImageTest
{
    [FixtureFact("w2025-dedup")]
    public void VolumeHandleClosesOnceOnSuccessAndConstructionFailure()
    {
        DiscUtils.ReFs.Formats.Register();
        using var disk = DatasetImage.Open(ReFsDataset.ReFs.Image("w2025-dedup")!);
        using var backing = disk.OpenVolume("ReFS");
        var detected = FileSystemManager.DetectFileSystems(backing).First(f => f.Name == "ReFS");
        using var set = DiskSet.Open([]);
        var volume = new BorrowedVolume(backing);
        using var opened = OpenedImage.OpenVolume(set, false, volume, detected, new ImageOptions(), 0);
        Assert.Equal(0, volume.Handle.Closes);
        opened.Dispose();
        opened.Dispose();
        Assert.Equal(1, volume.Handle.Closes);
        Assert.True(backing.CanRead);
        using var invalid = SparseStream.FromStream(new MemoryStream(new byte[4096]), Ownership.Dispose);
        var broken = new BorrowedVolume(invalid);
        Assert.ThrowsAny<IOException>(() => OpenedImage.OpenVolume(set, false, broken, detected, new ImageOptions(), 0));
        Assert.Equal(1, broken.Handle.Closes);
        Assert.True(invalid.CanRead);
    }

    private sealed class CountedHandle(SparseStream backing) : WrappingStream(backing, Ownership.None)
    {
        public int Closes;
        protected override void Dispose(bool disposing)
        {
            if (disposing) Closes++;
            base.Dispose(disposing);
        }
    }

    private sealed class BorrowedVolume(SparseStream backing) : VolumeInfo
    {
        internal readonly CountedHandle Handle = new(backing);
        public override SparseStream Open() => Handle;
        public override long Length => Handle.Length;
        public override long PhysicalStartSector => 0;
        public override string Identity => "test volume";
        public override byte BiosType => 0;
        public override Geometry? PhysicalGeometry => null;
        public override Geometry? BiosGeometry => null;
    }
}
#endif
