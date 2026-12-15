using System.Diagnostics.CodeAnalysis;
using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Layout.Internal;
using DiscUtils.StorageSpaces.Records;
using LTRData.Extensions.Buffers;
using LTRData.Extensions.Compatibility;

namespace DiscUtils.StorageSpaces.Layout;

/// <summary>
///     Where a space's bytes are, as Windows' striping layer maps them: slabs of <see cref="SlabSize" /> virtual bytes, each held
///     by one extent per column copy; inside a slab the columns are striped by the interleave (the same mapping of a virtual offset to a
///     column for the mirror and the parity layout).
///     <para>
///         Tiered spaces (as Windows sets up the striping layer of a tiered space): a slab inside a region of a TIER record of the
///         space uses that tier's resiliency, columns, interleave and allocation size, and the extents the tier owns (flag
///         <see cref="ExtentFlags.Tiered" />); other slabs use the space's own. The slab size stays space-wide.
///     </para>
/// </summary>
internal sealed class SpaceMap
{
    /// <summary>The most data copies Windows accepts of a space or tier.</summary>
    internal const uint MaxCopies = 8;

    /// <summary>The most columns Windows accepts of a simple or mirror space or tier (parity is bounded further by <see cref="StripeCode" />).</summary>
    internal const uint MaxColumns = 128;

    private readonly Dictionary<(SlabGeometry Geometry, uint Column, uint Copy), (List<ExtentRecord> List, ExtentIndex Index)> _indexes = [];
    private readonly List<(TierRegion Region, SlabGeometry Geometry)> _tierRegions = [];

    /// <summary>Builds the layout of an untiered space from the extents it owns.</summary>
    public SpaceMap(SpaceRecord space, PoolRecord pool, IEnumerable<ExtentRecord> extents) : this(space, pool, extents, []) { }

    /// <summary>Builds the layout of <paramref name="space" /> from its own extents and those of its tiers (scaled by the pool slab size).</summary>
    public SpaceMap(SpaceRecord space, PoolRecord pool, IEnumerable<ExtentRecord> extents, IEnumerable<TierRecord> tiers)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(extents);
        ArgumentNullException.ThrowIfNull(tiers);
        Space = space;
        ExtentUnit = PoolRecord.SlabSize(pool.Layout);
        var all = extents as IReadOnlyCollection<ExtentRecord> ?? [.. extents];
        var s = space.Layout;
        CheckGeometry($"Space {s.Name}", s.ResiliencyType, SpaceRecord.Columns(s), s.Copies);
        Base = new SlabGeometry(null, s.ResiliencyType, SpaceRecord.Columns(s), s.Copies, SpaceRecord.FaultTolerance(s), SpaceRecord.Groups(s), s.Interleave,
            SpaceRecord.AllocationSize(s), SpaceRecord.MaxFaultDomainType(s),
            all.Where(e => e.Layout.OwnerId == space.RecordId && !ExtentRecord.Flags(e.Layout).HasFlag(ExtentFlags.Tiered)));

        SlabSize = Base.AllocationSize * Base.DataColumns;

        foreach (var tier in tiers)
        {
            if (!TierRecord.TryGetSpaceId(tier.Layout, [space], out var spaceId) || spaceId != space.RecordId)
            {
                continue;
            }

            if (tier.Layout is ITierLayoutSinceV2 tierLayout)
            {
                CheckGeometry($"Tier {tier.RecordId} of space {s.Name}", tierLayout.ResiliencyType, tierLayout.Columns, tierLayout.Copies);
            }

            var tierExtents = all.Where(e => e.Layout.OwnerId == tier.RecordId && ExtentRecord.Flags(e.Layout).HasFlag(ExtentFlags.Tiered));
            var geometry = tier.Layout switch
            {
                // A version 1 tier stores no geometry: when Windows attaches a space's tiers (Windows Server 2028 preview, build 29706),
                // it gives a tier with a space the space's provisioning and resiliency (a tier without one takes a pool template, but belongs to no space).
                TierLayoutV1 => new SlabGeometry(tier, Base.Resiliency, Base.Columns, Base.Copies, Base.FaultTolerance, Base.Groups, Base.Interleave, Base.AllocationSize,
                    SpaceRecord.MaxFaultDomainType(s), tierExtents),
                ITierLayoutSinceV2 t => new SlabGeometry(tier, t.ResiliencyType, t.Columns, t.Copies, t.FaultTolerance, t.Groups, t.Interleave, t.AllocationSize, t.MaxFaultDomainType, tierExtents),
                _ => throw new NotSupportedException($"Unsupported tier layout: {tier.Layout.GetType().Name}")
            };

            foreach (var region in tier.Layout.Regions)
            {
                _tierRegions.Add((region, geometry));
            }
        }

