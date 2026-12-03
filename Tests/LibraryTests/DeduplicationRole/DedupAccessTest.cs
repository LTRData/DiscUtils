using System;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.DeduplicationRole;
using DiscUtils.Ntfs;
using LibraryTests.Ntfs;

namespace LibraryTests.DeduplicationRole;

public class DedupAccessTest
{
    [Theory]
    [InlineData(0)]
    [InlineData(64)]
    public void RejectedAccessLeavesVolumeByteIdentical(int size)
    {
        const string path = "dir/file";
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        fs.CreateDirectory("dir");
        fs.WriteAllBytes("dir/ordinary", [7]);
        fs.WriteAllBytes("other", [8]);
        byte[] stub = Enumerable.Repeat((byte)0xab, size).ToArray();
        fs.WriteAllBytes(path, stub);
        fs.WriteAllBytes(path + ":info", [11]);
        // A tagged stub with deliberately unavailable metadata. Rejections must precede initialization.
        fs.SetReparsePoint(path, new ReparsePoint(unchecked((int)DedupReader.ReparseTag), [3, 1]));
        var file = fs.GetFile(fs.GetDirectoryEntry(path)!.Value.Reference);
        var entry = fs.GetMasterFileTable()[file.IndexInMft];
        var attr = entry.EnumerateAttributes(AttributeType.Data).Single(a => string.IsNullOrEmpty(a.Name));
        var before = image.ToArray();

        foreach (var name in new[] { path, path + ":", path + "::$DATA" })
        {
            foreach (var mode in new[] { FileMode.Open, FileMode.OpenOrCreate, FileMode.Create, FileMode.Truncate, FileMode.Append })
            {
                foreach (var access in new[] { FileAccess.Read, FileAccess.Write, FileAccess.ReadWrite })
                {
                    if (access == FileAccess.Read && mode is FileMode.Open or FileMode.OpenOrCreate)
                        continue;

                    Assert.Throws<NotSupportedException>(() => fs.OpenFile(name, mode, access));
                }
            }

            Assert.Throws<IOException>(() => fs.OpenFile(name, FileMode.CreateNew, FileAccess.ReadWrite));
        }

        Assert.Throws<NotSupportedException>(() => fs.OpenFile(path, FileMode.Open));
        Assert.Throws<NotSupportedException>(() => fs.GetFileInfo(path).OpenWrite());
        Assert.Throws<NotSupportedException>(() => fs.WriteAllBytes(path, [9]));
        Assert.Throws<NotSupportedException>(() => entry.Open(attr, FileAccess.ReadWrite));
        Assert.Throws<NotSupportedException>(() => fs.CopyFile("other", path, true));
        Assert.Throws<NotSupportedException>(() => fs.MoveFile("other", path, true));
        Assert.Throws<NotSupportedException>(() => fs.CopyFile(path, "other", true));
        Assert.Throws<NotSupportedException>(() => fs.DeleteFile(path));
        Assert.Throws<NotSupportedException>(() => fs.DeleteDirectory("dir", true));
        Assert.Throws<NotSupportedException>(() => fs.SetAttributes(path, fs.GetAttributes(path) | FileAttributes.Compressed));
        Assert.True(before.AsSpan().SequenceEqual(image.ToArray()));
        Assert.Equal(new byte[] { 3, 1 }, fs.GetReparsePoint(path).Content);

        Assert.Throws<DedupFormatException>(() => new DiscFileSystemDedupSource(fs).OpenFile(path));
        Assert.Throws<DedupFormatException>(() => fs.OpenFile(path, FileMode.Open, FileAccess.Read));
        fs.WriteAllBytes(path + ":info", [22, 33]);
        Assert.Equal(new byte[] { 22, 33 }, fs.ReadAllBytes(path + ":info"));
        fs.NtfsOptions.ReadDeduplicatedFiles = false;
        using var explicitReader = new DedupFileSystemReader(fs);
        Assert.False(explicitReader.IsDeduplicated(path + ":info"));
        using (var named = explicitReader.OpenRead(path + ":info"))
            Assert.Equal(22, named.ReadByte());
        Assert.Equal(stub, fs.ReadAllBytes(path));
        fs.WriteAllBytes(path, [1, 2]);
        Assert.Equal(new byte[] { 1, 2 }, fs.ReadAllBytes(path));
    }
}
