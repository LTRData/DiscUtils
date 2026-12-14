using DiscUtils.VirtualFileSystem;
using System;

namespace LibraryTests;

public class VirtualFileSystemValidationTest
{
    [Fact]
    public void RejectsWhitespaceBeforeAddingAnEntry()
    {
        using var fs = new VirtualFileSystem(new VirtualFileSystemOptions());
        var parent = fs.AddDirectory("parent");
        Assert.Throws<ArgumentException>("name", () => parent.CreateSubDirectoryTree(" "));
        Assert.Null(parent.GetEntry(" "));
        var child = parent.CreateSubDirectoryTree("valid name");
        Assert.Same(parent, child.Parent);
        Assert.Same(fs, child.FileSystem);
    }
}
