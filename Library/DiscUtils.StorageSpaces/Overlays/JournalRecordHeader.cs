using System.Buffers.Binary;

namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>
///     The record header of a journal entry (0x30 bytes at entry header +0x40; as Windows writes it for a data record).
///     <para>
///         Layout: +0x00 LSN, +0x08 u64 zero, +0x10 u64 zero, +0x18 u32 header data length, +0x1C u32 payload length, +0x20 u32 header
///         data offset from the record (0x30), +0x24 u32 payload offset from the record, +0x28 u64 type.
///     </para>
/// </summary>
internal readonly struct JournalRecordHeader
{
    /// <summary>Bytes of the record header.</summary>
    public const int Size = 0x30;

    /// <summary>Parses a record header.</summary>
    public JournalRecordHeader(ReadOnlySpan<byte> data)
    {
        Lsn = new JournalLsn(BinaryPrimitives.ReadUInt64LittleEndian(data));
        Field08 = BinaryPrimitives.ReadUInt64LittleEndian(data[0x08..]);
        Field10 = BinaryPrimitives.ReadUInt64LittleEndian(data[0x10..]);
        HeaderDataLength = BinaryPrimitives.ReadUInt32LittleEndian(data[0x18..]);
        PayloadLength = BinaryPrimitives.ReadUInt32LittleEndian(data[0x1C..]);
        HeaderDataOffset = BinaryPrimitives.ReadUInt32LittleEndian(data[0x20..]);
        PayloadOffset = BinaryPrimitives.ReadUInt32LittleEndian(data[0x24..]);
        Type = (JournalRecordType)BinaryPrimitives.ReadUInt64LittleEndian(data[0x28..]);
    }

    /// <summary>+0x00: the record's LSN.</summary>
    public JournalLsn Lsn { get; }

    /// <summary>+0x08: zero.</summary>
    public ulong Field08 { get; }

    /// <summary>+0x10: zero.</summary>
    public ulong Field10 { get; }

    /// <summary>+0x18: bytes of header data (at most 0x100000 for a data record).</summary>
    public uint HeaderDataLength { get; }

    /// <summary>+0x1C: bytes of payload.</summary>
    public uint PayloadLength { get; }

    /// <summary>+0x20: header data offset from the record header (at least 0x30).</summary>
    public uint HeaderDataOffset { get; }

    /// <summary>+0x24: payload offset from the record header (the payload starts at header sectors × sector size in the entry).</summary>
    public uint PayloadOffset { get; }

    /// <summary>+0x28: record type.</summary>
    public JournalRecordType Type { get; }
}