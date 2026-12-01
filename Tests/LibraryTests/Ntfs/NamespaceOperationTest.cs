using System.IO;
using System.Linq;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class NamespaceOperationTest
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void FileDestinationCollisions(bool move, bool overwrite)
    {
        using var image = new SparseMemoryStream();
        void Transfer(NtfsFileSystem fs, string destination)
        {
            if (move)
                fs.MoveFile("source", destination, overwrite);
            else
                fs.CopyFile("source", destination, overwrite);
        }

        void AssertDirectoryIntact(NtfsFileSystem fs)
        {
            Assert.True(fs.DirectoryExists("folder"));
            Assert.False(fs.FileExists("folder"));
            Assert.Equal(new byte[] { 9 }, fs.ReadAllBytes("folder/child"));
            Assert.Equal(new byte[] { 3 }, fs.ReadAllBytes("source"));
        }

        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.WriteAllBytes("source", new byte[] { 3 });
            fs.CreateDirectory("folder");
            fs.WriteAllBytes("folder/child", new byte[] { 9 });
            fs.WriteAllBytes("destination", new byte[] { 8 });
            Assert.Throws<IOException>(() => Transfer(fs, "folder"));
            AssertDirectoryIntact(fs);
        }

        using (var fs = new NtfsFileSystem(image))
        {
            AssertDirectoryIntact(fs);
            if (overwrite)
                Transfer(fs, "destination");
            else
                Assert.Throws<IOException>(() => Transfer(fs, "destination"));
        }
        using var reopened = new NtfsFileSystem(image);
        Assert.Equal(!move || !overwrite, reopened.FileExists("source"));
        Assert.Equal(new byte[] { overwrite ? (byte)3 : (byte)8 }, reopened.ReadAllBytes("destination"));
    }
}