        // A thin space has an extent per slab and column copy: index each list once, so a lookup is not a scan of the list.
        foreach (var geometry in _tierRegions.Select(r => r.Geometry).Prepend(Base).Distinct())
        foreach (var list in geometry.ExtentLists)
        {
            var values = new (ulong, ulong)[list.Value.Count];

            for (var i = 0; i < values.Length; i++)
            {
                values[i] = (list.Value[i].Layout.VirtualOffset, list.Value[i].Layout.Length);
            }

            _indexes[(geometry, list.Key.Column, list.Key.Copy)] = (list.Value, ExtentIndex.Build(values, ExtentUnit, SlabSize, geometry.AllocationSize));
        }
    }

    /// <summary>The space.</summary>
    public SpaceRecord Space { get; }

    /// <summary>The space's own geometry (used by slabs outside every tier region).</summary>
    public SlabGeometry Base { get; }

    /// <summary>The tier geometries by region.</summary>
    public IEnumerable<(TierRegion Region, SlabGeometry Geometry)> TierRegions => _tierRegions;

    /// <summary>Columns (N) of the space's own geometry.</summary>
    public uint Columns => Base.Columns;

    /// <summary>Data copies of the space's own geometry.</summary>
    public uint Copies => Base.Copies;

    /// <summary>Data columns (D) of the space's own geometry.</summary>
    public uint DataColumns => Base.DataColumns;

    /// <summary>Bytes per column per slab of the space's own geometry (the space record's allocation size).</summary>
    public ulong AllocationSize => Base.AllocationSize;

    /// <summary>Virtual bytes per slab (allocation size × D, as Windows derives it for the space); a read never crosses a slab.</summary>
    public ulong SlabSize { get; }

    /// <summary>Interleave in bytes of the space's own geometry.</summary>
    public uint Interleave => Base.Interleave;

    /// <summary>log2 of the interleave of the space's own geometry.</summary>
    public int Shift => Base.Shift;

    /// <summary>Parity columns rotate per row in the space's own geometry.</summary>
    public bool Rotated => Base.Rotated;

    /// <summary>The scale of extent lengths and offsets (the pool slab size).</summary>
    public ulong ExtentUnit { get; }

    /// <summary>
    ///     Windows' load-time limits on a geometry, checked before any per-column or per-copy work: copies 1 to <see cref="MaxCopies" /> (simple: exactly 1),
    ///     columns 1 to <see cref="MaxColumns" />.
    /// </summary>
    /// <exception cref="InvalidDataException">A value is out of range; the message names the field and the value.</exception>
    internal static void CheckGeometry(string owner, ResiliencyType resiliency, uint columns, uint copies)
    {
        if (resiliency == ResiliencyType.Simple ? copies != 1 : copies is < 1 or > MaxCopies)
        {
            throw new InvalidDataException($"{owner} has a copy count of {copies} ({resiliency} allows {(resiliency == ResiliencyType.Simple ? "exactly 1" : $"1 to {MaxCopies}")}).");
        }

        if (columns is < 1 or > MaxColumns)
        {
            throw new InvalidDataException($"{owner} has a column count of {columns} (1 to {MaxColumns} are allowed).");
        }
    }

    /// <summary>Missing data is zero only when no column in the entire thin slab has an extent.</summary>
    public bool IsThinHole(ulong slabStart)
    {
        if (Space.Layout.ProvisioningType != ProvisioningType.Thin)
        {
            return false;
        }

        var geometry = GeometryAt(slabStart);
        for (uint column = 0; column < geometry.Columns; column++)
        {
            for (uint copy = 0; copy < geometry.Copies; copy++)
            {
                if (TryGetExtent(column, copy, slabStart, out _, out _))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>The geometry of the slab that starts at <paramref name="slabStart" />: its tier's when a tier region holds it.</summary>
    public SlabGeometry GeometryAt(ulong slabStart)
    {
        foreach (var (region, geometry) in _tierRegions)
        {
            if (slabStart >= region.Start && slabStart - region.Start < region.Length)
            {
                return geometry;
            }
        }

        return Base;
    }

    /// <summary>
    ///     Maps a virtual offset to (physical column, offset in the column's slab extent, bytes until the interleave unit ends, slab start).
    /// </summary>
    public (uint Column, ulong ColumnOffset, ulong Contiguous, ulong SlabStart) Map(ulong offset)
    {
        var slabStart = offset / SlabSize * SlabSize;
        var g = GeometryAt(slabStart);
        var slabRel = offset - slabStart;
        var u = slabRel >> g.Shift;
        var inner = slabRel & (g.Interleave - 1u);
        uint column;
        ulong row;

        if (g.Resiliency == ResiliencyType.Parity)
        {
            row = u / g.DataColumns;
            var logical = (uint)(u % g.DataColumns);
            column = g.Rotated ? (uint)((logical + (row * g.DataColumns)) % g.Columns) : logical;
        }
        else
        {
            column = (uint)(u % g.Columns);
            row = u / g.Columns;
        }

        return (column, (row << g.Shift) + inner, g.Interleave - inner, slabStart);
    }

    /// <summary>
    ///     The extent of a column copy that holds the slab starting at <paramref name="slabStart" />, and the column offset of the slab in it.
    /// </summary>
    /// <remarks>
    ///     The first extent of the column copy's list that holds the slab wins (<see cref="ExtentIndex" /> finds it without scanning the list).
    /// </remarks>
    public bool TryGetExtent(uint column, uint copy, ulong slabStart, [NotNullWhen(true)] out ExtentRecord? extent, out ulong offsetInExtent)
    {
        var g = GeometryAt(slabStart);

        if (_indexes.TryGetValue((g, column, copy), out var entry) && !entry.Index.Linear)
        {
            if (entry.Index.TryFind(slabStart, out var item))
            {
                extent = entry.List[item];
                offsetInExtent = (slabStart - checked(extent.Layout.VirtualOffset * ExtentUnit)) / SlabSize * g.AllocationSize;
                return true;
            }

            extent = null;
            offsetInExtent = 0;
            return false;
        }

        return TryGetExtentLinear(g, column, copy, slabStart, out extent, out offsetInExtent);
    }

    /// <summary>The first extent in list order that holds the slab, by a scan of the list (for lists <see cref="ExtentIndex" /> does not index).</summary>
    private bool TryGetExtentLinear(SlabGeometry g, uint column, uint copy, ulong slabStart, [NotNullWhen(true)] out ExtentRecord? extent, out ulong offsetInExtent)
    {
        if (g.TryGetExtents(column, copy, out var list))
        {
            foreach (var candidate in list)
            {
                var start = candidate.Layout.VirtualOffset * ExtentUnit;
                var length = candidate.Layout.Length * ExtentUnit;

                if (slabStart >= start)
                {
                    // Each slab takes the geometry's allocation size of every column extent.
                    var within = (slabStart - start) / SlabSize * g.AllocationSize;

                    if (within < length)
                    {
                        extent = candidate;
                        offsetInExtent = within;
                        return true;
                    }
                }
            }
        }

        extent = null;
        offsetInExtent = 0;
        return false;
    }
}