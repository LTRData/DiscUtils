using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

/// <summary>
/// States that Windows reports as corruption, or that lose a name, and the operations that used to produce them.
/// </summary>
public class OnDiskInvariantTest
{
    private static byte[] Pattern(int length)
    {
        var data = new byte[length];
        new Random(20261204).NextBytes(data);
        return data;
    }

    private static NonResidentAttributeRecord DataRecord(NtfsFileSystem fs, string path)
    {
        var file = fs.GetFile(fs.GetDirectoryEntry(path)!.Value.Reference);
        return (NonResidentAttributeRecord)file.GetAttribute(AttributeType.Data, null).PrimaryRecord;
    }

    private static NtfsFileAttributes StoredAttributes(NtfsFileSystem fs, string path)
        => fs.GetFile(fs.GetDirectoryEntry(path)!.Value.Reference).StandardInformation.FileAttributes;

    [Theory]
    [InlineData(FileAttributes.SparseFile)]
    [InlineData(FileAttributes.Compressed)]
    public void MarkingExistingDataSparseOrCompressedKeepsSizesAndContent(FileAttributes flag)
    {
        using var image = new SparseMemoryStream();
        byte[] content;
        long cluster;
        using (var fs = NtfsTestVolume.Format(image))
        {
            cluster = fs.ClusterSize;

            // Twenty clusters and a few bytes: the last compression unit holds five stored clusters.
            content = Pattern(checked((int)(20 * cluster + 100)));
            fs.WriteAllBytes("data", content);
            Assert.Equal(21 * cluster, DataRecord(fs, "data").AllocatedLength);

            fs.SetAttributes("data", fs.GetAttributes("data") | flag);
            Verify(fs);
        }

        using (var reopened = new NtfsFileSystem(image))
        {
            Verify(reopened);
        }

        void Verify(NtfsFileSystem fs)
        {
            var record = DataRecord(fs, "data");

            // The mapping covers whole compression units, and the allocated length is the mapped size.
            Assert.Equal(32, record.LastVcn + 1);
            Assert.Equal(32 * cluster, record.AllocatedLength);
            Assert.Equal(content.Length, record.DataLength);
            Assert.True(fs.GetAttributes("data").HasFlag(flag));
            Assert.Equal(content, fs.ReadAllBytes("data"));

            // Sparse: the eleven added clusters are a hole. Compressed: the final unit is stored in full,
            // because a partly stored unit denotes compressed data.
            Assert.Equal((flag == FileAttributes.SparseFile ? 21 : 32) * cluster, record.CompressedDataSize);
        }
    }

    [Fact]
    public void CopyOfReparsePointDoesNotClaimAReparseAttribute()
    {
        using var image = new SparseMemoryStream();
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.WriteAllBytes("source", [1, 2, 3]);
            fs.SetReparsePoint("source", new ReparsePoint(1234, [7, 9]));
            fs.SetAttributes("source", fs.GetAttributes("source") | FileAttributes.Hidden);
            fs.CopyFile("source", "copy");
        }

        using var reopened = new NtfsFileSystem(image);
        var copy = reopened.GetFile(reopened.GetDirectoryEntry("copy")!.Value.Reference);
        Assert.Null(copy.GetStream(AttributeType.ReparsePoint, null));
        Assert.False(StoredAttributes(reopened, "copy").HasFlag(NtfsFileAttributes.ReparsePoint));
        Assert.False(reopened.GetAttributes("copy").HasFlag(FileAttributes.ReparsePoint));
        Assert.True(reopened.GetAttributes("copy").HasFlag(FileAttributes.Hidden));
        Assert.Equal(new byte[] { 1, 2, 3 }, reopened.ReadAllBytes("copy"));
        Assert.True(StoredAttributes(reopened, "source").HasFlag(NtfsFileAttributes.ReparsePoint));
    }

    [Fact]
    public void StandardInformationCannotSetOrClearStructuralAttributes()
    {
        using var image = new SparseMemoryStream();
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.WriteAllBytes("link", [1]);
            fs.WriteAllBytes("plain", [2]);
            fs.SetReparsePoint("link", new ReparsePoint(1234, [7, 9]));

            var info = fs.GetFileStandardInformation("link");
            info.FileAttributes = FileAttributes.ReadOnly;
            fs.SetFileStandardInformation("link", info);

            info = fs.GetFileStandardInformation("plain");
            info.FileAttributes = FileAttributes.Hidden | FileAttributes.ReparsePoint | FileAttributes.SparseFile |
                FileAttributes.Compressed | FileAttributes.Encrypted;
            fs.SetFileStandardInformation("plain", info);
        }

        using var reopened = new NtfsFileSystem(image);
        Assert.Equal(NtfsFileAttributes.ReadOnly | NtfsFileAttributes.ReparsePoint, StoredAttributes(reopened, "link"));
        Assert.NotNull(reopened.GetReparsePoint("link"));
        Assert.Equal(NtfsFileAttributes.Hidden, StoredAttributes(reopened, "plain"));
    }

    [Fact]
    public void AttributesSetThroughAStaleHardLinkKeepTheReparseBit()
    {
        using var image = new SparseMemoryStream();
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.WriteAllBytes("first", [1]);
            fs.CreateHardLink("first", "second");
            fs.SetReparsePoint("first", new ReparsePoint(1234, [7, 9]));

            // Only the name used to set the reparse point has current duplicated information.
            var stale = fs.GetDirectoryEntry("second")!.Value.Details.FileAttributes;
            Assert.False(stale.HasFlag(FileAttributes.ReparsePoint));
            fs.SetAttributes("second", stale | FileAttributes.Hidden);
        }

        using var reopened = new NtfsFileSystem(image);
        var stored = StoredAttributes(reopened, "first");
        Assert.True(stored.HasFlag(NtfsFileAttributes.ReparsePoint));
        Assert.True(stored.HasFlag(NtfsFileAttributes.Hidden));
        Assert.NotNull(reopened.GetReparsePoint("first"));
    }
}
