using System.Diagnostics.CodeAnalysis;
using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Records.Internal;
using DiscUtils.StorageSpaces.Store;

namespace DiscUtils.StorageSpaces.Records;

/// <summary>
///     The state of an unhealthy column copy (record type 5, versions 2–5). Found only in space config stores; a column copy without a record is healthy. <see cref="Layout" /> holds
///     the
///     fields as the version stores them.
/// </summary>
internal sealed class ColumnRecord : DecodedRecord
{
    private const int LegacyUnitShift = 28;

    private ColumnRecord(StoreRecord record, uint recordId, ColumnLayout layout) : base(record, recordId)
    {
        Layout = layout;
    }

    /// <summary>The fields as this record's version stores them.</summary>
    public ColumnLayout Layout { get; }

    /// <summary>The slab's offset in the space in bytes: stored in 256 MiB units before version 5 (Windows' decoder shifts it by 28).</summary>
    public static ulong SlabOffset(ColumnLayout column) => column switch
    {
        IColumnLayoutV2To4 v => v.SlabOffset << LegacyUnitShift,
        ColumnLayoutV5 v => v.SlabOffset
    };

    /// <summary>The column copy: version 2 stores none and Windows' copy of the record keeps 0.</summary>
    public static uint Copy(ColumnLayout column) => column switch
    {
        ColumnLayoutV2 => 0,
        IColumnLayoutSinceV3 v => v.Copy
    };

    /// <summary>Decodes a column record with the version's table.</summary>
    public static bool TryCreate(StoreRecord record, [NotNullWhen(true)] out ColumnRecord? column)
    {
        column = null;

        if (record.Type != RecordType.Column || !RecordImage.TryCreate(record.Body, RecordFieldTables.Column(record.Version), out var image, out var id)
                                             || !image.IsComplete)
        {
            return false;
        }

        column = new ColumnRecord(record, id, RecordLayouts.Column(record.Version, image));
        return true;
    }
}