using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.Fat;

namespace LibraryTests.Fat;

public sealed class FatFileExtentsTest
{
    public static TheoryData<FatType, string> DamageCases
    {
        get
        {
            var cases = new TheoryData<FatType, string>();

            foreach (var variant in new[] { FatType.Fat12, FatType.Fat16, FatType.Fat32 })
            {
                foreach (var damage in new[]
                         {
                             "ends early", "no first cluster", "first cluster 1", "first cluster past data", "link past data",
                             "link into unused FAT entries", "link to free cluster", "link to bad cluster", "bad mark as link",
                             "reserved value as link", "link 1", "last cluster free", "last cluster bad", "loop to itself", "loop to start"
                         })
                {
                    cases.Add(variant, damage);
                }
            }

            return cases;
        }
    }

    [Theory]
    [InlineData(FatType.Fat12)]
    [InlineData(FatType.Fat16)]
    [InlineData(FatType.Fat32)]
    public void NewFilesAroundClusterBoundaries(FatType variant)
    {
        var image = FatTestImage.Format(variant);
        var cs = image.ClusterSize;

        foreach (var (length, index) in new[] { 1, cs - 1, cs, cs + 1, 3 * cs, (3 * cs) + 7 }.Select((l, i) => (l, i)))
        {
            var name = $"F{index}.BIN";
            var content = FatTestImage.Pattern(length, index);

            using (var fs = image.Open())
            {
                fs.WriteAllBytes(name, content);
            }

            using var reopened = image.Open();
            var extent = Assert.Single(reopened.GetFileExtents(name));
            var position = image.ClusterOffset(image.FirstCluster(name));
            Assert.Equal(new FileExtent(0, length, position, length, 0, FileExtentFlags.None), extent);
            Assert.Equal(content, image.ReadRanges([extent]));
            Assert.Equal(reopened.ReadAllBytes(name), image.ReadRanges([extent]));
        }
    }

    [Theory]
    [InlineData(FatType.Fat12)]
    [InlineData(FatType.Fat16)]
    [InlineData(FatType.Fat32)]
    public void HandPlacedFragmentsAreInFileOrder(FatType variant)
    {
        var image = FatTestImage.Format(variant);
        uint[] clusters = [100, 101, 50, 300, 301, 302, image.EndCluster - 1, 40];
        var length = (7 * image.ClusterSize) + 5;
        var content = image.PlaceFile("FRAG.BIN", length, clusters);

        using var fs = image.Open();
        var extents = fs.GetFileExtents("FRAG.BIN").ToList();

        Assert.Equal(image.Expected(length, clusters), extents);
        Assert.Equal(5, extents.Count);
        Assert.Equal(content, image.ReadRanges(extents));
        Assert.Equal(content, fs.ReadAllBytes("FRAG.BIN"));
    }

    [Theory]
    [InlineData(FatType.Fat12)]
    [InlineData(FatType.Fat16)]
    [InlineData(FatType.Fat32)]
    public void FilesFragmentedByTheFileSystemReadTheSame(FatType variant)
    {
        var image = FatTestImage.Format(variant);
        using var fs = image.Open();
        var cs = image.ClusterSize;

        for (var i = 0; i < 6; i++)
        {
            fs.WriteAllBytes($"S{i}.BIN", FatTestImage.Pattern(2 * cs, i));
        }

        fs.DeleteFile("S1.BIN");
        fs.DeleteFile("S3.BIN");
        fs.CreateDirectory("DIR");
        var content = FatTestImage.Pattern((9 * cs) - 3, 42);
        fs.WriteAllBytes(@"DIR\BIG.BIN", content);

        var extents = fs.GetFileExtents(@"DIR\BIG.BIN").ToList();

        Assert.True(extents.Count > 1);
        Assert.Equal(content, image.ReadRanges(extents));
        long offset = 0;

        foreach (var extent in extents)
        {
            Assert.Equal(offset, extent.FileOffset);
            offset += extent.Length;
        }

        Assert.Equal(content.Length, offset);
    }

