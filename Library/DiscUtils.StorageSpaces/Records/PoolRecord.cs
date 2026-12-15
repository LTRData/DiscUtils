using System.Diagnostics.CodeAnalysis;
using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Records.Internal;
using DiscUtils.StorageSpaces.Store;

namespace DiscUtils.StorageSpaces.Records;

/// <summary>
///     The pool record (record type 1, versions 1–16). <see cref="Layout" /> holds the fields as the version stores them, the three
///     resiliency templates included; the static rules give the values Windows' copy of the record holds after Windows' defaults for a new
///     record and its decoder's per-version fix-ups.
/// </summary>
internal sealed class PoolRecord : DecodedRecord
{
    /// <summary>The slab size Windows sets for a new pool record, which records before version 14 keep: 256 MiB.</summary>
    public const ulong DefaultSlabSize = 0x10000000;

    private const int TemplateCount = 3;
    private const int TemplateSize = 0x18;
    private const int TemplatesOffset = 0x84;

    private PoolRecord(StoreRecord record, uint recordId, PoolLayout layout) : base(record, recordId)
    {
        Layout = layout;
    }

    /// <summary>The fields as this record's version stores them.</summary>
    public PoolLayout Layout { get; }

    /// <summary>The config version: 1 (Windows' default) before version 4, which first stores it.</summary>
    public static uint CompatibleVersion(PoolLayout pool) => pool switch
    {
        IPoolLayoutV1To3 => 1,
        IPoolLayoutSinceV4 v => v.CompatibleVersion
    };

    /// <summary>
    ///     The slab size in bytes: <see cref="DefaultSlabSize" /> (Windows' default) before version 14, which first stores it. A stored 0 is read as the
    ///     default too, as before this rule (no fixture has one; Windows' check when it loads the record rejects it).
    /// </summary>
    public static ulong SlabSize(PoolLayout pool) => pool switch
    {
        IPoolLayoutV1To13 => DefaultSlabSize,
        IPoolLayoutSinceV14 v => v.SlabSize == 0 ? DefaultSlabSize : v.SlabSize
    };

    /// <summary>The retire policy: 1 (Windows' default) before version 3.</summary>
    public static uint RetireMissingPhysicalDisks(PoolLayout pool) => pool switch
    {
        IPoolLayoutV1To2 => 1,
        IPoolLayoutSinceV3 v => v.RetireMissingPhysicalDisks
    };

    /// <summary>The default allocation size: 256 MiB (Windows' default) in version 1.</summary>
    public static ulong DefaultAllocationSize(PoolLayout pool) => pool switch
    {
        PoolLayoutV1 => DefaultSlabSize,
        IPoolLayoutSinceV2 v => v.DefaultAllocationSize
    };

    /// <summary>The default media type: 0 (Windows' default) before version 13.</summary>
    public static MediaType DefaultMediaType(PoolLayout pool) => pool switch
    {
        IPoolLayoutV1To12 => MediaType.Unspecified,
        IPoolLayoutSinceV13 v => v.DefaultMediaType
    };

    /// <summary>The default minimum fault domain: PhysicalDisk (Windows' default, 1) before version 10.</summary>
    public static FaultDomainType DefaultMinFaultDomainType(PoolLayout pool) => pool switch
    {
        IPoolLayoutV1To9 => FaultDomainType.PhysicalDisk,
        IPoolLayoutSinceV10 v => v.DefaultMinFaultDomainType
    };

    /// <summary>The default nested fault domain: none (Windows' default) before version 16.</summary>
    public static FaultDomainType DefaultNestedFaultDomainType(PoolLayout pool) => pool switch
    {
        IPoolLayoutV1To15 => 0,
        PoolLayoutV16 v => v.DefaultNestedFaultDomainType
    };

