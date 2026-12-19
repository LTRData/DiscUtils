using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.Raw;
using DiscUtils.StorageSpaces;
using DiscUtils.StorageSpaces.Layout;
using DiscUtils.StorageSpaces.Layout.Internal;
using DiscUtils.Streams;

namespace LibraryTests.StorageSpaces;

/// <summary>
///     The extent index behind <see cref="SpaceMap.TryGetExtent" /> finds what the linear search it replaced found (the first extent in list order
///     that holds the slab, at the same offset), on synthetic lists and on every fixture's spaces, and a lookup allocates nothing however many
///     extents a column copy has.
/// </summary>
public partial class SpacesExtentIndexTest
{
    /// <summary>The search <see cref="SpaceMap.TryGetExtent" /> made before the index, on plain values: list position and offset, or -1.</summary>
    private static (int Item, ulong Offset) Linear(IReadOnlyList<(ulong VirtualOffset, ulong Length)> list, ulong unit, ulong slabSize, ulong allocationSize,
        ulong slabStart)
    {
        for (var i = 0; i < list.Count; i++)
        {
            var start = checked(list[i].VirtualOffset * unit);
            var length = checked(list[i].Length * unit);

            if (slabStart >= start)
            {
                var within = (slabStart - start) / slabSize * allocationSize;

                if (within < length)
                {
                    return (i, within);
                }
            }
        }

        return (-1, 0);
    }

    private static void AssertSame((ulong, ulong)[] list, ulong unit, ulong slabSize, ulong allocationSize, IEnumerable<ulong> offsets)
    {
        var index = ExtentIndex.Build(list, unit, slabSize, allocationSize);
        Assert.False(index.Linear);
        Assert.True(index.SegmentCount <= Math.Max(1, 2 * list.Length), $"{index.SegmentCount} segments for {list.Length} extents.");

        foreach (var offset in offsets)
        {
            var expected = Linear(list, unit, slabSize, allocationSize, offset);
            var found = index.TryFind(offset, out var item);
            Assert.True(expected.Item == (found ? item : -1),
                $"At {offset} (unit {unit}, slab {slabSize}, allocation {allocationSize}) the linear search finds {expected.Item}, the index {(found ? item : -1)}: "
                + string.Join(", ", list.Select(e => $"{e.Item1}+{e.Item2}")));
        }
    }

    /// <summary>Every offset from 0 to past the end of the extents, and around each extent's boundaries.</summary>
    private static IEnumerable<ulong> Offsets((ulong VirtualOffset, ulong Length)[] list, ulong unit, ulong slabSize, ulong step)
    {
        var end = list.Length == 0 ? 4 * slabSize : (list.Max(e => (e.VirtualOffset + e.Length) * unit) * 4) + (2 * slabSize);

        for (ulong offset = 0; offset <= end; offset += step)
        {
            yield return offset;
        }

        foreach (var (virtualOffset, _) in list)
        {
            var start = virtualOffset * unit;

            foreach (var o in new[] { start, start + 1, start == 0 ? 0 : start - 1 })
            {
                yield return o;
            }
        }
    }

    [Fact]
    public void EdgeLists_IndexFindsWhatTheLinearSearchFinds()
    {
        (ulong, ulong)[][] lists =
        [
            [],
            [(0, 1)],
            [(3, 1)],
            [(0, 1), (4, 1)], // a gap
            [(0, 1), (1, 1), (2, 1)], // adjacent
            [(0, 5)], // one extent over several slabs
            [(2, 3), (2, 3)], // duplicates: the first wins
            [(0, 0), (0, 1)], // an empty extent holds nothing
            [(1, 1), (0, 4)], // a later, longer extent around an earlier one
            [(0, 4), (1, 1)], // an earlier, longer extent hides a later one
            [(4, 2), (0, 1), (2, 1)], // not in offset order
            [(0, 3), (1, 3), (2, 3), (3, 3)] // a staircase of overlaps
        ];

        foreach (var list in lists)
        {
            // unit 4, allocation 4 (one unit per slab per column), slab size 4 × D for D = 1, 2, 3.
            foreach (var data in new ulong[] { 1, 2, 3 })
            {
                AssertSame(list, 4, 4 * data, 4, Offsets(list, 4, 4 * data, 1));
            }

            // An allocation larger and smaller than a unit (tier geometries), the slab size still the space's.
            AssertSame(list, 4, 8, 6, Offsets(list, 4, 8, 1));
            AssertSame(list, 4, 8, 3, Offsets(list, 4, 8, 1));
            AssertSame(list, 4, 4, 16, Offsets(list, 4, 4, 1));
        }
    }

    [Fact]
    public void RandomLists_IndexFindsWhatTheLinearSearchFinds()
    {
        var random = new Random(20261212);

        for (var round = 0; round < 400; round++)
        {
            var count = random.Next(0, 24);
            var list = new (ulong, ulong)[count];

            for (var i = 0; i < count; i++)
            {
                list[i] = ((ulong)random.Next(0, 40), (ulong)random.Next(0, 6));
            }

            var unit = (ulong)random.Next(1, 5);
            var allocation = (ulong)random.Next(1, 9);
            var slabSize = (allocation * (ulong)random.Next(1, 4)) + (ulong)(random.Next(0, 3) == 0 ? random.Next(0, 3) : 0);
            AssertSame(list, unit, slabSize, allocation, Offsets(list, unit, slabSize, 1));
        }
    }

