using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class SparseAllocationTest
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ReleaseFromInsideHole(bool asyncIo, bool truncate)
    {
        using var image = new SparseMemoryStream();
        byte[] expected;
        long[] released;
        using (var fs = NtfsTestVolume.Format(image))
        {
            int cluster = (int)fs.ClusterSize;
            expected = new byte[32 * cluster];
            using (var stream = fs.OpenFile("file", FileMode.Create))
            {
                fs.SetAttributes("file", fs.GetAttributes("file") | FileAttributes.SparseFile);
                var block = Enumerable.Repeat((byte)73, cluster).ToArray();
                foreach (int i in new[] { 0, 20, 23, 31 })
                {
                    block.CopyTo(expected, i * cluster);
                    stream.Position = i * cluster;
                    stream.Write(block, 0, block.Length);
                }
            }

            var allocated = fs.PathToClusters("file").SelectMany(run =>
                Enumerable.Range(0, (int)run.Count).Select(i => run.Offset + i)).ToArray();
            Assert.Equal(4, allocated.Length);
            released = allocated.Skip(1).Take(truncate ? 3 : 2).ToArray();

            using var handle = NtfsTestVolume.OpenData(fs, "file", out var buffer);
            if (truncate)
            {
                buffer.SetCapacity(16 * cluster);
                Array.Resize(ref expected, 16 * cluster);
            }
            else
            {
                Array.Clear(expected, 16 * cluster, 12 * cluster);
                if (asyncIo)
                    await buffer.ClearAsync(16 * cluster, 12 * cluster, default);
                else
                    buffer.Clear(16 * cluster, 12 * cluster);
            }
        }

        using var reopened = new NtfsFileSystem(image);
        Assert.Equal(expected, reopened.ReadAllBytes("file"));
        Assert.Equal(truncate ? 1 : 2, reopened.GetAllocatedClustersCount("file"));
        Assert.All(released, cluster => Assert.False(reopened.IsClusterInUse(cluster)));
    }
}
