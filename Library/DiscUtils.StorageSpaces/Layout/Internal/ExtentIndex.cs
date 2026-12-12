namespace DiscUtils.StorageSpaces.Layout.Internal;

/// <summary>
///     The extents of one column copy indexed by the slab starts each holds, for <see cref="SpaceMap.TryGetExtent" />. An extent at
///     <c>start = VirtualOffset × unit</c> with <c>length = Length × unit</c> holds the slab at <c>s</c> when <c>s ≥ start</c> and
///     <c>(s − start) / slabSize × allocationSize &lt; length</c>, that is for <c>s</c> in <c>[start, start + ⌈length / allocationSize⌉ × slabSize)</c>.
///     Where ranges overlap, the extent first in list order wins, as in the linear search. Built once; a lookup is a binary search and
///     allocates nothing.
/// </summary>
/// <remarks>
///     <para>
///         A list in which some <c>VirtualOffset × unit</c> or <c>Length × unit</c> does not fit 64 bits, or whose slab size is 0, is not
///         indexed (<see cref="Linear" />): the linear search throws on it when a lookup reaches it, and keeping that search keeps the same exception at the same lookup.
///     </para>
///     <para>
///         One difference remains: the linear search computes <c>(s − start) / slabSize × allocationSize</c> with overflow checks for every
///         extent before the one that holds <c>s</c>, so it throws when that product overflows (a tier allocation size larger than the space's slab
///         size and <c>s</c> near 2^64). Such an extent does not hold <c>s</c>; the index passes over it.
///     </para>
/// </remarks>
internal sealed class ExtentIndex
{
    private readonly Segment[] _segments;

    private ExtentIndex(Segment[] segments, bool linear)
    {
        _segments = segments;
        Linear = linear;
    }

    /// <summary>The list is not indexed: <see cref="SpaceMap.TryGetExtent" /> searches it linearly.</summary>
    public bool Linear { get; }

    /// <summary>The number of disjoint ranges (adjacent ranges of one extent merged).</summary>
    public int SegmentCount => _segments.Length;

    /// <summary>Indexes extents given as (VirtualOffset, Length) in units, in list order.</summary>
    public static ExtentIndex Build(ReadOnlySpan<(ulong VirtualOffset, ulong Length)> extents, ulong unit, ulong slabSize, ulong allocationSize)
    {
        // A damaged record can give a slab size of 0: the linear search then fails at its division, as before.
        if (slabSize == 0 || allocationSize == 0)
        {
            return new ExtentIndex([], true);
        }

        var ranges = new Segment[extents.Length];
        var count = 0;

        for (var i = 0; i < extents.Length; i++)
        {
            if (!TryMultiply(extents[i].VirtualOffset, unit, out var start) || !TryMultiply(extents[i].Length, unit, out var length))
            {
                return new ExtentIndex([], true);
            }

            if (length == 0)
            {
                continue;
            }

            // The slab starts s with (s - start) / slabSize < ceil(length / allocationSize): s - start < slabs × slabSize.
            var slabs = ((length - 1) / allocationSize) + 1;
            var last = !TryMultiply(slabs, slabSize, out var span) || span - 1 > ulong.MaxValue - start ? ulong.MaxValue : start + (span - 1);
            ranges[count++] = new Segment(start, last, i);
        }

        Array.Sort(ranges, 0, count, SegmentOrder.Instance);
        return new ExtentIndex(Disjoint(ranges.AsSpan(0, count)), false);
    }

    /// <summary>The list position of the extent that holds the slab at <paramref name="slabStart" />; false when none does.</summary>
    public bool TryFind(ulong slabStart, out int item)
    {
        var low = 0;
        var high = _segments.Length - 1;

        // The last segment that starts at or before the slab.
        while (low <= high)
        {
            var middle = low + ((high - low) >> 1);

            if (_segments[middle].First <= slabStart)
            {
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        if (high >= 0 && slabStart <= _segments[high].Last)
        {
            item = _segments[high].Item;
            return true;
        }

        item = -1;
        return false;
    }

    private static bool TryMultiply(ulong a, ulong b, out ulong product)
    {
        if (a != 0 && b > ulong.MaxValue / a)
        {
            product = 0;
            return false;
        }

        product = a * b;
        return true;
    }

    /// <summary>Disjoint ranges from ranges sorted by start: each offset goes to the covering range first in list order.</summary>
    private static Segment[] Disjoint(ReadOnlySpan<Segment> sorted)
    {
        var overlapping = false;

        for (var i = 1; i < sorted.Length && !overlapping; i++)
        {
            overlapping = sorted[i].First <= sorted[i - 1].Last;
        }

        if (!overlapping)
        {
            return Merge(sorted);
        }

        // A sweep over the range boundaries: the active ranges by list position (the smallest wins), and by last offset to retire them.
        var result = new List<Segment>();
        var active = new SortedSet<int>();
        var ending = new SortedSet<(ulong Last, int Item)>();
        var next = 0;
        var position = sorted[0].First;

        while (true)
        {
            while (next < sorted.Length && sorted[next].First == position)
            {
                active.Add(sorted[next].Item);
                ending.Add((sorted[next].Last, sorted[next].Item));
                next++;
            }

            if (active.Count == 0)
            {
                if (next == sorted.Length)
                {
                    break;
                }

                position = sorted[next].First;
                continue;
            }

            // The current winner holds until the first active range ends or the next range starts (which is after position).
            var firstEnd = ending.Min.Last;
            var end = next < sorted.Length && sorted[next].First - 1 < firstEnd ? sorted[next].First - 1 : firstEnd;
            result.Add(new Segment(position, end, active.Min));

            while (ending.Count > 0 && ending.Min.Last == end)
            {
                active.Remove(ending.Min.Item);
                ending.Remove(ending.Min);
            }

            if (end == ulong.MaxValue)
            {
                break;
            }

            position = end + 1;
        }

        return Merge([.. result]);
    }

    /// <summary>Joins adjacent ranges of the same extent.</summary>
    private static Segment[] Merge(ReadOnlySpan<Segment> segments)
    {
        var merged = new List<Segment>(segments.Length);

        foreach (var segment in segments)
        {
            if (merged.Count > 0 && merged[^1].Item == segment.Item && merged[^1].Last != ulong.MaxValue && merged[^1].Last + 1 == segment.First)
            {
                merged[^1] = merged[^1] with { Last = segment.Last };
            }
            else
            {
                merged.Add(segment);
            }
        }

        return [.. merged];
    }

    /// <summary>The offsets <see cref="First" /> to <see cref="Last" /> (inclusive) are held by the extent at list position <see cref="Item" />.</summary>
    private readonly record struct Segment(ulong First, ulong Last, int Item);

    private sealed class SegmentOrder : IComparer<Segment>
    {
        public static readonly SegmentOrder Instance = new SegmentOrder();

        public int Compare(Segment x, Segment y)
        {
            var byStart = x.First.CompareTo(y.First);
            return byStart != 0 ? byStart : x.Item.CompareTo(y.Item);
        }
    }
}