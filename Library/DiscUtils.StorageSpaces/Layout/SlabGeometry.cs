using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Records;
#if !NET8_0_OR_GREATER
using DiscUtils.StorageSpaces.Compat;
#else
using System.Numerics;
#endif
namespace DiscUtils.StorageSpaces.Layout;

/// <summary>The resiliency geometry of a run of slabs: the space's own, or a tier's (the tier record's resiliency fields).</summary>
internal sealed class SlabGeometry
{
    private readonly Dictionary<(uint Column, uint Copy), List<ExtentRecord>> _extents = [];

    internal SlabGeometry(TierRecord? tier, ResiliencyType resiliency, uint columns, uint copies, uint faultTolerance, uint groups, uint interleave, ulong allocationSize,
        FaultDomainType maxFaultDomain, IEnumerable<ExtentRecord> extents)
    {
        Tier = tier;
        Resiliency = resiliency;
        Columns = columns;
        Copies = copies;
        FaultTolerance = faultTolerance;
        Groups = Math.Max(groups, 1u);
        DataColumns = resiliency == ResiliencyType.Parity ? columns + 1 - Groups - faultTolerance : columns;
        Interleave = interleave == 0 ? 0x40000u : interleave;
        Shift = BitOperations.Log2(Interleave);
        AllocationSize = allocationSize == 0 ? PoolRecord.DefaultSlabSize : allocationSize;
        Rotated = resiliency == ResiliencyType.Parity && maxFaultDomain == FaultDomainType.PhysicalDisk;

        foreach (var extent in extents)
        {
            var key = extent.Layout switch
            {
                // EXTENT version 1 has no copy field: its column counts columns × copies, column-major (as the space record's column count before version 6).
                ExtentLayoutV1 v => (v.Column / Copies, v.Column % Copies),
                ExtentLayoutV2To6 v => (v.Column, v.Copy),
                _ => throw new NotSupportedException($"Unsupported extent layout: {extent.Layout.GetType().Name}")
            };

            if (!_extents.TryGetValue(key, out var list))
            {
                _extents[key] = list = [];
            }

            list.Add(extent);
        }
    }

    /// <summary>The tier, or null for the space's own geometry.</summary>
    public TierRecord? Tier { get; }

    /// <summary>Resiliency.</summary>
    public ResiliencyType Resiliency { get; }

    /// <summary>Columns (N).</summary>
    public uint Columns { get; }

    /// <summary>Data copies.</summary>
    public uint Copies { get; }

    /// <summary>Fault tolerance (parity columns per group).</summary>
    public uint FaultTolerance { get; }

    /// <summary>Parity groups (at least 1).</summary>
    public uint Groups { get; }

    /// <summary>Data columns (D): columns + 1 − groups − fault tolerance for parity, else the columns.</summary>
    public uint DataColumns { get; }

    /// <summary>Interleave in bytes.</summary>
    public uint Interleave { get; }

    /// <summary>log2 of the interleave.</summary>
    public int Shift { get; }

    /// <summary>Bytes per column per slab.</summary>
    public ulong AllocationSize { get; }

    /// <summary>Parity columns rotate per row (parity with a physical-disk maximum fault domain).</summary>
    public bool Rotated { get; }

    /// <summary>The extent lists by column copy, each in the order the extents were given.</summary>
    internal IEnumerable<KeyValuePair<(uint Column, uint Copy), List<ExtentRecord>>> ExtentLists => _extents;

    /// <summary>The extents of a column copy.</summary>
    public bool TryGetExtents(uint column, uint copy, out IReadOnlyList<ExtentRecord> extents)
    {
        var found = _extents.TryGetValue((column, copy), out var list);
        extents = list ?? (IReadOnlyList<ExtentRecord>)[];
        return found;
    }
}