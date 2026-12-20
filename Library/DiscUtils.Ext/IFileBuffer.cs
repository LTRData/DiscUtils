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

internal interface IFileBuffer : IBuffer
{
    /// <summary>
    /// Check whether logical block zero of a nonempty file is mapped and initialized.
    /// Read only the required mapping metadata, never the block contents.
    /// </summary>
    bool HasInitializedFirstBlock();

    /// <summary>
    /// Walk complete logical filesystem blocks from <paramref name="first"/> to EOF.
    /// Each initialized result fills <paramref name="destination"/> with one block,
    /// valid until the next iteration. Gaps and unwritten allocations report their
    /// positive length in blocks and leave the destination untouched. PhysicalBlock
    /// identifies the first filesystem block of either kind of mapped run and is null for a hole.
    /// </summary>
    IEnumerable<(LogicalBlockState State, long Count, long? PhysicalBlock)> ReadLogicalBlocks(long first, Memory<byte> destination);

    IEnumerable<StreamExtent> EnumerateAllocationExtents();

    IEnumerable<Range<long, long>> EnumerateAllocationClusters();
}
