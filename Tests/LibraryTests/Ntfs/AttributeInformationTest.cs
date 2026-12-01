using System;
using System.IO;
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
}
