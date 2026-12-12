using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Store;

namespace DiscUtils.StorageSpaces.Records;

/// <summary>
///     What every decoded store record has: the record id (the body's first field, a v32 that Windows keeps with every record) and the
///     record version and flags from the record header. Everything else, the sequence number included (SPACE version 10 and TIER version 3 do not store it), is on each record's
///     stored layout.
/// </summary>
internal abstract class DecodedRecord
{
    private protected DecodedRecord(StoreRecord record, uint recordId)
    {
        RecordId = recordId;
        Version = record.Version;
        HeaderFlags = record.Flags;
    }

    /// <summary>Record id (first body field, v32); other records refer to records by this id.</summary>
    public uint RecordId { get; }

    /// <summary>Record version (record header +0x01), which selects the field table.</summary>
    public byte Version { get; }

    /// <summary>Record header flags.</summary>
    public RecordFlags HeaderFlags { get; }
}