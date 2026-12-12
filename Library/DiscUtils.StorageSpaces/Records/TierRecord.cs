using System.Diagnostics.CodeAnalysis;
using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Records.Internal;
using DiscUtils.StorageSpaces.Store;
#if !NET8_0_OR_GREATER
using DiscUtils.StorageSpaces.Compat;
#endif

namespace DiscUtils.StorageSpaces.Records;

/// <summary>
///     A storage tier (record type 6, versions 1–5). <see cref="Layout" /> holds the fields as the version stores them; the static rules
///     give the values Windows' copy of the record holds after Windows' defaults for a new record, its decoder's fix-ups and the step that
///     attaches a space's tiers.
/// </summary>
internal sealed class TierRecord : DecodedRecord
{
    private TierRecord(StoreRecord record, uint recordId, TierLayout layout) : base(record, recordId)
    {
        Layout = layout;
    }

    /// <summary>The fields as this record's version stores them.</summary>
    public TierLayout Layout { get; }

    /// <summary>The usage: Data (Windows' default, 1) in version 1.</summary>
    public static TierUsage Usage(TierLayout tier) =>
        tier switch
        {
            TierLayoutV1 => TierUsage.Data,
            ITierLayoutSinceV2 v => v.Usage
        };

    /// <summary>
    ///     The record id of the owning space. Version 1 stores the space's virtual disk GUID instead, and Windows, when it attaches a space's
    ///     tiers, takes the id of the space with that GUID (Windows fails the load when none has it); a null GUID means no space, and the
    ///     tier then takes the pool's default provisioning and the template of the pool's default resiliency. False when the tier has no space in
    ///     <paramref name="spaces" />.
    /// </summary>
    public static bool TryGetSpaceId(TierLayout tier, IEnumerable<SpaceRecord> spaces, out uint spaceId)
    {
        var id = tier switch
        {
            TierLayoutV1 v when v.SpaceVirtualDiskId == Guid.Empty => null,
            TierLayoutV1 v => spaces.FirstOrDefault(s => s.Layout.VirtualDiskId == v.SpaceVirtualDiskId)?.RecordId,
            ITierLayoutSinceV2 v => v.SpaceId
        };

        spaceId = id ?? 0;
        return id.HasValue;
    }

    /// <summary>The nested fault domain: none (Windows' default) before version 5; Windows then sets it when it loads the pool.</summary>
    public static FaultDomainType NestedFaultDomainType(TierLayout tier) => tier switch
    {
        ITierLayoutV1To4 => 0,
        TierLayoutV5 v => v.NestedFaultDomainType
    };

    /// <summary>The scope type: before version 3 Windows' decoder sets PhysicalDisk (1) when the record has a scope, else it stays 0.</summary>
    public static FaultDomainType ScopeType(TierLayout tier) => tier switch
    {
        TierLayoutV1 => FaultDomainType.None,
        TierLayoutV2 v => v.ScopeCount != 0 ? FaultDomainType.PhysicalDisk : FaultDomainType.None,
        ITierLayoutSinceV3 v => v.ScopeType
    };

    /// <summary>Decodes a tier record: the version's table, the scope GUIDs, then the regions (the order Windows' decoder reads them); any flag bit is rejected.</summary>
    public static bool TryCreate(StoreRecord record, [NotNullWhen(true)] out TierRecord? tier)
    {
        tier = null;

        if (record.Type != RecordType.Tier || !RecordImage.TryCreate(record.Body, RecordFieldTables.Tier(record.Version), out var image, out var id)
                                           || image.U16(0x40) != 0 || !image.TryDecodeGuids(image.U32(0x90), out var scope))
        {
            return false;
        }

        // Each region entry is 16 bytes on the wire at least; a count the rest of the body cannot hold is rejected before allocating.
        var regionCount = image.U32(0x88);

        if (!image.FitsEntries(regionCount, 16))
        {
            return false;
        }

        var regions = new TierRegion[regionCount];
        Span<byte> entry = stackalloc byte[16];

        for (var i = 0; i < regions.Length; i++)
        {
            if (!image.TryDecode(RecordFieldTables.TierRegion, entry))
            {
                return false;
            }

            regions[i] = new TierRegion(BitConverter.ToUInt64(entry), BitConverter.ToUInt64(entry[8..]));
        }

        if (!image.IsComplete)
        {
            return false;
        }

        tier = new TierRecord(record, id, RecordLayouts.Tier(record.Version, image, scope, regions));
        return true;
    }
}