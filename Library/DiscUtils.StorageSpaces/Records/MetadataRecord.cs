using System.Diagnostics.CodeAnalysis;
using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Records.Internal;
using DiscUtils.StorageSpaces.Store;

namespace DiscUtils.StorageSpaces.Records;

/// <summary>
///     The drives that hold store copies (record type 7, version 1; config version 11 and later). <see cref="Layout" /> holds the fields as stored.
/// </summary>
internal sealed class MetadataRecord : DecodedRecord
{
    private MetadataRecord(StoreRecord record, uint recordId, MetadataLayout layout) : base(record, recordId)
    {
        Layout = layout;
    }

    /// <summary>The fields as the record stores them.</summary>
    public MetadataLayout Layout { get; }

    /// <summary>Decodes a metadata record (its field table, then the GUID list).</summary>
    public static bool TryCreate(StoreRecord record, [NotNullWhen(true)] out MetadataRecord? metadata)
    {
        metadata = null;
        if (record.Type != RecordType.Metadata || !RecordImage.TryCreate(record.Body, RecordFieldTables.Metadata, out RecordImage? image, out uint id)
                                               || !image.TryDecodeGuids(image.U32(0x20), out Guid[] drives) || !image.IsComplete)
            return false;

        metadata = new MetadataRecord(record, id, RecordLayouts.Metadata(record.Version, image, drives));
        return true;
    }
}