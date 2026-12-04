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
}
