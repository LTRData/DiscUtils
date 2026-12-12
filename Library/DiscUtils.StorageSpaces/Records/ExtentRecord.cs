using System.Diagnostics.CodeAnalysis;
using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Records.Internal;
using DiscUtils.StorageSpaces.Store;

namespace DiscUtils.StorageSpaces.Records;

/// <summary>
///     An allocation of one column copy of a space on a drive (record type 4, versions 1–6). <see cref="Layout" /> holds the fields as the version stores them; lengths and
///     offsets are as stored (<see cref="StorageSpaces.Layout.SpaceMap" /> scales them). Windows makes no load-time check of extent records.
/// </summary>
internal sealed class ExtentRecord : DecodedRecord
{
    private ExtentRecord(StoreRecord record, uint recordId, ExtentLayout layout) : base(record, recordId)
    {
        Layout = layout;
    }

    /// <summary>The fields as this record's version stores them.</summary>
    public ExtentLayout Layout { get; }

    /// <summary>
    ///     The extent's copy: version 1 stores none and Windows' copy of the record keeps 0 (Windows leaves the field as allocated, zeroed,
    ///     when it creates the record).
    /// </summary>
    public static uint Copy(ExtentLayout extent) => extent switch
    {
        ExtentLayoutV1 => 0,
        ExtentLayoutV2To6 v => v.Copy
    };

    /// <summary>The extent's flags: version 1 stores none and Windows clears them when it creates the record.</summary>
    public static ExtentFlags Flags(ExtentLayout extent) => extent switch
    {
        ExtentLayoutV1 => ExtentFlags.None,
        ExtentLayoutV2To6 v => v.Flags
    };

    /// <summary>Decodes an extent record with the version's table; Windows' decoder rejects flag bits the version does not allow.</summary>
    public static bool TryCreate(StoreRecord record, [NotNullWhen(true)] out ExtentRecord? extent)
    {
        extent = null;

        if (record.Type != RecordType.Extent || !RecordImage.TryCreate(record.Body, RecordFieldTables.Extent(record.Version), out var image, out var id)
                                             || !image.IsComplete || (~RecordFieldTables.ExtentFlagMask[record.Version] & image.U16(0x4C)) != 0)
        {
            return false;
        }

        extent = new ExtentRecord(record, id, RecordLayouts.Extent(record.Version, image));
        return true;
    }
}