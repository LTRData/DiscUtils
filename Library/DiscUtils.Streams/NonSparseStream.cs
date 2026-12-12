using LTRData.Extensions.Buffers;
using System;
using System.Collections.Generic;

namespace DiscUtils.Streams;

/// <summary>Reports the full logical length as data, including bytes whose value is zero.</summary>
/// <remarks>
/// Requires a meaningful nonnegative length but does not require seeking or imply physical allocation.
/// The default getter captures <see cref="System.IO.Stream.Length"/> once per access, including a zero-length extent
/// for an empty stream. Later changes and disposal do not affect a captured sequence.
/// A new query has the same lifetime restrictions as <see cref="System.IO.Stream.Length"/>. Override memory-based
/// asynchronous methods when the backing store supports asynchronous I/O.
/// </remarks>
public abstract class NonSparseStream : SparseStream
{
    /// <inheritdoc/>
    public override IEnumerable<StreamExtent> Extents
        => SingleValueEnumerable.Get(new StreamExtent(0, Length));

    /// <inheritdoc/>
    public override IEnumerable<StreamExtent> GetExtentsInRange(long start, long count)
    {
        var extents = Extents;
        // Preserve derived mappings and the shared intersection behavior for unusual ranges.
        if (extents is not SingleValueEnumerable<StreamExtent> single
            || single.Value.Start != 0 || single.Value.Length < 0
            || start < 0 || count < 0 || count > long.MaxValue - start)
        {
            return StreamExtent.Intersect(extents, new StreamExtent(start, count));
        }

        var length = Math.Min(count, single.Value.Length - start);
        return length > 0
            ? SingleValueEnumerable.Get(new StreamExtent(start, length))
            : Array.Empty<StreamExtent>();
    }
}
