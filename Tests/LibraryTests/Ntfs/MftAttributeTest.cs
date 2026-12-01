using System;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class MftAttributeTest
{
    [Fact]
    public void SplitExtentHasOneOwnerAndOneListEntry()
    {
        using var image = new SparseMemoryStream();
        byte[] expected;
        Range<long, long>[] mappings;
        using (var fs = NtfsTestVolume.Format(image))
        {
            int cluster = (int)fs.ClusterSize;
            expected = new byte[1600 * cluster];
            using (var stream = fs.OpenFile("file", FileMode.Create))
            {
                fs.SetAttributes("file", fs.GetAttributes("file") | FileAttributes.SparseFile);
                void Fragment(int start, int end)
                {
                    for (int i = start; i < end; i += 2)
                    {
                        expected[i * cluster] = (byte)(1 + i % 251);
                        stream.Position = i * cluster;
                        stream.Write(expected, i * cluster, cluster);
                    }
                    stream.Flush();
                }
                Fragment(0, 1000);

                // Leave room in two existing extent records, then grow the last extent.
                var file = fs.GetFile(fs.GetDirectoryEntry("file")!.Value.Reference);
                var extents = file.GetAttribute(AttributeType.Data, null).Records;
                Assert.True(extents.Count >= 3);
                foreach (var extent in extents.Take(2))
                {
                    int pos = (int)extent.StartVcn * cluster;
                    stream.Position = pos;
                    stream.Clear(120 * cluster);
                    Array.Clear(expected, pos, 120 * cluster);
                }
                stream.Flush();
                // Flush in small batches to split off a tail that fits either record.
                for (int i = 1000; i < 1600; i += 20)
                    Fragment(i, i + 20);
                stream.SetLength(expected.Length);
            }
            mappings = fs.PathToClusters("file").ToArray();
        }
        using var cold = new NtfsFileSystem(image);
        var owner = cold.GetFile(cold.GetDirectoryEntry("file")!.Value.Reference);
        var list = owner.GetStream(AttributeType.AttributeList, null)!.Value.GetContent<AttributeList>();
        var records = owner.Context.Mft.Records.Where(r => r.Reference == owner.MftReference || r.BaseFile == owner.MftReference);
        var physical = records.SelectMany(r => r.Attributes.Where(a => a.AttributeType == AttributeType.Data)
            .Select(a => (a.StartVcn, r.Reference, a.AttributeId))).OrderBy(a => a.StartVcn).ToArray();
        Assert.Equal(list.Where(a => a.Type == AttributeType.Data)
            .Select(a => ((long)a.StartVcn, a.BaseFileReference, a.AttributeId)), physical);
        Assert.Equal(physical.Length, physical.Select(a => a.StartVcn).Distinct().Count());
        Assert.Equal(mappings, cold.PathToClusters("file"));
        Assert.Equal(expected, cold.ReadAllBytes("file"));
        using var report = new StringWriter();
        Assert.True(new NtfsFileSystemChecker(image).Check(report, ReportLevels.Errors), report.ToString());
        cold.DeleteFile("file");
        Assert.All(mappings, r => Assert.False(cold.IsClusterInUse(r.Offset)));
    }
}