    /// <summary>
    ///     The default maximum fault domain: before version 10 the field is an enclosure-awareness boolean, which Windows' decoder turns into
    ///     StorageEnclosure (non-zero low byte) or PhysicalDisk.
    /// </summary>
    public static FaultDomainType DefaultMaxFaultDomainType(PoolLayout pool) => pool switch
    {
        IPoolLayoutV1To9 v => EnclosureAware(v.DefaultMaxFaultDomainType),
        IPoolLayoutSinceV10 v => v.DefaultMaxFaultDomainType
    };

    /// <summary>The default write cache size: automatic (-1, Windows' default) before version 4.</summary>
    public static ulong DefaultWriteCacheSize(PoolLayout pool) => pool switch
    {
        IPoolLayoutV1To3 => ulong.MaxValue,
        IPoolLayoutSinceV4 v => v.DefaultWriteCacheSize
    };

    /// <summary>The default write cache bytes held back: 0 (Windows' decoder clears it) before version 15.</summary>
    public static ulong DefaultWriteCacheReserved(PoolLayout pool) => pool switch
    {
        IPoolLayoutV1To14 => 0,
        IPoolLayoutSinceV15 v => v.DefaultWriteCacheReserved
    };

    /// <summary>The default read cache size: 0 (Windows' default for a new record) before version 12.</summary>
    public static ulong DefaultReadCacheSize(PoolLayout pool) => pool switch
    {
        IPoolLayoutV1To11 => 0,
        IPoolLayoutSinceV12 v => v.DefaultReadCacheSize
    };

    /// <summary>A template's fault tolerance: before version 5 Windows' decoder derives it from the type (simple 0, mirror copies - 1, parity 1).</summary>
    public static uint FaultTolerance(PoolTemplateLayout template) => template switch
    {
        PoolTemplateLayoutV1To4 v => v.ResiliencyType switch
        {
            ResiliencyType.Simple => 0,
            ResiliencyType.Mirror => unchecked(v.Copies - 1),
            ResiliencyType.Parity => 1,
            _ => 0
        },
        IPoolTemplateLayoutSinceV5 v => v.FaultTolerance
    };

    /// <summary>A template's parity groups: 1 (Windows' default) before version 6.</summary>
    public static uint Groups(PoolTemplateLayout template) => template switch
    {
        IPoolTemplateLayoutV1To5 => 1,
        IPoolTemplateLayoutSinceV6 v => v.Groups
    };

    /// <summary>A template's columns: before version 9 stored as columns × copies, which Windows' decoder divides unless automatic (-1).</summary>
    public static uint Columns(PoolTemplateLayout template) => template switch
    {
        IPoolTemplateLayoutV1To8 v => PerCopy(v.Columns, template.Copies),
        PoolTemplateLayoutV9To16 v => v.Columns
    };

    /// <summary>Decodes a pool record with the version's table, then the three templates with the version's template table.</summary>
    public static bool TryCreate(StoreRecord record, [NotNullWhen(true)] out PoolRecord? pool)
    {
        pool = null;
        var version = record.Version;

        if (record.Type != RecordType.Pool || !RecordImage.TryCreate(record.Body, RecordFieldTables.Pool(version), out var image, out var id)
                                           || (~RecordFieldTables.PoolFlagMask[version] & image.U16(0x40)) != 0)
        {
            return false;
        }

        var templates = new PoolTemplateLayout[TemplateCount];

        for (var i = 0; i < templates.Length; i++)
        {
            var at = TemplatesOffset + (TemplateSize * i);

            if (!image.TryDecode(RecordFieldTables.PoolTemplate(version), image.Raw[at..]))
            {
                return false;
            }

            templates[i] = RecordLayouts.PoolTemplate(version, image, at);
        }

        if (!image.IsComplete)
        {
            return false;
        }

        pool = new PoolRecord(record, id, RecordLayouts.Pool(version, image, templates));
        return true;
    }

    private static FaultDomainType EnclosureAware(uint stored) => (stored & 0xFF) != 0 ? FaultDomainType.StorageEnclosure : FaultDomainType.PhysicalDisk;

    private static uint PerCopy(uint columns, uint copies) => columns == uint.MaxValue || copies == 0 ? columns : columns / copies;
}