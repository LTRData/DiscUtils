// This is ExFat, an exFAT accessor written in pure C#
// Released under MIT license
// https://github.com/picrap/ExFat

using DiscUtils.ExFat.Internal.IO;
using DiscUtils.ExFat.Internal.Partition;
using LibraryTests.ExFat.Environment;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace LibraryTests.ExFat.Tests;

[Trait("Category", "Structure")]
public class PartitionClustersTests
{
    [Fact]
    public async Task ClusterRangesAreCheckedBeforeSeekingOnAllFourPaths()
    {
        using var environment = StreamTestEnvironment.FromExistingVhdx();
        var stream = environment.PartitionStream;
        Assert.NotNull(stream);
        using var partition = new ExFatPartition(stream);
        var cluster = partition.RootDirectoryDataDescriptor.FirstCluster;
        var buffer = new byte[partition.BytesPerCluster];
        stream.Position = 0;

        foreach (var (offset, length, parameter) in new[]
        {
            (-1, 1, "offset"),
            (0, -1, "length"),
            (1, buffer.Length, "length"),
            (1, int.MaxValue, "length"),
            (int.MaxValue, 1, "offset")
        })
        {
            Assert.Throws<ArgumentOutOfRangeException>(parameter, () => partition.ReadCluster(cluster, buffer, offset, length));
            Assert.Throws<ArgumentOutOfRangeException>(parameter, () => partition.WriteCluster(cluster, buffer, offset, length));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(parameter, () => partition.ReadClusterAsync(cluster, buffer, offset, length, default).AsTask());
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(parameter, () => partition.WriteClusterAsync(cluster, buffer, offset, length, default).AsTask());
            Assert.Equal(0, stream.Position);
        }

        var shortBuffer = new byte[1];
        Assert.Throws<ArgumentException>("clusterBuffer", () => partition.ReadCluster(cluster, shortBuffer, 0, 2));
        await Assert.ThrowsAsync<ArgumentException>("clusterBuffer", () => partition.WriteClusterAsync(cluster, shortBuffer, 0, 2, default).AsTask());
        Assert.Equal(0, stream.Position);

        // A rejected range must leave the partition usable at the exact end of the buffer.
        partition.ReadCluster(cluster, buffer, 0, buffer.Length);
        var copy = new byte[buffer.Length];
        await partition.ReadClusterAsync(cluster, copy, 0, copy.Length, default);
        Assert.Equal(buffer, copy);
    }

    [Fact]
    [Trait("Category", "Structure")]
    public void ReadLongFileClusters()
    {
        using var testEnvironment = StreamTestEnvironment.FromExistingVhdx();
        using var partition = new ExFatPartition(testEnvironment.PartitionStream);
        var oneM = partition.GetMetaEntries(partition.RootDirectoryDataDescriptor)
            .Single(e => e.ExtensionsFileName == DiskContent.LongSparseFile1Name);
        var clusters = new List<Cluster>();
        for (Cluster c = oneM.SecondaryStreamExtension.FirstCluster.Value; ; c = partition.GetNextCluster(c))
        {
            if (c.IsLast)
            {
                break;
            }

            if (!c.IsData)
            {
                throw new Exception("Found invalid cluster (o'brother, where art thou?)");
            }

            clusters.Add(c);
        }
    }
}