using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Layout;
using DiscUtils.StorageSpaces.Layout.Internal;
using DiscUtils.Streams;
using LTRData.Extensions.Buffers;
using LTRData.Extensions.Compatibility;
#if !NET8_0_OR_GREATER
using DiscUtils.StorageSpaces.Compat;
#else
using System.Numerics;
#endif

namespace DiscUtils.StorageSpaces.Volumes.Internal;

/// <summary>
///     The allocated ranges and the health of a space, from its extents and the pool's drives alone (no data is read). A copy counts as
///     readable by the reader's own test (<see cref="SpaceStream.IsCopyReadable" />) when its whole column extent for the slab also lies inside
///     its drive's regions.
///     <list type="bullet">
///         <item>
///             A slab is allocated when any copy of any column has an extent there, readable or not; only a fully absent thin slab reads as zeros.
///         </item>
///         <item><see cref="LogicalVolumeStatus.Healthy" />: every copy of every allocated column of every slab is readable.</item>
///         <item>
///             <see cref="LogicalVolumeStatus.FailedRedundancy" />: some copy is not, but every column read can still be served: from another
///             copy, or (parity) by reconstruction, decided with the code's own plan (<see cref="ParityMath.TryPlan" />) for each row rotation.
///         </item>
///         <item><see cref="LogicalVolumeStatus.Failed" />: some data column of some slab has neither a readable copy nor a reconstruction.</item>
///     </list>
/// </summary>
internal static class SpaceHealth
{
    /// <summary>The status of a space, its allocated ranges (merged and clipped to its length) and why copies are not read.</summary>
    public static (LogicalVolumeStatus Status, StreamExtent[] Extents, StorageSpaceCopyFaults Faults) Analyse(StoragePool pool, SpaceStream stream)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(stream);
        var layout = stream.Layout;
        var length = (ulong)stream.Length;
        var slabSize = layout.SlabSize;

        if (slabSize == 0)
        {
            throw new InvalidDataException($"Space {stream.Record.Layout.Name} has a slab size of 0.");
        }

        // The same codes SpaceStream reconstructs with.
        var reconstructor = new StripeReconstructor(layout, pool.Pool.Layout.LogicalSectorSize);
        var status = LogicalVolumeStatus.Healthy;
        var faults = StorageSpaceCopyFaults.None;
        var allocated = new List<ulong>();

        foreach (var slab in CandidateSlabs(layout, length))
        {
            var geometry = layout.GeometryAt(slab);
            var any = false;
            var anyUnreadable = false;

            // One bit per column, for the parity plan only: a parity geometry has at most 32 columns (StripeCode), a simple or mirror
            // one up to 128, which the masks cannot hold and the plan does not need.
            var parity = geometry.Resiliency == ResiliencyType.Parity;
            uint unreadable = 0;
            var missingColumn = false;

            for (uint column = 0; column < geometry.Columns; column++)
            {
                var hasExtent = false;
                uint readable = 0;

                var copyWithoutExtent = false;

                for (uint copy = 0; copy < geometry.Copies; copy++)
                {
                    if (!layout.TryGetExtent(column, copy, slab, out var extent, out var offsetInExtent))
                    {
                        copyWithoutExtent = true;
                        continue;
                    }

                    hasExtent = true;

                    if (!stream.IsCopyReadable(extent, column, copy, slab, out var drive))
                    {
                        faults |= stream.CopyFaults(extent, column, copy, slab);
                    }
                    else if (!Translates(drive, checked((extent.Layout.PhysicalOffset * layout.ExtentUnit) + offsetInExtent), geometry.AllocationSize))
                    {
                        faults |= StorageSpaceCopyFaults.OutsideDriveRegions;
                    }
                    else
                    {
                        readable++;
                    }
                }

                any |= hasExtent;
                missingColumn |= !hasExtent;
                if (hasExtent && copyWithoutExtent)
                {
                    faults |= StorageSpaceCopyFaults.CopyWithoutExtent;
                }

                if (hasExtent && readable < geometry.Copies)
                {
                    status = Worse(status, LogicalVolumeStatus.FailedRedundancy);
                }

                if (readable == 0)
                {
                    anyUnreadable = true;

                    if (parity)
                    {
                        unreadable |= 1u << (int)column;
                    }
                }
            }

            if (!any)
            {
                continue;
            }

            allocated.Add(slab);
            if (missingColumn)
            {
                faults |= StorageSpaceCopyFaults.MissingAllocation;
                status = Worse(status, LogicalVolumeStatus.FailedRedundancy);
            }

            // Only parity rebuilds a column that has no readable copy.
            if (anyUnreadable && !(parity && Recoverable(reconstructor, slab, unreadable)))
            {
                status = LogicalVolumeStatus.Failed;
            }
        }

        var extents = Merge(allocated, slabSize, length);
        // A completely missing fixed slab never appeared in CandidateSlabs. Check coverage without
        // walking the unallocated address range of a potentially very large space.
        if (layout.Space.Layout.ProvisioningType != ProvisioningType.Thin && length != 0
            && (extents.Length != 1 || extents[0].Length != stream.Length))
        {
            faults |= StorageSpaceCopyFaults.MissingAllocation;
            status = LogicalVolumeStatus.Failed;
        }

