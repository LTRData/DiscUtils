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

    [Theory]
    [InlineData("Long Parent/new")]
    [InlineData("long parent/Child/Deep/new")]
    [InlineData("alias")]
    [InlineData("linked child/deep/new")]
    public void MovingDirectoryRejectsDescendantsByIdentity(string destination)
    {
        using var image = new SparseMemoryStream();
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.NtfsOptions.ShortNameCreation = ShortFileNameOption.Enabled;
            fs.CreateDirectory("Long Parent/Child/Deep");
            fs.WriteAllBytes("Long Parent/Child/Deep/file", new byte[] { 81 });
            fs.CreateHardLink("Long Parent/Child", "linked child");
            if (destination == "alias")
                destination = fs.GetShortName("Long Parent") + "/Child/new";
            Assert.Throws<IOException>(() => fs.MoveDirectory("Long Parent", destination));
            Assert.False(fs.DirectoryExists(destination));
        }
        using (var fs = new NtfsFileSystem(image))
        {
            Assert.Equal(new byte[] { 81 }, fs.ReadAllBytes("Long Parent/Child/Deep/file"));
            fs.CreateDirectory("sibling");
            fs.MoveDirectory("Long Parent", "sibling/moved");
        }
        using var reopened = new NtfsFileSystem(image);
        Assert.False(reopened.DirectoryExists("Long Parent"));
        Assert.Equal(new byte[] { 81 }, reopened.ReadAllBytes("sibling/moved/Child/Deep/file"));
    }

    [Fact]
    public void RecursiveDeleteVisitsImmediateChildrenOnce()
    {
        using var image = new SparseMemoryStream();
        string shortName;
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.NtfsOptions.ShortNameCreation = ShortFileNameOption.Enabled;
            fs.NtfsOptions.HideDosFileNames = false;
            fs.CreateDirectory("Long Directory/First Branch/Deep/Nested");
            fs.CreateDirectory("Long Directory/Second Branch/Deep");
            foreach (string dir in new[] { "Long Directory", "Long Directory/First Branch",
                     "Long Directory/First Branch/Deep/Nested", "Long Directory/Second Branch/Deep" })
            {
                fs.WriteAllBytes(dir + "/Long file name.bin", new byte[] { 15 });
            }
            shortName = fs.GetShortName("Long Directory");
            fs.CreateHardLink("Long Directory/Long file name.bin", "keep");
            Assert.Throws<IOException>(() => fs.DeleteDirectory("Long Directory", false));
            Assert.True(fs.FileExists("Long Directory/Second Branch/Deep/Long file name.bin"));
            Assert.Throws<IOException>(() => fs.DeleteDirectory("/", true));
            fs.DeleteDirectory(shortName, true);
        }
        using var reopened = new NtfsFileSystem(image);
        Assert.False(reopened.DirectoryExists("Long Directory"));
        Assert.False(reopened.DirectoryExists(shortName));
        Assert.Equal(new byte[] { 15 }, reopened.ReadAllBytes("keep"));
    }
}