    [Fact]
    public void OverflowingOrZeroSizes_AreLeftToTheLinearSearch()
    {
        Assert.True(ExtentIndex.Build([(ulong.MaxValue, 1)], 2, 4, 4).Linear);
        Assert.True(ExtentIndex.Build([(0, 1), (1, ulong.MaxValue / 2)], 4, 4, 4).Linear);
        Assert.True(ExtentIndex.Build([(0, 1)], 4, 0, 4).Linear);

        // An extent reaching past 2^64 in slab terms still indexes; its range ends at the last offset.
        var index = ExtentIndex.Build([(1, ulong.MaxValue / 8)], 4, 8, 1);
        Assert.False(index.Linear);
        Assert.True(index.TryFind(ulong.MaxValue, out var item) && item == 0);
        Assert.False(index.TryFind(3, out _));
    }

    /// <summary>Looks up 10,000 slabs in an index of <paramref name="count" /> one-slab extents in reverse order; the number found at the right list position.</summary>
    private static int CountFound(ExtentIndex index, int count)
    {
        var found = 0;

        for (var i = 0; i < 10_000; i++)
        {
            if (index.TryFind((ulong)(i % count) * (256ul << 20), out var item) && item == count - 1 - (i % count))
            {
                found++;
            }
        }

        return found;
    }

    [Fact]
    public void Lookup_AllocatesNothingAtAnyExtentCount()
    {
        foreach (var count in new[] { 1 << 6, 1 << 16 })
        {
            // A thin column copy: one extent per slab, in reverse order.
            var list = Enumerable.Range(0, count).Select(i => ((ulong)(count - 1 - i), 1ul)).ToArray();
            var index = ExtentIndex.Build(list, 256ul << 20, 256ul << 20, 256ul << 20);
            Assert.Equal(10_000, CountFound(index, count));

#if NETCOREAPP
            // .NET Framework has no per-thread allocation counter; the lookups are still checked there.
            // A collection started by a test on another thread can move this thread's counter by part of its allocation buffer,
            // so one attempt has to read exactly 0. A lookup that allocates moves the counter in every attempt.
            var allocated = long.MaxValue;

            for (var attempt = 0; attempt < 20 && allocated != 0; attempt++)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                var found = CountFound(index, count);
                allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.Equal(10_000, found);
            }

            Assert.Equal(0, allocated);
#endif
            Assert.Equal(count, index.SegmentCount);
        }
    }
}

/// <summary>
///     A discovery scope (<see cref="StorageSpacesPool.ShareDiscovery" />) makes the volume manager's scan, <see cref="StorageSpacesPool.Discover" />
///     and <see cref="StorageSpacesPool.OpenAll" /> of the same disks open the pools once; other disk sets, and the same disks after the scope is
///     disposed, open them as before.
/// </summary>
public partial class SpacesDiscoveryScopeTest
{
    private static VirtualDisk BlankDisk() => new Disk(new MemoryStream(new byte[1 << 20]), Ownership.Dispose);

    [Fact]
    public void Scope_SearchesItsDisksOnce()
    {
        SpacesTestSupport.Register();
        using var first = BlankDisk();
        using var second = BlankDisk();
        VirtualDisk[] disks = [first, second];
        var manager = new VolumeManager();

        foreach (var disk in disks)
        {
            manager.AddDisk(disk);
        }

        using var scope = StorageSpacesPool.ShareDiscovery(disks);
        Assert.Equal(0, scope.DiscoveryCount);
        manager.GetLogicalVolumes();
        // The volume factory's scan went through the scope.
        Assert.Equal(1, scope.DiscoveryCount);
        Assert.Empty(StorageSpacesPool.Discover(disks));
        Assert.Empty(StorageSpacesPool.OpenAll(disks));
        Assert.Equal(1, scope.DiscoveryCount);

        // Another order is another set: not shared.
        Assert.Empty(StorageSpacesPool.Discover([second, first]));
        Assert.Equal(1, scope.DiscoveryCount);

        scope.Dispose();
        Assert.Empty(StorageSpacesPool.Discover(disks));
        Assert.Equal(1, scope.DiscoveryCount);
    }

    [Fact]
    public void LaterScope_ReplacesEarlierAndDisposingTheEarlierKeepsIt()
    {
        using var disk = BlankDisk();
        var earlier = StorageSpacesPool.ShareDiscovery([disk]);
        using var later = StorageSpacesPool.ShareDiscovery([disk]);
        earlier.Dispose();
        StorageSpacesPool.Discover([disk]);
        Assert.Equal(0, earlier.DiscoveryCount);
        Assert.Equal(1, later.DiscoveryCount);
    }

    [Fact]
    public void EmptyScope_SharesNothing()
    {
        using var scope = StorageSpacesPool.ShareDiscovery([]);
        Assert.Empty(StorageSpacesPool.Discover([]));
        Assert.Equal(0, scope.DiscoveryCount);
    }
}