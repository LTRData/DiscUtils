using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.Partitions;
using DiscUtils.Raw;
using DiscUtils.StorageSpaces;
using DiscUtils.Streams;

namespace LibraryTests.StorageSpaces;

/// <summary>
///     How Storage Spaces pools of the dataset appear through <see cref="VolumeManager" />: claimed member partitions, several pools, stable
///     identities, unrelated disks, independent and read-only streams, and the per-pool lock.
/// </summary>
public class SpacesDiscoveryTest
{
    [SpacesFact("win2025-thin")]
    public void MemberPartitions_AreNotAlsoVolumes()
    {
        using var fixture = SpacesFixture.Open("win2025-thin");
        var manager = SpacesTestSupport.Manager(fixture);
        var members = manager.GetPhysicalVolumes().Where(p => p.Partition is GuidPartitionInfo { GuidType: var t } && t == GuidPartitionTypes.WindowsStorageSpaces).ToList();
        Assert.Equal(fixture.Disks.Count, members.Count);

        // A 1:1 volume over a member partition would have that partition as its physical volume (identity "VLP:" + its identity).
        var logical = manager.GetLogicalVolumes();
        var memberIds = members.Select(m => m.Identity).ToList();
        Assert.DoesNotContain(logical, v => v.PhysicalVolume is { } p && memberIds.Contains(p.Identity));
        Assert.DoesNotContain(logical, v => memberIds.Any(id => v.Identity.EndsWith(id, StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(fixture.Spaces.Count, logical.Count(v => v.TypeAsString?.StartsWith("Storage Spaces", StringComparison.Ordinal) == true));
    }

    [SpacesFact("win2025-thin", "win2025-mirror3")]
    public void TwoPoolsAndAnUnrelatedDisk_InOneManager_AllAppear()
    {
        using var thin = SpacesFixture.Open("win2025-thin");
        using var mirror = SpacesFixture.Open("win2025-mirror3");
        using var other = UnrelatedDisk(out var otherPartition);
        SpacesTestSupport.Register();

        var manager = new VolumeManager();

        foreach (var disk in thin.Disks.Concat(mirror.Disks).Concat([other]))
        {
            manager.AddDisk(disk);
        }

        var a = SpacesTestSupport.VolumesBySpace(thin, manager);
        var b = SpacesTestSupport.VolumesBySpace(mirror, manager);
        var identities = a.Values.Concat(b.Values).Select(v => v.Identity).ToList();
        Assert.Equal(identities.Count, identities.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(manager.GetLogicalVolumes(), v => v.Length == otherPartition);

        foreach (var pair in a.Concat(b))
        {
            using var stream = pair.Value.Open();
            SpacesTestSupport.CheckSamples(stream, pair.Key, 8);
        }

        // The public API picks the pool most members belong to, or the one named; OpenAll gives both.
        var all = StorageSpacesPool.OpenAll(thin.Disks.Concat(mirror.Disks).Concat([other]));
        Assert.Equal(new[] { mirror.PoolId, thin.PoolId }.OrderBy(g => g), all.Select(p => p.Id).OrderBy(g => g));
        Assert.Equal(thin.PoolId, StorageSpacesPool.Open(thin.Disks.Concat(mirror.Disks), thin.PoolId).Id);
    }

    [SpacesFact("win2025-multislab")]
    public void Identities_AreStableAcrossOpens()
    {
        string[] Identities()
        {
            using var fixture = SpacesFixture.Open("win2025-multislab");
            return SpacesTestSupport.Manager(fixture).GetLogicalVolumes()
                                    .Where(v => v.TypeAsString?.StartsWith("Storage Spaces", StringComparison.Ordinal) == true)
                                    .Select(v => v.Identity).OrderBy(i => i, StringComparer.Ordinal).ToArray();
        }

        var first = Identities();
        Assert.Equal(2, first.Length);
        Assert.Equal(first, Identities());
    }

    [SpacesFact("win2025-mirror2")]
    public void Streams_AreIndependentReadOnlyAndReadSynchronously()
    {
        using var fixture = SpacesFixture.Open("win2025-mirror2");
        var space = fixture.Spaces.Single();
        var volume = SpacesTestSupport.VolumesBySpace(fixture, SpacesTestSupport.Manager(fixture))[space];
        var first = volume.Open();
        using var second = volume.Open();

        first.Position = 1 << 20;
        second.Position = 3 << 20;
        Assert.Equal(1 << 20, first.Position);
        first.Dispose();
        Assert.Equal(3 << 20, second.Position);
        SpacesTestSupport.CheckSamples(second, space, 4);

        Assert.False(second.CanWrite);
        Assert.Throws<InvalidOperationException>(() => second.Write(new byte[512], 0, 512));
        Assert.All(fixture.Disks, d => Assert.False(d.Content.CanWrite));

        // Async reads complete synchronously and read the same bytes.
        var buffer = new byte[64 << 10];
        second.Position = 5 << 20;
        var task = second.ReadAsync(buffer, 0, buffer.Length);
        Assert.True(task.IsCompleted);
        Assert.Equal(buffer.Length, task.Result);
        Assert.Null(space.FirstMismatch(buffer, 5 << 20));
    }

    [SpacesFact("win2025-interleave")]
    public void SpacesOfOnePool_ReadConcurrently()
    {
        using var fixture = SpacesFixture.Open("win2025-interleave");
        var volumes = SpacesTestSupport.VolumesBySpace(fixture, SpacesTestSupport.Manager(fixture));
        Parallel.ForEach(volumes, new ParallelOptions { MaxDegreeOfParallelism = 4 }, pair =>
        {
            using var stream = pair.Value.Open();
            SpacesTestSupport.CheckSamples(stream, pair.Key, 32);
        });
    }

    /// <summary>A small GPT disk with one basic data partition, not a pool member.</summary>
    private static Disk UnrelatedDisk(out long partitionLength)
    {
        const long capacity = 16L << 20;
        var disk = Disk.Initialize(new MemoryStream(), Ownership.Dispose, capacity, Geometry.FromCapacity(capacity, 512));
        var gpt = GuidPartitionTable.Initialize(disk);
        var index = gpt.Create(2048, 2048 + 16383, GuidPartitionTypes.WindowsBasicData, 0, "data");
        partitionLength = gpt[index].SectorCount * 512;
        return disk;
    }
}