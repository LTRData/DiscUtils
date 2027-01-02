using System;
using System.Collections.Generic;
using System.Linq;
using DiscUtils;
using DiscUtils.Fat;
using DiscUtils.Streams;

namespace LibraryTests.Fat;

public sealed class FatFreeExtentsTest
{
    /// <summary>
    ///     Checks that the free ranges are ordered, joined and made of whole clusters, and that they are exactly the clusters
    ///     of the data region whose FAT entry is zero.
    /// </summary>
    private static List<StreamExtent> CheckAgainstFat(FatTestImage image, FatFileSystem fs)
    {
        var free = fs.GetFreeExtents().ToList();
        var listed = new bool[image.EndCluster];
        var end = 0L;

        foreach (var extent in free)
        {
            Assert.True(extent.Start > end, "Ranges must be in order and neighbours joined");
            Assert.Equal(0, (extent.Start - image.ClusterOffset(2)) % image.ClusterSize);
            Assert.Equal(0, extent.Length % image.ClusterSize);
            Assert.True(extent.Length > 0);
            end = extent.Start + extent.Length;
            Assert.True(end <= image.ClusterOffset(image.EndCluster), "Range beyond the data region");

            var first = 2 + ((extent.Start - image.ClusterOffset(2)) / image.ClusterSize);

            for (var i = 0; i < extent.Length / image.ClusterSize; i++)
            {
                listed[first + i] = true;
            }
        }

        var fat = image.ReadFat();

        for (var cluster = 2; cluster < fat.Length; cluster++)
        {
            Assert.True(listed[cluster] == (fat[cluster] == 0), $"Cluster {cluster} has FAT entry 0x{fat[cluster]:X}");
        }

        var used = fat.Skip(2).LongCount(entry => entry != 0);
        Assert.Equal(image.ClusterCount * image.ClusterSize,
            free.Sum(extent => extent.Length) + (used * image.ClusterSize));

        return free;
    }

    [Theory]
    [InlineData(FatType.Fat12)]
    [InlineData(FatType.Fat16)]
    [InlineData(FatType.Fat32)]
    public void NewVolumeIsFreeExceptForTheRootDirectoryCluster(FatType variant)
    {
        var image = FatTestImage.Format(variant);
        using var fs = image.Open();

        // The entries behind the last cluster are zero too and must not be listed.
        Assert.True(image.FatEntries > image.EndCluster);
        var free = CheckAgainstFat(image, fs);

        var first = variant == FatType.Fat32 ? 3u : 2u;
        var expected = new StreamExtent(image.ClusterOffset(first),
            (image.EndCluster - first) * image.ClusterSize);

        Assert.Equal(expected, Assert.Single(free));
    }

    [Theory]
    [InlineData(FatType.Fat12)]
    [InlineData(FatType.Fat16)]
    [InlineData(FatType.Fat32)]
    public void FullVolumeHasNoFreeRanges(FatType variant)
    {
        var image = FatTestImage.Format(variant);
        var fat = image.ReadFat();
        image.SetEntries(Enumerable.Range(2, (int)image.ClusterCount)
                                   .Where(cluster => fat[cluster] == 0)
                                   .Select(cluster => ((uint)cluster, image.EndOfChain)));

        using var fs = image.Open();

        Assert.Empty(fs.GetFreeExtents());
        CheckAgainstFat(image, fs);
    }

    [Theory]
    [InlineData(FatType.Fat12)]
    [InlineData(FatType.Fat16)]
    [InlineData(FatType.Fat32)]
    public void BadAndReservedClustersAreNotFree(FatType variant)
    {
        var image = FatTestImage.Format(variant);
        image.SetEntries(
        [
            (10, image.BadCluster), (11, image.BadCluster), (20, image.ReservedValue),
            (image.EndCluster - 1, image.BadCluster)
        ]);

        using var fs = image.Open();
        var free = CheckAgainstFat(image, fs);

        Assert.Equal(3, free.Count);
        Assert.Equal(image.ClusterOffset(12), free[1].Start);
        Assert.Equal(image.ClusterOffset(image.EndCluster - 1), free[2].Start + free[2].Length);
    }

    [Theory]
    [InlineData(FatType.Fat12)]
    [InlineData(FatType.Fat16)]
    [InlineData(FatType.Fat32)]
    public void DeletedFilesBecomeFree(FatType variant)
    {
        var image = FatTestImage.Format(variant);
        using var fs = image.Open();
        var cs = image.ClusterSize;
        fs.CreateDirectory("DIR");
        fs.WriteAllBytes("A.BIN", FatTestImage.Pattern(3 * cs));
        fs.WriteAllBytes("B.BIN", FatTestImage.Pattern((2 * cs) + 1));
        fs.WriteAllBytes(@"DIR\C.BIN", FatTestImage.Pattern(cs));
        var before = CheckAgainstFat(image, fs);
        var deleted = fs.GetFileExtents("B.BIN").Single();

        fs.DeleteFile("B.BIN");
        var after = CheckAgainstFat(image, fs);

        Assert.DoesNotContain(before, extent => Contains(extent, deleted.VolumeOffset));
        Assert.Contains(after, extent => Contains(extent, deleted.VolumeOffset));
        Assert.Equal(before.Sum(extent => extent.Length) + (3 * cs), after.Sum(extent => extent.Length));

        static bool Contains(StreamExtent extent, long position)
            => position >= extent.Start && position < extent.Start + extent.Length;
    }

    [Theory]
    [InlineData(FatType.Fat12)]
    [InlineData(FatType.Fat16)]
    [InlineData(FatType.Fat32)]
    public void EnumerationStopsAfterTheFatChangesAndCanBeStartedAgain(FatType variant)
    {
        var image = FatTestImage.Format(variant);
        image.SetEntry(10, image.BadCluster);
        var fs = image.Open();
        var free = fs.GetFreeExtents();

        using (var enumerator = free.GetEnumerator())
        {
            Assert.True(enumerator.MoveNext());
            fs.WriteAllBytes("NEW.BIN", [1]);
            Assert.Throws<InvalidOperationException>(() => enumerator.MoveNext());
        }

        CheckAgainstFat(image, fs);
        Assert.NotEmpty(free);

        using (var enumerator = free.GetEnumerator())
        {
            Assert.True(enumerator.MoveNext());
            fs.Dispose();
            Assert.Throws<ObjectDisposedException>(() => enumerator.MoveNext());
        }

        Assert.Throws<ObjectDisposedException>(() => { fs.GetFreeExtents(); });
    }

    [Fact]
    public void InterfacesAreDiscoverableFromTheFileSystem()
    {
        var image = FatTestImage.Format(FatType.Fat12);
        using DiscFileSystem fs = image.Open();

        Assert.IsAssignableFrom<IFileExtentFileSystem>(fs);
        Assert.IsAssignableFrom<IFreeSpaceFileSystem>(fs);
    }
}