using System;
using System.Collections.Generic;
using System.Linq;
using DiscUtils.Streams;

namespace LibraryTests.StorageSpaces;

/// <summary>
///     The allocated ranges a space's stream reports (<see cref="SparseStream.Extents" />), against Windows' extent list and the manifest's
///     written ranges: on thin spaces they are the allocated slabs, never miss a written range, add up to Windows' <c>AllocatedSize</c>,
///     and everything outside them reads as zeros.
/// </summary>
public class SpacesExtentsTest
{
    [SpacesFact("win2025-thin")]
    public void ThinSpaces_ExtentsAreTheAllocatedSlabs()
    {
        using var fixture = SpacesFixture.Open("win2025-thin");
        var volumes = SpacesTestSupport.VolumesBySpace(fixture, SpacesTestSupport.Manager(fixture));

        foreach (var pair in volumes)
        {
            var space = pair.Key;
            Assert.Equal(1, space.ProvisioningType);
            using var stream = pair.Value.Open();
            var extents = Merge(stream.Extents.Select(e => (e.Start, e.Length)));

            // Windows' slabs: each virtual offset its extents list covers AllocationUnitSize of each data column.
            var slab = space.AllocationUnitSize * space.NumberOfColumns;
            var windows = Merge(space.Extents.Select(e => e.VirtualOffset).Distinct().Select(o => (o, slab)));
            Assert.Equal(windows, extents);
            Assert.Equal(space.AllocatedSize, extents.Sum(e => e.Length));
            Assert.All(extents, e => Assert.True(e.Start % slab == 0 && e.Length % slab == 0, $"{space.Name}: {e} is not slab-aligned."));

            foreach (var (offset, length) in space.WrittenRanges)
            {
                Assert.True(extents.Any(e => offset >= e.Start && offset + length <= e.Start + e.Length), $"{space.Name}: written range {offset}+{length} is outside the extents.");
            }

            // Outside the extents: zeros, including reads that cross into an extent.
            var gaps = Gaps(extents, space.Size).ToList();
            Assert.NotEmpty(gaps);
            var buffer = new byte[1 << 20];

            foreach (var (start, length) in gaps)
            {
                foreach (var at in new[] { start, start + (length / 2), start + length - (buffer.Length / 2) })
                {
                    var offset = Math.Min(Math.Max(0, at), space.Size - buffer.Length);
                    stream.Position = offset;
                    SpacesTestSupport.ReadExactly(stream, buffer, buffer.Length);
                    var mismatch = space.FirstMismatch(buffer, offset);
                    Assert.True(mismatch is null, mismatch);
                }
            }
        }
    }

    [SpacesFact("win2025-mirror2")]
    public void FixedSpace_IsOneWholeExtent()
    {
        using var fixture = SpacesFixture.Open("win2025-mirror2");
        var space = fixture.Spaces.Single();
        Assert.Equal(2, space.ProvisioningType);
        using var stream = SpacesTestSupport.VolumesBySpace(fixture, SpacesTestSupport.Manager(fixture))[space].Open();
        Assert.Equal([(0L, space.Size)], Merge(stream.Extents.Select(e => (e.Start, e.Length))));
    }

    private static List<(long Start, long Length)> Merge(IEnumerable<(long Start, long Length)> ranges)
    {
        var merged = new List<(long Start, long Length)>();

        foreach (var (start, length) in ranges.OrderBy(r => r.Start))
        {
            if (merged.Count > 0 && merged[merged.Count - 1].Start + merged[merged.Count - 1].Length >= start)
            {
                var last = merged[merged.Count - 1];
                merged[merged.Count - 1] = (last.Start, Math.Max(last.Start + last.Length, start + length) - last.Start);
            }
            else
            {
                merged.Add((start, length));
            }
        }

        return merged;
    }

    private static IEnumerable<(long Start, long Length)> Gaps(List<(long Start, long Length)> extents, long size)
    {
        long at = 0;

        foreach (var (start, length) in extents)
        {
            if (start > at)
            {
                yield return (at, start - at);
            }

            at = start + length;
        }

        if (at < size)
        {
            yield return (at, size - at);
        }
    }
}