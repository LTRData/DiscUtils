using System;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.Partitions;
using DiscUtils.Raw;
using DiscUtils.StorageSpaces.Volumes.Internal;
using DiscUtils.Streams;

namespace LibraryTests.StorageSpaces;

/// <summary>
///     The volumes of a space that holds a partition table. No Windows-made fixture has one, so this is <b>synthetic</b>: the space's content
///     is an in-memory disk partitioned by DiscUtils' own GPT and MBR writers, handed to the internal mapping that an opened space goes
///     through (<c>SpaceVolumes.Map</c>). It shows the mapping, not that Windows lays out such a space this way.
/// </summary>
public class SpacesInnerPartitionTest
{
    private const long SpaceLength = 64L << 20;
    private static readonly Guid PoolId = new Guid("327b0470-0dc7-4a2b-8862-d6bb665a9f3d");
    private static readonly Guid SpaceId = new Guid("db5a6c2b-5a71-4ca3-8e6f-7e9e6323b971");

    [Theory]
    [InlineData(512)]
    [InlineData(4096)]
    public void GptInsideSpace_GivesOneVolumePerPartition_WithThePartitionsUniqueGuid(int sectorSize)
    {
        var content = new MemoryStream();
        long[] starts, lengths;
        Guid[] ids;

        using (var disk = Disk.Initialize(content, Ownership.None, SpaceLength, Geometry.FromCapacity(SpaceLength, sectorSize)))
        {
            var gpt = GuidPartitionTable.Initialize(disk);
            var sectors = SpaceLength / sectorSize;
            var a = gpt.Create(sectors / 8, (sectors / 2) - 1, GuidPartitionTypes.WindowsBasicData, 0, "first");
            var b = gpt.Create(sectors / 2, sectors - (sectors / 8), GuidPartitionTypes.WindowsBasicData, 0, "second");
            var partitions = new[] { (GuidPartitionInfo)gpt[a], (GuidPartitionInfo)gpt[b] };
            starts = partitions.Select(p => p.FirstSector * sectorSize).ToArray();
            lengths = partitions.Select(p => p.SectorCount * sectorSize).ToArray();
            ids = partitions.Select(p => p.Identity).ToArray();

            for (var i = 0; i < 2; i++)
            {
                Mark(disk.Content, starts[i], lengths[i], i);
            }
        }

        var volumes = SpaceVolumes.Map(Opener(content), SpaceLength, sectorSize, PoolId, SpaceId, LogicalVolumeStatus.FailedRedundancy, "whole space");

        Assert.Equal(2, volumes.Count);

        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(SpacesTestSupport.VolumeIdentity(ids[i]), volumes[i].Identity, true);
            Assert.Equal(lengths[i], volumes[i].Length);
            Assert.Equal(LogicalVolumeStatus.FailedRedundancy, volumes[i].Status);
            AssertMarked(volumes[i], lengths[i], i);
        }
    }

    [Fact]
    public void GptWithFourKSectors_IsOnlyFoundWithThePoolsSectorSize()
    {
        var content = new MemoryStream();

        using (var disk = Disk.Initialize(content, Ownership.None, SpaceLength, Geometry.FromCapacity(SpaceLength, 4096)))
        {
            var gpt = GuidPartitionTable.Initialize(disk);
            gpt.Create(256, 8191, GuidPartitionTypes.WindowsBasicData, 0, "data");
        }

        Assert.Single(SpaceVolumes.Map(Opener(content), SpaceLength, 4096, PoolId, SpaceId, LogicalVolumeStatus.Healthy, "whole space"),
            v => v.Length == (8192 - 256) * 4096L);

        var at512 = SpaceVolumes.Map(Opener(content), SpaceLength, 512, PoolId, SpaceId, LogicalVolumeStatus.Healthy, "whole space");
        Assert.DoesNotContain(at512, v => v.Length == (8192 - 256) * 4096L);
    }

    [Fact]
    public void MbrInsideSpace_GivesOneVolumePerPartition_WithDerivedIdentities()
    {
        var content = new MemoryStream();
        long[] starts = [2048 * 512L, 65536 * 512L];
        long[] lengths = [(65536 - 2048) * 512L, 32768 * 512L];

        using (var disk = Disk.Initialize(content, Ownership.None, SpaceLength, Geometry.FromCapacity(SpaceLength, 512)))
        {
            var mbr = BiosPartitionTable.Initialize(disk);
            mbr.CreatePrimaryBySector(2048, 65535, BiosPartitionTypes.Ntfs, false);
            mbr.CreatePrimaryBySector(65536, 65536 + 32767, BiosPartitionTypes.Fat32Lba, false);

            for (var i = 0; i < 2; i++)
            {
                Mark(disk.Content, starts[i], lengths[i], i);
            }
        }

        var volumes = SpaceVolumes.Map(Opener(content), SpaceLength, 512, PoolId, SpaceId, LogicalVolumeStatus.Healthy, "whole space");

        Assert.Equal(2, volumes.Count);
        Assert.Equal(BiosPartitionTypes.Ntfs, volumes[0].BiosType);
        Assert.Equal(BiosPartitionTypes.Fat32Lba, volumes[1].BiosType);

        for (var i = 0; i < 2; i++)
        {
            // Partition numbers are 1-based; 0 is the whole space.
            Assert.Equal(SpacesTestSupport.VolumeIdentity(SpacesTestSupport.ExpectedIdentity(PoolId, SpaceId, i + 1)), volumes[i].Identity, true);
            Assert.Equal(lengths[i], volumes[i].Length);
            AssertMarked(volumes[i], lengths[i], i);
        }
    }

    [Fact]
    public void UnpartitionedSpace_IsOneWholeVolume()
    {
        var bytes = new byte[SpaceLength];
        PositionCoded.Write(bytes.AsSpan(0, PositionCoded.UnitSize), 1, 1, 0);
        var content = new MemoryStream(bytes);

        var volume = Assert.Single(SpaceVolumes.Map(Opener(content), SpaceLength, 512, PoolId, SpaceId, LogicalVolumeStatus.Failed, "whole space"));

        Assert.Equal(SpacesTestSupport.VolumeIdentity(SpacesTestSupport.ExpectedIdentity(PoolId, SpaceId, 0)), volume.Identity, true);
        Assert.Equal(SpaceLength, volume.Length);
        Assert.Equal("whole space", volume.TypeAsString);
        Assert.Equal(LogicalVolumeStatus.Failed, volume.Status);
        using var stream = volume.Open();
        var unit = new byte[PositionCoded.UnitSize];
        SpacesTestSupport.ReadExactly(stream, unit, unit.Length);
        Assert.True(PositionCoded.Matches(unit, 1, 1, 0));
    }

    private static Func<SparseStream> Opener(MemoryStream content)
    {
        var bytes = content.ToArray();
        return () => SparseStream.FromStream(new MemoryStream(bytes, false), Ownership.Dispose);
    }

    /// <summary>Coded units at the first and last unit of a partition, space index = partition index, offsets relative to the partition.</summary>
    private static void Mark(Stream disk, long start, long length, int index)
    {
        var unit = new byte[PositionCoded.UnitSize];

        foreach (var at in new[] { 0L, length - PositionCoded.UnitSize })
        {
            PositionCoded.Write(unit, 7, (uint)index, (ulong)at);
            disk.Position = start + at;
            disk.Write(unit, 0, unit.Length);
        }
    }

    private static void AssertMarked(LogicalVolumeInfo volume, long length, int index)
    {
        using var stream = volume.Open();
        Assert.Equal(length, stream.Length);
        var unit = new byte[PositionCoded.UnitSize];

        foreach (var at in new[] { 0L, length - PositionCoded.UnitSize })
        {
            stream.Position = at;
            SpacesTestSupport.ReadExactly(stream, unit, unit.Length);
            Assert.True(PositionCoded.Matches(unit, 7, (uint)index, (ulong)at), $"Partition {index} at {at}: {PositionCoded.Describe(unit)}");
        }
    }
}