    [Theory]
    [InlineData(FatType.Fat12)]
    [InlineData(FatType.Fat16)]
    [InlineData(FatType.Fat32)]
    public void EmptyFileGivesNoRangesWhateverItsFirstCluster(FatType variant)
    {
        var image = FatTestImage.Format(variant);
        image.PlaceFile("EMPTY.BIN", 0);
        image.PlaceFile("ODD.BIN", 0, 100);
        image.PlaceFile("WILD.BIN", 0);
        image.SetDirectoryEntry("WILD.BIN", image.EndCluster + 5, 0);

        using var fs = image.Open();

        Assert.Empty(fs.GetFileExtents("EMPTY.BIN"));
        Assert.Empty(fs.GetFileExtents("ODD.BIN"));
        Assert.Empty(fs.GetFileExtents("WILD.BIN"));
    }

    [Theory]
    [InlineData(FatType.Fat12)]
    [InlineData(FatType.Fat16)]
    [InlineData(FatType.Fat32)]
    public void ClustersBehindTheEndOfTheFileAreNotListed(FatType variant)
    {
        var image = FatTestImage.Format(variant);
        image.PlaceFile("LONG.BIN", 4 * image.ClusterSize, 60, 61, 90, 91);
        image.SetDirectoryEntry("LONG.BIN", 60, (uint)image.ClusterSize + 1);

        using var fs = image.Open();

        Assert.Equal(image.Expected(image.ClusterSize + 1, 60, 61), fs.GetFileExtents("LONG.BIN"));
    }

    [Theory]
    [MemberData(nameof(DamageCases))]
    public void DamagedChainThrowsWhenTheEnumerationReachesIt(FatType variant, string damage)
    {
        var image = FatTestImage.Format(variant);
        var cs = image.ClusterSize;
        // Two ranges come before the damage, so that the first can be taken before it is reached.
        var length = 5 * cs;
        image.PlaceFile("BAD.BIN", length, 20, 30, 31, 32, 33);
        Assert.True(image.FatEntries > image.EndCluster);

        switch (damage)
        {
            case "ends early":
                image.SetEntry(31, image.EndOfChain);
                break;
            case "no first cluster":
                image.SetDirectoryEntry("BAD.BIN", 0, (uint)length);
                break;
            case "first cluster 1":
                image.SetDirectoryEntry("BAD.BIN", 1, (uint)length);
                break;
            case "first cluster past data":
                image.SetDirectoryEntry("BAD.BIN", image.EndCluster, (uint)length);
                break;
            case "link past data":
                image.SetEntry(31, image.EndCluster);
                break;
            case "link into unused FAT entries":
                image.SetEntries([(31, image.EndCluster), (image.EndCluster, image.EndOfChain)]);
                break;
            case "link to free cluster":
                image.SetEntry(31, 500);
                break;
            case "link to bad cluster":
                image.SetEntries([(31, 500), (500, image.BadCluster)]);
                break;
            case "bad mark as link":
                image.SetEntry(31, image.BadCluster);
                break;
            case "reserved value as link":
                image.SetEntry(31, image.ReservedValue);
                break;
            case "link 1":
                image.SetEntry(31, 1);
                break;
            case "last cluster free":
                image.SetEntry(33, 0);
                break;
            case "last cluster bad":
                image.SetEntry(33, image.BadCluster);
                break;
            case "loop to itself":
                image.SetEntry(31, 31);
                break;
            case "loop to start":
                image.SetEntry(31, 20);
                break;
        }

        using var fs = image.Open();
        var extents = fs.GetFileExtents("BAD.BIN");

        if (damage is not ("no first cluster" or "first cluster 1" or "first cluster past data"))
        {
            Assert.Equal(image.Expected(cs, 20), extents.Take(1));
        }

        var returned = new List<FileExtent>();
        Assert.Throws<IOException>(() =>
        {
            foreach (var extent in extents)
            {
                returned.Add(extent);
            }
        });

        // Nothing that was returned before the error is made up: it is a prefix of the placed clusters.
        Assert.All(returned, extent => Assert.Equal(image.Expected(cs, 20)[0], extent));
    }

