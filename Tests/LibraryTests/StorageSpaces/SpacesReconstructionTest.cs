using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.Partitions;
using DiscUtils.Raw;
using DiscUtils.StorageSpaces;
using DiscUtils.Streams;
using static LibraryTests.StorageSpaces.SyntheticPool;

namespace LibraryTests.StorageSpaces;

/// <summary>End-to-end tests through both the pool API and the registered volume manager.</summary>
public class SpacesReconstructionTest
{
    [Theory]
    [InlineData(true, 9)]
    [InlineData(false, 12)]
    public void Discovery_SharesOneSnapshotInEitherOrder(bool disksFirst, byte shift)
    {
        using var pool = new SyntheticPool(sectorShift: shift);
        var manager = pool.Manager();
        if (disksFirst)
        {
            Assert.Single(manager.GetLogicalDisks());
            Assert.All(pool.Members, m => Assert.Equal(0, m.DataReads));
        }
        else
        {
            Assert.Single(manager.GetLogicalVolumes());
        }

        var reads = pool.Members.Sum(m => m.StoreReads);
        Assert.True(reads > 0);
        var info = Assert.Single(manager.GetLogicalDisks());
        var volume = Assert.Single(manager.GetLogicalVolumes());
        Assert.Equal(reads, pool.Members.Sum(m => m.StoreReads));
        Assert.Equal(LogicalDiskStatus.Healthy, info.Status);
        Assert.Equal(Unit, info.Capacity);
        Assert.NotEqual(volume.Identity, info.Identity);

        using var second = info.OpenDisk();
        using (var first = info.OpenDisk())
        {
            Assert.Equal(1 << shift, first.SectorSize);
            Assert.Equal(1 << shift, first.Geometry?.BytesPerSector);
            Assert.False(first.Content.CanWrite);
            Assert.Equal(0x5A, first.Content.ReadByte());
            Assert.Equal(0, second.Content.Position);
        }

        Assert.Equal(0x5A, second.Content.ReadByte());
        using var stream = volume.Open();
        Assert.Equal(0x5A, stream.ReadByte());
        var reversed = new VolumeManager(pool.Disks[1]);
        var degraded = Assert.Single(reversed.GetLogicalDisks());
        Assert.Equal(LogicalDiskStatus.Degraded, degraded.Status);
        Assert.Equal(info.Identity, degraded.Identity);
        reversed.AddDisk(pool.Disks[0]);
        var complete = Assert.Single(reversed.GetLogicalDisks());
        Assert.Equal(LogicalDiskStatus.Healthy, complete.Status);
        Assert.Equal(info.Identity, complete.Identity);
        using var earlier = degraded.OpenDisk();
        Assert.Equal(0x5A, earlier.Content.ReadByte());
    }

