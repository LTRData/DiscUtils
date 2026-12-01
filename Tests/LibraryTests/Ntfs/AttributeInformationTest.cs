using System;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class AttributeInformationTest
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InfoObjectsReportDistinctFileAndDirectoryTimes(bool fromDirectory)
    {
        using var image = new SparseMemoryStream();
        var creation = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        var access = creation.AddDays(11);
        var write = creation.AddDays(23);

        void Verify(NtfsFileSystem fs)
        {
            fs.NtfsOptions.FileLengthFromDirectoryEntries = fromDirectory;
            DiscFileSystemInfo[] info = { fs.GetFileInfo("file"), fs.GetFileSystemInfo("file"),
                fs.GetFileInfo("file:alt"), fs.GetFileSystemInfo("file:alt:$DATA"),
                fs.GetDirectoryInfo("dir"), fs.GetFileSystemInfo("dir") };
            foreach (var item in info)
            {
                Assert.Equal(creation, item.CreationTimeUtc);
                Assert.Equal(access, item.LastAccessTimeUtc);
                Assert.Equal(write, item.LastWriteTimeUtc);
            }
        }

        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.CreateDirectory("dir");
            fs.WriteAllBytes("file", new byte[] { 1 });
            fs.WriteAllBytes("file:alt", new byte[] { 2, 3 });
            foreach (string path in new[] { "dir", "file" })
            {
                var info = fs.GetFileStandardInformation(path);
                info.CreationTime = creation;
                info.LastAccessTime = access;
                info.LastWriteTime = write;
                fs.SetFileStandardInformation(path, info);
            }
            Verify(fs);
        }
        using var cold = new NtfsFileSystem(image);
        Verify(cold);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TypedAllocationPathsSelectTheRequestedAttribute(bool namedResident)
    {
        using var image = new MemoryStream();
        byte[] unnamed = new byte[namedResident ? 8192 : 32];
        byte[] named = new byte[namedResident ? 32 : 8192];
        new Random(23).NextBytes(unnamed);
        new Random(37).NextBytes(named);
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.WriteAllBytes("file", unnamed);
            fs.WriteAllBytes("file:alt", named);
        }

        using var cold = new NtfsFileSystem(image);
        byte[] disk = image.ToArray();
        void Check(string path, byte[] contents, bool resident)
        {
            // Locate a known payload on disk independently of all mapping APIs.
            int offset = disk.AsSpan().IndexOf(contents.AsSpan(0, 12));
            Assert.True(offset >= 0);
            using var stream = cold.OpenFile(path, FileMode.Open, FileAccess.Read);
            Assert.Equal((long?)offset, stream.GetPositionInBaseStream(image, 0));
            Assert.Equal(new[] { new StreamExtent(0, contents.Length) }, stream.Extents);
            Assert.Equal(new[] { new StreamExtent(offset, contents.Length) }, cold.PathToExtents(path));
            long count = resident ? 0 : contents.Length / cold.ClusterSize;
            Assert.Equal(count, cold.GetAllocatedClustersCount(path));
            if (resident)
                Assert.Empty(cold.PathToClusters(path));
            else
                Assert.Equal(new Range<long, long>(offset / cold.ClusterSize, count), Assert.Single(cold.PathToClusters(path)));
        }
        Check("file", unnamed, !namedResident);
        Check("file::$DATA", unnamed, !namedResident);
        Check("file:alt", named, namedResident);
        Check("file:alt:$DATA", named, namedResident);

        const string metadata = "file::$STANDARD_INFORMATION";
        var times = cold.GetFileStandardInformation("file");
        var extent = Assert.Single(cold.PathToExtents(metadata));
        Assert.Equal(times.CreationTime.ToFileTimeUtc(), EndianUtilities.ToInt64LittleEndian(disk, (int)extent.Start));
        Assert.Equal(cold.GetFileLength(metadata), extent.Length);
        Assert.Empty(cold.PathToClusters(metadata));
        Assert.Equal(0, cold.GetAllocatedClustersCount(metadata));
        foreach (var missing in new[] { "file:missing:$DATA", "file:alt:$EA", "file:alt:$UNKNOWN" })
        {
            Assert.Throws<FileNotFoundException>(() => cold.PathToClusters(missing).ToArray());
            Assert.Throws<FileNotFoundException>(() => cold.PathToExtents(missing).ToArray());
            Assert.Throws<FileNotFoundException>(() => cold.GetAllocatedClustersCount(missing));
        }
    }
}
