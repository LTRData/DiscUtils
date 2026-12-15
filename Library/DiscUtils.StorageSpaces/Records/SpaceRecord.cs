using System.Diagnostics.CodeAnalysis;
using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Records.Internal;
using DiscUtils.StorageSpaces.Store;

namespace DiscUtils.StorageSpaces.Records;

/// <summary>
///     A space (record type 3, versions 1–18; 18 from Windows Server 2028 preview, build 29706): a virtual disk, the pool's config space, or
///     a child space (journal, dirty-region table, cache, ...) of a virtual disk. <see cref="Layout" /> holds the fields as the version
///     stores them; the static rules give the values Windows' copy of the record holds after Windows' defaults for a new record and its
///     decoder's per-version fix-ups.
/// </summary>
internal sealed class SpaceRecord : DecodedRecord
{
    private const ulong LegacyParityWriteCacheSize = 0x2000000;

    private SpaceRecord(StoreRecord record, uint recordId, SpaceLayout layout) : base(record, recordId)
    {
        Layout = layout;
    }

    /// <summary>The fields as this record's version stores them.</summary>
    public SpaceLayout Layout { get; }

    /// <summary>The display type for the disk and its whole-space volume.</summary>
    public string TypeAsString => $"Storage Spaces {Layout.ResiliencyType} space";

    /// <summary>Gets the capacity if a DiscUtils stream can represent it, including for a space that failed to open.</summary>
    public static bool TryGetLength(SpaceLayout space, out long length)
    {
        switch (space)
        {
            case ISpaceLayoutV1To10 legacy when legacy.ProvisionedCapacity <= long.MaxValue / PoolRecord.DefaultSlabSize:
                length = (long)(legacy.ProvisionedCapacity * PoolRecord.DefaultSlabSize);
                return true;
            case ISpaceLayoutSinceV11 current when current.ProvisionedCapacity <= long.MaxValue:
                length = (long)current.ProvisionedCapacity;
                return true;
            default:
                length = 0;
                return false;
        }
    }

    /// <summary>The provisioned capacity in bytes, stored in 256 MiB units before version 11.</summary>
    public static ulong ProvisionedCapacity(SpaceLayout space) => TryGetLength(space, out var length)
        ? (ulong)length
        : throw new InvalidDataException($"The capacity of space {space.Name} exceeds the supported stream length.");

    /// <summary>The bytes per column per slab: 256 MiB (Windows' default) in version 1.</summary>
    public static ulong AllocationSize(SpaceLayout space) => space switch
    {
        SpaceLayoutV1 => PoolRecord.DefaultSlabSize,
        ISpaceLayoutSinceV2 v => v.AllocationSize
    };

    /// <summary>The write cache size: before version 3 Windows' decoder sets 32 MiB for parity, else 0.</summary>
    public static ulong WriteCacheSize(SpaceLayout space) => space switch
    {
        ISpaceLayoutV1To2 => space.ResiliencyType == ResiliencyType.Parity ? LegacyParityWriteCacheSize : 0,
        ISpaceLayoutSinceV3 v => v.WriteCacheSize
    };

    /// <summary>The fault tolerance: before version 4 Windows' decoder derives it from the resiliency (simple 0, mirror copies - 1, parity 1).</summary>
    public static uint FaultTolerance(SpaceLayout space) => space switch
    {
        ISpaceLayoutV1To3 => space.ResiliencyType switch
        {
            ResiliencyType.Simple => 0,
            ResiliencyType.Mirror => space.Copies - 1,
            ResiliencyType.Parity => 1,
            _ => 0
        },
        ISpaceLayoutSinceV4 v => v.FaultTolerance
    };

    /// <summary>The parity groups: 1 (Windows' default) before version 5.</summary>
    public static uint Groups(SpaceLayout space) => space switch
    {
        ISpaceLayoutV1To4 => 1,
        ISpaceLayoutSinceV5 v => v.Groups
    };

    /// <summary>The columns: stored as columns × copies before version 6 (Windows' decoder divides; copies are never 0).</summary>
    public static uint Columns(SpaceLayout space) => space switch
    {
        ISpaceLayoutV1To5 v => v.Columns / space.Copies,
        ISpaceLayoutSinceV6 v => v.Columns
    };

    /// <summary>The minimum fault domain: PhysicalDisk (Windows' default, 1) before version 7.</summary>
    public static FaultDomainType MinFaultDomainType(SpaceLayout space) => space switch
    {
        ISpaceLayoutV1To6 => FaultDomainType.PhysicalDisk,
        ISpaceLayoutSinceV7 v => v.MinFaultDomainType
    };