    [Fact]
    public void SparseMapping_PreservesTheThinHoleOnBothDiskPaths()
    {
        using var pool = new SyntheticPool(thin: true, gap: true);
        using var scope = StorageSpacesPool.ShareDiscovery(pool.Disks);
        var info = Assert.Single(pool.Manager().GetLogicalDisks());
        var space = Assert.Single(Assert.Single(StorageSpacesPool.OpenAll(pool.Disks)).Spaces);
        Assert.Equal(1, scope.DiscoveryCount);
        Assert.Equal(2 * Unit, space.AllocatedLength);
        using var direct = space.OpenDisk();
        using var mapped = info.OpenDisk();
        foreach (var disk in new[] { direct, mapped })
        {
            var stream = disk.Content;
            Assert.Equal(3 * Unit, stream.Length);
            Assert.Equal(new[] { (0L, Unit), (2 * Unit, Unit) }, stream.Extents.Select(e => (e.Start, e.Length)));
            Assert.Empty(stream.GetExtentsInRange(Unit, Unit));
            Assert.Equal(new[] { (Unit - 512, 512L), (2 * Unit, 512L) },
                stream.GetExtentsInRange(Unit - 512, Unit + 1024).Select(e => (e.Start, e.Length)));
            stream.Position = (2 * Unit) - 1;
            var bytes = new byte[2];
            Assert.Equal(2, stream.Read(bytes, 0, bytes.Length));
            Assert.Equal(new byte[] { 0, 0xA5 }, bytes);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingSlab_OnlyThinSpaceReturnsZeros(bool thin)
    {
        using var pool = new SyntheticPool(thin: thin, omitFirst: true, gap: true);
        var space = Assert.Single(StorageSpacesPool.Open(pool.Disks).Spaces);
        using var disk = space.OpenDisk();
        var stream = disk.Content;
        Assert.Equal(Unit, space.AllocatedLength);
        if (thin)
        {
            Assert.Equal(LogicalVolumeStatus.Healthy, space.Status);
            Assert.Equal(0, stream.ReadByte());
            Assert.Empty(stream.GetExtentsInRange(0, 2 * Unit));
        }
        else
        {
            Assert.Equal(LogicalVolumeStatus.Failed, space.Status);
            Assert.NotEqual(StorageSpaceCopyFaults.None, space.CopyFaults);
            Assert.Throws<IOException>(() => stream.ReadByte());
            Assert.Equal(0, stream.Position);
            Assert.Equal(stream.Length, Assert.Single(stream.Extents).Length);
            var info = Assert.Single(pool.Manager().GetLogicalDisks());
            Assert.Equal(LogicalDiskStatus.Degraded, info.Status);
            using var partial = info.OpenDisk();
            partial.Content.Position = 2 * Unit;
            Assert.Equal(0xA5, partial.Content.ReadByte());
        }

        stream.Position = 2 * Unit;
        Assert.Equal(0xA5, stream.ReadByte());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingParityColumn_ReconstructsFromRemainingColumns(bool thin)
    {
        using var pool = new SyntheticPool(thin: thin, parity: true, omitFirst: true);
        var space = Assert.Single(StorageSpacesPool.Open(pool.Disks).Spaces);
        Assert.Equal(LogicalVolumeStatus.FailedRedundancy, space.Status);
        Assert.NotEqual(StorageSpaceCopyFaults.None, space.CopyFaults);
        using var disk = space.OpenDisk();
        Assert.Equal(0x5A, disk.Content.ReadByte());
        pool.Members[1].FailAt = Data;
        disk.Content.Position = 0;
        Assert.Throws<IOException>(() => disk.Content.ReadByte());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MemberIoError_UsesRedundancyAndRetriesAfterFailure(bool parity)
    {
        using var pool = new SyntheticPool(parity: parity);
        using var disk = Assert.Single(StorageSpacesPool.Open(pool.Disks).Spaces).OpenDisk();
        var stream = disk.Content;
        pool.Members[0].FailAt = Data;
        Assert.Equal(0x5A, stream.ReadByte());
        stream.Position = 0;
        pool.Members[1].FailAt = Data;
        var bytes = new byte[1];
        await Assert.ThrowsAsync<IOException>(() => stream.ReadAsync(bytes, 0, 1));
        Assert.Equal(0, stream.Position);
        pool.Members[1].FailAt = null;
        Assert.Equal(1, await stream.ReadAsync(bytes, 0, 1));
        Assert.Equal(0x5A, bytes[0]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(512)]
    public void MetadataIoError_UsesAnotherCurrentCopy(int offset)
    {
        using var pool = new SyntheticPool();
        pool.Members[0].FailAt = Store + offset;
        Assert.Single(StorageSpacesPool.Open(pool.Disks).Spaces);
        pool.Members[1].FailAt = Store + offset;
        Assert.ThrowsAny<IOException>(() => StorageSpacesPool.Open(pool.Disks));
        pool.Members[0].FailAt = null;
        Assert.Single(StorageSpacesPool.Open(pool.Disks).Spaces);
    }

    [Fact]
    public void MetadataIoError_DoesNotRollBackToAnOlderSequence()
    {
        using var pool = new SyntheticPool(olderSecondCopy: true);
        pool.Members[0].FailAt = Store + 512;
        Assert.ThrowsAny<IOException>(() => StorageSpacesPool.Open(pool.Disks));
    }

    [Fact]
    public void UnreadablePartitionTable_RetriesOnTheSameSpace()
    {
        using var pool = new SyntheticPool();
        var content = new SparseMemoryStream();
        using var inner = Disk.Initialize(content, Ownership.Dispose, Unit, Geometry.FromCapacity(Unit, 4096));
        GuidPartitionTable.Initialize(inner).Create(256, 8191, GuidPartitionTypes.WindowsBasicData, 0, "data");
        foreach (var extent in content.Extents)
        {
            var bytes = new byte[checked((int)extent.Length)];
            content.Position = extent.Start;
            content.ReadExactly(bytes, 0, bytes.Length);
            foreach (var member in pool.Members)
            {
                member.Position = Data + extent.Start;
                member.Write(bytes, 0, bytes.Length);
                member.FailAt = Data + 4096;
            }
        }

        using var scope = StorageSpacesPool.ShareDiscovery(pool.Disks);
        var space = Assert.Single(Assert.Single(StorageSpacesPool.OpenAll(pool.Disks)).Spaces);
        var manager = pool.Manager();
        var disk = Assert.Single(manager.GetLogicalDisks());
        Assert.Equal(LogicalDiskStatus.Healthy, disk.Status);
        var unavailable = Assert.Single(manager.GetLogicalVolumes());
        Assert.Equal(LogicalVolumeStatus.Failed, unavailable.Status);
        Assert.Equal(unavailable.Identity, Assert.Single(space.GetVolumeIdentities()));
        foreach (var member in pool.Members)
        {
            member.FailAt = null;
        }

        var recovered = Assert.Single(space.GetVolumeIdentities());
        Assert.NotEqual(unavailable.Identity, recovered);
        var partition = Assert.Single(pool.Manager().GetLogicalVolumes());
        Assert.Equal(recovered, partition.Identity);
        Assert.Equal((8192 - 256) * 4096L, partition.Length);
        using var reopened = disk.OpenDisk();
        Assert.Equal(partition.Length, Assert.Single(new VolumeManager(reopened).GetPhysicalVolumes()).Length);
    }

    [Fact]
    public void DirtyRegionTable_DistinguishesUnloadedFromAbsent()
    {
        using var pool = new SyntheticPool(dirtyRegionChild: true);
        var space = Assert.Single(StorageSpacesPool.Open(pool.Disks).Spaces);
        Assert.Equal(StorageSpaceOverlayState.NotLoaded, space.DirtyRegions);
        Assert.Equal(StorageSpaceOverlayState.None, space.Journal);
        Assert.Single(pool.Manager().GetLogicalDisks());
    }

    [Fact]
    public void InvalidSpaceGeometry_ReportsFailureWithoutAnOpener()
    {
        using var pool = new SyntheticPool(copies: 9);
        var discovery = Assert.Single(StorageSpacesPool.OpenAll(pool.Disks));
        var error = Assert.Single(discovery.FailedSpaces);
        var info = Assert.Single(pool.Manager().GetLogicalDisks());
        Assert.Equal(LogicalDiskStatus.Failed, info.Status);
        Assert.Equal(Unit, info.Capacity);
        Assert.Equal(error.Error.Message, info.Description);
        Assert.Throws<IOException>(() => info.OpenDisk());
    }

    [Theory]
    [InlineData(32)]
    [InlineData(50)]
    [InlineData(254)]
    public void InvalidShift_DoesNotWrap(byte exponent)
    {
        using var pool = new SyntheticPool(interleaveShift: exponent);
        Assert.Throws<InvalidDataException>(() => StorageSpacesPool.Open(pool.Disks));
    }

    [Fact]
    public void UnspecifiedShift_UsesTheDefaultInterleave()
    {
        using var pool = new SyntheticPool(interleaveShift: 255);
        var space = Assert.Single(StorageSpacesPool.Open(pool.Disks).Spaces);
        Assert.Equal(256u << 10, space.Interleave);
        using var disk = space.OpenDisk();
        Assert.Equal(0x5A, disk.Content.ReadByte());
    }
}
