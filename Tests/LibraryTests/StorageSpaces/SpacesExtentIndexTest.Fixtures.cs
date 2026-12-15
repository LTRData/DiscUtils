using System.Collections.Generic;
using System.Linq;
using DiscUtils.StorageSpaces;
using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Layout;
using DiscUtils.StorageSpaces.Records;
using DiscUtils.StorageSpaces.Volumes.Internal;
using LTRData.Extensions.Buffers;
using Xunit.Abstractions;

namespace LibraryTests.StorageSpaces;

// The tests of SpacesExtentIndexTest.cs that read the dataset's fixtures.

public partial class SpacesExtentIndexTest
{
    /// <summary>
    ///     On every fixture, every space record's map (own extents and tiers): each column copy's extent at every slab start up to past the end of
    ///     its extents, and at offsets inside slabs, is the one the linear search over the copy's list finds, at the same offset.
    /// </summary>
    [SpacesFact]
    public void EveryFixture_SpaceMapFindsWhatTheLinearSearchFinds()
    {
        foreach (var name in SpacesDataset.Spaces.Fixtures)
        {
            using var fixture = SpacesFixture.Open(name);

            foreach (var found in OpenedPool.Discover(fixture.Disks))
            {
                if (found.Pool is not { } opened)
                {
                    continue;
                }

                var pool = opened.Pool;

                foreach (var space in pool.SpaceRecords)
                {
                    var map = new SpaceMap(space, pool.Pool, pool.Extents, pool.Tiers);

                    if (map.SlabSize == 0)
                    {
                        continue;
                    }

                    var geometries = map.TierRegions.Select(r => r.Geometry).Prepend(map.Base).Distinct().ToList();
                    var end = pool.Extents.Where(e => e.Layout.OwnerId == space.RecordId || geometries.Any(g => g.Tier?.RecordId == e.Layout.OwnerId))
                                  .Select(e => (e.Layout.VirtualOffset + e.Layout.Length) * map.ExtentUnit)
                                  .DefaultIfEmpty(0ul).Max();

                    var slabs = (end / map.SlabSize) + 2;

                    for (ulong slab = 0; slab < slabs; slab++)
                    {
                        foreach (var offset in new[] { slab * map.SlabSize, (slab * map.SlabSize) + (map.SlabSize / 2) })
                        {
                            var geometry = map.GeometryAt(offset);

                            for (uint column = 0; column < geometry.Columns; column++)
                            for (uint copy = 0; copy < geometry.Copies + 1; copy++)
                            {
                                geometry.TryGetExtents(column, copy, out var extents);
                                var values = extents.Select(e => (e.Layout.VirtualOffset, e.Layout.Length)).ToList();
                                var expected = Linear(values, map.ExtentUnit, map.SlabSize, geometry.AllocationSize, offset);
                                var hit = map.TryGetExtent(column, copy, offset, out var extent, out var within);
                                Assert.True((expected.Item >= 0) == hit, $"{name} {space.Layout.Name} column {column} copy {copy} at {offset}");

                                if (hit)
                                {
                                    Assert.Same(extents[expected.Item], extent);
                                    Assert.Equal(expected.Offset, within);
                                }
                            }
                        }
                    }
                }
            }
        }
    }
}

public partial class SpacesDiscoveryScopeTest
{
    /// <summary>On a fixture, the scan and <see cref="StorageSpacesPool.Discover" /> share one opening and agree on every space's identities.</summary>
    [SpacesFact("win2028pre-ntfs")]
    public void Fixture_ScanAndDiscoverShareOneOpening()
    {
        using var fixture = SpacesFixture.Open("win2028pre-ntfs");
        var disks = fixture.Disks;
        using var scope = StorageSpacesPool.ShareDiscovery(disks);
        var manager = SpacesTestSupport.Manager(fixture);
        var identities = new HashSet<string>(manager.GetLogicalVolumes().Select(v => v.Identity));
        Assert.Equal(1, scope.DiscoveryCount);
        var pools = StorageSpacesPool.Discover(disks);
        Assert.Equal(1, scope.DiscoveryCount);

        Assert.True(Assert.Single(pools).TryGetPool(out var pool));

        foreach (var space in pool.Spaces)
        {
            var spaceIdentities = space.GetVolumeIdentities();
            Assert.NotEmpty(spaceIdentities);
            Assert.All(spaceIdentities, id => Assert.Contains(id, identities));
            Assert.Equal(spaceIdentities, space.GetVolumeIdentities());
        }
    }
}

/// <summary>A space's overlays and config stores are each loaded once per pool open.</summary>
public class SpacesOverlayLoadTest(ITestOutputHelper output)
{
    /// <summary>
    ///     On every fixture, for every top-level space: its children without a slot get the same loaded config store as the space; the journal and
    ///     cache keep the child stream they read through, which is the child the reader takes them from; and a legacy journal child (usage 3) that
    ///     is both the dirty-region table and the journal is opened once for both.
    /// </summary>
    [SpacesFact]
    public void EveryFixture_LoadsEachStoreAndOverlayChildOnce()
    {
        var journals = 0;
        var caches = 0;
        var sharedChildren = 0;

        foreach (var name in SpacesDataset.Spaces.Fixtures)
        {
            using var fixture = SpacesFixture.Open(name);

            foreach (var found in OpenedPool.Discover(fixture.Disks))
            {
                if (found.Pool is not { } opened)
                {
                    continue;
                }

                var pool = opened.Pool;

                foreach (var space in pool.SpaceRecords.Where(s => s.Layout.ParentId == 0 && s.Layout.Usage != SpaceUsage.Configuration))
                {
                    var stream = pool.OpenSpace(space);
                    var children = pool.SpaceRecords.Where(s => s.Layout.ParentId == space.RecordId).ToList();
                    SpaceRecord? Child(SpaceUsage usage) => children.FirstOrDefault(c => c.Layout.Usage == usage);

                    if (pool.TryLoadSpaceConfig(space, out var config))
                    {
                        Assert.Same(config, stream.Config);

                        foreach (var child in children.Where(c => c.Layout.ConfigSlot == uint.MaxValue))
                        {
                            Assert.True(pool.TryLoadSpaceConfig(child, out var childConfig));
                            Assert.Same(config, childConfig);
                        }
                    }

                    Assert.Equal(stream.Journal is null, stream.JournalSource is null);

                    if (stream.JournalSource is { } journalSource)
                    {
                        journals++;
                        Assert.Same(Child(SpaceUsage.CacheLog) ?? Child(SpaceUsage.Journal), journalSource.Record);

                        if (Child(SpaceUsage.DirtyRegionTracking) is null && ReferenceEquals(journalSource.Record, Child(SpaceUsage.Journal)))
                        {
                            sharedChildren++;
                        }
                    }

                    Assert.Equal(stream.Cache is null, stream.CacheSource is null);

                    if (stream.CacheSource is { } cacheSource)
                    {
                        caches++;
                        Assert.Same(Child(SpaceUsage.CacheLines), cacheSource.Record);
                    }
                }
            }
        }

        // The fixtures have spaces with journals and caches; which of them have a legacy usage-3 child is reported, not required.
        Assert.True(journals > 0, "no fixture space has a journal");
        Assert.True(caches > 0, "no fixture space has a cache");
        output.WriteLine($"journals {journals}, caches {caches}, legacy journal children shared {sharedChildren}");
    }
}