    /// <summary>
    ///     The maximum fault domain: before version 7 the field is an enclosure-awareness boolean, which Windows' decoder turns into StorageEnclosure
    ///     (non-zero low byte) or PhysicalDisk. PhysicalDisk rotates parity.
    /// </summary>
    public static FaultDomainType MaxFaultDomainType(SpaceLayout space) => space switch
    {
        ISpaceLayoutV1To6 v => EnclosureAware(v.MaxFaultDomainType),
        ISpaceLayoutSinceV7 v => v.MaxFaultDomainType
    };

    /// <summary>
    ///     The nested fault domain: none (Windows' default) before version 17. Windows then sets it when it loads the pool, from the drives;
    ///     this rule does not.
    /// </summary>
    public static FaultDomainType NestedFaultDomainType(SpaceLayout space) => space switch
    {
        ISpaceLayoutV1To16 => 0,
        ISpaceLayoutSinceV17 v => v.NestedFaultDomainType
    };

    /// <summary>The read cache size: 0 (Windows' default for a new record) before version 8.</summary>
    public static ulong ReadCacheSize(SpaceLayout space) => space switch
    {
        ISpaceLayoutV1To7 => 0,
        ISpaceLayoutSinceV8 v => v.ReadCacheSize
    };

    /// <summary>The media type: before version 9 Windows' decoder sets Child for a space with a parent; others keep 0 (Windows' default).</summary>
    public static MediaType MediaType(SpaceLayout space) => space switch
    {
        ISpaceLayoutV1To8 => space.ParentId != 0 ? Enums.MediaType.Child : Enums.MediaType.Unspecified,
        ISpaceLayoutSinceV9 v => v.MediaType
    };

    /// <summary>The scope type: before version 10 Windows' decoder sets PhysicalDisk (1); in every version, None when the scope is empty.</summary>
    public static FaultDomainType ScopeType(SpaceLayout space)
    {
        if (space.ScopeCount == 0)
        {
            return FaultDomainType.None;
        }

        return space switch
        {
            ISpaceLayoutV1To9 => FaultDomainType.PhysicalDisk,
            ISpaceLayoutSinceV10 v => v.ScopeType
        };
    }

    /// <summary>The write cache bytes held back: 0 (Windows' decoder clears it) before version 16.</summary>
    public static ulong WriteCacheReserved(SpaceLayout space) => space switch
    {
        ISpaceLayoutV1To15 => 0,
        ISpaceLayoutSinceV16 v => v.WriteCacheReserved
    };

    /// <summary>A u32 field of unknown meaning, stored from version 16: 1 (Windows' decoder sets it) before version 16.</summary>
    public static uint FieldB0(SpaceLayout space) => space switch
    {
        ISpaceLayoutV1To15 => 1,
        ISpaceLayoutSinceV16 v => v.FieldB0
    };

    /// <summary>
    ///     The number of slots in the config store's run at <see cref="SpaceLayout.ConfigSlot" />: before version 18 Windows' decoder (Windows Server 2028 preview) sets 1 when
    ///     the space has a slot, else 0.
    /// </summary>
    public static uint ConfigSlotCount(SpaceLayout space) => space switch
    {
        ISpaceLayoutV1To17 => space.ConfigSlot != uint.MaxValue ? 1u : 0u,
        SpaceLayoutV18 v => v.ConfigSlotCount
    };

    /// <summary>The first slot of a second run of the config store, and its slot count: none (-1, 0) before version 18 (Windows' decoder, Windows Server 2028 preview).</summary>
    public static (uint Slot, uint Count) SecondConfigRun(SpaceLayout space) => space switch
    {
        ISpaceLayoutV1To17 => (uint.MaxValue, 0),
        SpaceLayoutV18 v => (v.SecondConfigSlot, v.SecondConfigSlotCount)
    };

    /// <summary>Decodes a space record with the version's table and the scope list; Windows' decoder rejects disallowed flags and 0 copies.</summary>
    public static bool TryCreate(StoreRecord record, [NotNullWhen(true)] out SpaceRecord? space)
    {
        space = null;
        byte v = record.Version;

        if (record.Type != RecordType.Space || !RecordImage.TryCreate(record.Body, RecordFieldTables.Space(v), out RecordImage? image, out uint id)
                                            || (~RecordFieldTables.SpaceFlagMask[v] & image.U16(0x40)) != 0 || image.U32(0x80) == 0
                                            || !image.TryDecodeGuids(image.U32(0xC4), out Guid[] scope) || !image.IsComplete)
            return false;

        space = new SpaceRecord(record, id, RecordLayouts.Space(v, image, scope));
        return true;
    }

    private static FaultDomainType EnclosureAware(uint stored)
    {
        return (stored & 0xFF) != 0 ? FaultDomainType.StorageEnclosure : FaultDomainType.PhysicalDisk;
    }
}