    [Theory]
    [InlineData(FatType.Fat12)]
    [InlineData(FatType.Fat16)]
    [InlineData(FatType.Fat32)]
    public void ChainThatEndsEarlyFailsBothReadingAndListingWithAnIOException(FatType variant)
    {
        var image = FatTestImage.Format(variant);
        image.PlaceFile("SHORT.BIN", 3 * image.ClusterSize, 20);
        image.SetDirectoryEntry("SHORT.BIN", 20, (uint)(3 * image.ClusterSize));

        using var fs = image.Open();

        Assert.ThrowsAny<IOException>(() => fs.ReadAllBytes("SHORT.BIN"));
        Assert.ThrowsAny<IOException>(() => fs.GetFileExtents("SHORT.BIN").Count());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"\")]
    [InlineData("DIR")]
    [InlineData("MISSING.BIN")]
    [InlineData(@"MISSING\A.BIN")]
    [InlineData(@"A.BIN\B.BIN")]
    public void PathErrorsAreThrownByTheCallAsPathToExtentsThrowsThem(string? path)
    {
        var image = FatTestImage.Format(FatType.Fat12);
        using var fs = image.Open();
        fs.CreateDirectory("DIR");
        fs.WriteAllBytes("A.BIN", [1]);

        var expected = Record.Exception(() => fs.PathToExtents(path!).ToList());
        var actual = Record.Exception(() => { fs.GetFileExtents(path!); });

        Assert.NotNull(expected);
        Assert.NotNull(actual);
        Assert.Equal(expected!.GetType(), actual!.GetType());
    }

    [Theory]
    [InlineData(FatType.Fat12)]
    [InlineData(FatType.Fat16)]
    [InlineData(FatType.Fat32)]
    public void EnumerationStopsAfterTheFatChangesOrTheFileSystemIsClosed(FatType variant)
    {
        var image = FatTestImage.Format(variant);
        image.PlaceFile("FRAG.BIN", 2 * image.ClusterSize, 20, 30);
        var fs = image.Open();
        var extents = fs.GetFileExtents("FRAG.BIN");

        using (var enumerator = extents.GetEnumerator())
        {
            Assert.True(enumerator.MoveNext());
            fs.WriteAllBytes("OTHER.BIN", [1]);
            Assert.Throws<InvalidOperationException>(() => enumerator.MoveNext());
        }

        // The ranges belong to the file as it was at the call, so the same sequence cannot be used again.
        Assert.Throws<InvalidOperationException>(() => extents.ToList());

        using (var enumerator = fs.GetFileExtents("FRAG.BIN").GetEnumerator())
        {
            Assert.True(enumerator.MoveNext());
            fs.Dispose();
            Assert.Throws<ObjectDisposedException>(() => enumerator.MoveNext());
        }

        Assert.Throws<ObjectDisposedException>(() => { fs.GetFileExtents("FRAG.BIN"); });
    }

    [Fact]
    public void LargestFileAndPositionsBeyond4GiB()
    {
        const uint length = uint.MaxValue;
        var image = FatTestImage.Format(FatType.Fat32, 9_000_000);
        var cs = image.ClusterSize;
        var clusters = (uint)((length + cs - 1) / cs);
        const uint first = 3;
        const uint farCluster = 1_100_000;
        image.PlaceFile("HUGE.BIN", 0);
        image.SetEntries(Enumerable.Range(0, (int)clusters - 2)
                                   .Select(i => (first + (uint)i, first + (uint)i + 1))
                                   .Concat([(first + clusters - 2, farCluster), (farCluster, image.EndOfChain)]));

        image.SetDirectoryEntry("HUGE.BIN", first, length);

        using var fs = image.Open();
        var extents = fs.GetFileExtents("HUGE.BIN").ToList();

        var head = (clusters - 1) * cs;
        Assert.True(image.ClusterOffset(farCluster) > uint.MaxValue);
        Assert.Equal(
        [
            new FileExtent(0, head, image.ClusterOffset(first), head, 0, FileExtentFlags.None),
            new FileExtent(head, length - head, image.ClusterOffset(farCluster), length - head, 0, FileExtentFlags.None)
        ], extents);
    }

    [Theory]
    [InlineData(FileExtentFlags.None, true)]
    [InlineData(FileExtentFlags.Inline, true)]
    [InlineData(FileExtentFlags.Shared, true)]
    [InlineData(FileExtentFlags.Unwritten, false)]
    [InlineData(FileExtentFlags.Encoded, false)]
    [InlineData(FileExtentFlags.Unknown, false)]
    [InlineData(FileExtentFlags.Encoded | FileExtentFlags.Continuation, false)]
    [InlineData(FileExtentFlags.Inline | FileExtentFlags.Encoded, false)]
    public void CanReadDirectlyFollowsTheFlags(FileExtentFlags flags, bool expected)
        => Assert.Equal(expected, new FileExtent(0, 1, 512, 1, 0, flags).CanReadDirectly);
}