using System.Diagnostics.CodeAnalysis;
using DiscUtils.StorageSpaces.Records;
using DiscUtils.Streams;
using LTRData.Extensions.Compatibility;

namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>
///     The dirty-region table (DRT) of a mirror space (child usage 6, or 3 for a legacy shared journal child): the slabs whose copies
///     may differ after an unclean shutdown. For a listed region Windows reads the lowest-index readable copy.
///     <para>
///         Loaded as Windows loads it when it opens the DRT: every mirror copy of the child is read at offset 0 and at child size − 0x2000;
///         the copy with the highest valid sequence wins (a later copy replaces only on a strictly higher sequence). A region index is the
///         slab offset &gt;&gt; log2(pool slab size), as Windows computes it when it adds a region.
///     </para>
/// </summary>
internal sealed class DirtyRegionTable
{
    private readonly HashSet<ulong> _regions;

    private DirtyRegionTable(DirtyRegionTableHeader header, int shift)
    {
        Header = header;
        Shift = shift;
        _regions = [.. header.Regions];
    }

    /// <summary>The copy that won.</summary>
    public DirtyRegionTableHeader Header { get; }

    /// <summary>The winning copy's sequence.</summary>
    public ulong Sequence => Header.Sequence;

    /// <summary>The region indices, as stored.</summary>
    public ReadOnlySpan<ulong> Regions => Header.Regions;

    /// <summary>log2 of the pool slab size: a region index is a slab offset shifted right by this.</summary>
    public int Shift { get; }

    /// <summary>Whether no region is listed (a clean mirror).</summary>
    public bool IsEmpty => _regions.Count == 0;

    /// <summary>Whether the slab starting at <paramref name="slabOffset" /> (a virtual offset of the parent space) is listed as dirty.</summary>
    public bool Contains(ulong slabOffset) => _regions.Contains(slabOffset >> Shift);

    /// <summary>Loads the table from a child space read through its first readable copy.</summary>
    /// <param name="child">The DRT child (usage 6, or 3).</param>
    /// <param name="pool">The pool record (its slab size scales the region indices).</param>
    /// <param name="logger">Logger.</param>
    /// <param name="table">The table.</param>
    public static bool TryLoad(SpaceStream child, PoolRecord pool, ILogger logger, [NotNullWhen(true)] out DirtyRegionTable? table)
    {
        ArgumentNullException.ThrowIfNull(child);
        return TryLoad([child], SpaceRecord.ProvisionedCapacity(child.Record.Layout), pool, logger, out table);
    }

    /// <summary>Loads the table from each mirror copy of the child, as Windows does.</summary>
    /// <param name="copies">One stream per mirror copy of the child (or a single stream over the first readable copy).</param>
    /// <param name="childSize">Bytes of the child (the child space's provisioned size): the second copy is at childSize − 0x2000.</param>
    /// <param name="pool">The pool record.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="table">The table.</param>
    public static bool TryLoad(IReadOnlyList<Stream> copies, ulong childSize, PoolRecord pool, ILogger logger, [NotNullWhen(true)] out DirtyRegionTable? table)
    {
        ArgumentNullException.ThrowIfNull(pool);
        return TryLoad(copies, childSize, PoolRecord.SlabSize(pool.Layout), logger, out table);
    }

    /// <summary>Loads the table from each mirror copy of the child, with the pool slab size given directly.</summary>
    /// <param name="copies">One stream per mirror copy of the child.</param>
    /// <param name="childSize">Bytes of the child.</param>
    /// <param name="slabSize">The pool slab size (from the pool record), a power of two.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="table">The table.</param>
    public static bool TryLoad(IReadOnlyList<Stream> copies, ulong childSize, ulong slabSize, ILogger logger, [NotNullWhen(true)] out DirtyRegionTable? table)
    {
        ArgumentNullException.ThrowIfNull(copies);
        ArgumentNullException.ThrowIfNull(logger);
        table = null;
        if (!MathUtilities.IsPowerOfTwo(slabSize))
        {
            return false;
        }

        DirtyRegionTableHeader? best = null;
        (int Copy, ulong Offset) from = default;
        var buffer = new byte[DirtyRegionTableHeader.CopySize];
        ulong[] offsets = childSize >= DirtyRegionTableHeader.CopySize ? [0, childSize - DirtyRegionTableHeader.CopySize] : [0];

        foreach (var offset in offsets)
        {
            for (var copy = 0; copy < copies.Count; copy++)
            {
                if (!JournalChildReader.TryRead(copies[copy], offset, buffer) || !DirtyRegionTableHeader.TryParse(buffer, out var header))
                {
                    OverlayLog.DrtCopyInvalid(logger, copy, offset);
                    continue;
                }

                if (best is null || header.Sequence > best.Sequence)
                {
                    best = header;
                    from = (copy, offset);
                }
            }
        }

        if (best is null)
        {
            OverlayLog.DrtMissing(logger);
            return false;
        }

        OverlayLog.DrtLoaded(logger, best.Sequence, best.Count, from.Copy, from.Offset);
        table = new DirtyRegionTable(best, MathUtilities.Log2(slabSize));
        return true;
    }
}