        return (status, extents, faults);
    }

    /// <summary>The worse of two statuses.</summary>
    public static LogicalVolumeStatus Worse(LogicalVolumeStatus a, LogicalVolumeStatus b) => (LogicalVolumeStatus)Math.Max((int)a, (int)b);

    /// <summary>
    ///     Whether every unreadable data column of a parity slab can be rebuilt (<c>SpaceStream.ReadColumn</c> reconstructs only parity slabs).
    /// </summary>
    private static bool Recoverable(StripeReconstructor reconstructor, ulong slab, uint unreadable)
    {
        if (!reconstructor.TryGetCode(slab, out var code))
        {
            return false;
        }

        // The logical order of the physical columns repeats every N rows when parity rotates.
        ulong rows = code.Rotated ? code.Columns : 1u;

        for (ulong row = 0; row < rows; row++)
        {
            uint unavailable = 0;
            uint needed = 0;

            for (uint physical = 0; physical < code.Columns; physical++)
            {
                var logical = code.LogicalColumn(row, physical);

                if ((unreadable & (1u << (int)physical)) == 0)
                {
                    continue;
                }

                unavailable |= 1u << (int)logical;
                if (logical < code.DataColumns)
                {
                    needed |= 1u << (int)logical;
                }
            }

            // Each read rebuilds one column, as SpaceStream does.
            for (var pending = needed; pending != 0; pending &= pending - 1)
            {
                var column = 1u << BitOperations.TrailingZeroCount(pending);

                if (!code.Parity.TryPlan(column, unavailable & ~column, out _, out _))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>Whether a range of a drive's data area lies inside its regions (<c>TryReadDataArea</c> without the reads).</summary>
    private static bool Translates(PoolDrive drive, ulong dataOffset, ulong length)
    {
        while (length > 0)
        {
            if (!drive.TryTranslate(dataOffset, out _, out var contiguous))
            {
                return false;
            }

            var step = Math.Min(length, contiguous);
            dataOffset = checked(dataOffset + step);
            length -= step;
        }

        return true;
    }

    /// <summary>
    ///     The slabs any extent of the space can hold, ascending and below <paramref name="length" />: walking the extents rather than every slab
    ///     keeps a thin space cheap. Each candidate is then checked with the slab's own geometry (<see cref="SpaceMap.TryGetExtent" />).
    /// </summary>
    private static ulong[] CandidateSlabs(SpaceMap layout, ulong length)
    {
        // Extent and space sizes are stored values: bound the work and memory a damaged record can claim (2^24 slabs is 4 PiB at the
        // usual 256 MiB slab).
        const int MaxSlabs = 1 << 24;

        var slabSize = layout.SlabSize;
        var slabs = new HashSet<ulong>();

        foreach (var geometry in layout.TierRegions.Select(r => r.Geometry).Prepend(layout.Base).Distinct())
        {
            if (geometry.AllocationSize == 0)
            {
                continue;
            }

            for (uint column = 0; column < geometry.Columns; column++)
            for (uint copy = 0; copy < geometry.Copies; copy++)
            {
                if (!geometry.TryGetExtents(column, copy, out var extents))
                {
                    continue;
                }

                foreach (var extent in extents)
                {
                    // As SpaceMap.TryGetExtent: the extent holds slab s when s >= start and (s - start) / slab size * allocation size < its length.
                    var start = checked(extent.Layout.VirtualOffset * layout.ExtentUnit);

                    if (start >= length)
                    {
                        continue;
                    }

                    var first = start % slabSize == 0 ? start : checked(start - (start % slabSize) + slabSize);
                    var extentLength = checked(extent.Layout.Length * layout.ExtentUnit);
                    var count = (extentLength + geometry.AllocationSize - 1) / geometry.AllocationSize;

                    for (var slab = first; slab < length && (slab - start) / slabSize < count; slab = checked(slab + slabSize))
                    {
                        if (slabs.Add(slab) && slabs.Count > MaxSlabs)
                        {
                            throw new InvalidDataException($"Space {layout.Space.Layout.Name} claims more than {MaxSlabs} allocated slabs.");
                        }
                    }
                }
            }
        }

        ulong[] sorted = [.. slabs];
        Array.Sort(sorted);
        return sorted;
    }

    private static StreamExtent[] Merge(List<ulong> slabs, ulong slabSize, ulong length)
    {
        var extents = new List<StreamExtent>();
        var i = 0;

        while (i < slabs.Count)
        {
            var start = slabs[i];
            var end = Math.Min(checked(start + slabSize), length);
            i++;

            while (i < slabs.Count && slabs[i] == end)
            {
                end = Math.Min(checked(slabs[i] + slabSize), length);
                i++;
            }

            extents.Add(new StreamExtent((long)start, (long)(end - start)));
        }

        return [.. extents];
    }
}