using DiscUtils.Streams;
using System;
using System.Collections.Generic;

namespace DiscUtils.Ext;

internal enum LogicalBlockState
{
    Initialized,
    Unmapped,
    Unwritten
}

/// <summary>Half-open byte range clipped to the file before rounding to mapping blocks.</summary>
internal readonly struct LogicalFileRange
{
    internal LogicalFileRange(long start, long count, long length)
    {
        Start = Math.Max(0, start);
        // A negative start can safely be added to a positive count. Otherwise
        // bound the count first so a request through long.MaxValue cannot wrap.
        End = count <= 0 || start >= length ? Start
            : start < 0 ? Math.Min(length, start + count)
            : start + Math.Min(count, length - start);
    }

    internal long Start { get; }
    internal long End { get; }

    /// <summary>Clip a validated mapping known to overlap this request.</summary>
    internal StreamExtent Clip(long offset, long length)
    {
        var first = Math.Max(Start, offset);
        return new StreamExtent(first, Math.Min(End, offset + length) - first);
    }
}

internal interface IFileBuffer : IBuffer
{
    /// <summary>
    /// Return the physical block for logical block zero, or null for a hole or unwritten extent.
    /// Read only the required mapping metadata, never the block contents.
    /// </summary>
    long? GetInitializedFirstBlock();

    /// <summary>
    /// Walk complete logical filesystem blocks from <paramref name="first"/> to EOF.
    /// With <paramref name="includePartial"/>, also fill the last partial block including slack.
    /// Each initialized result fills <paramref name="destination"/> with one block,
    /// valid until the next iteration. Gaps and unwritten allocations report their
    /// positive length in blocks and leave the destination untouched. PhysicalBlock
    /// identifies the first filesystem block of either kind of mapped run and is null for a hole.
    /// </summary>
    IEnumerable<(LogicalBlockState State, long Count, long? PhysicalBlock)> ReadLogicalBlocks(long first, Memory<byte> destination,
        bool includePartial = false);

    IEnumerable<StreamExtent> EnumerateAllocationExtents();

    IEnumerable<Range<long, long>> EnumerateAllocationClusters();
}
