using System.Buffers.Binary;

namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>
///     A logged write: the 32-byte header data of a kind 1 or 6 data record (as the striping layer writes it when it logs a write), or a
///     40-byte element of a checkpoint (as the striping layer lists its logged writes for a checkpoint).
///     <para>
///         Layout: +0x00 u8 kind, +0x01 u8 flags, +0x02 u16 zero, +0x04 u32 header bytes of the entry holding the data (the payload starts
///         there), +0x08 u32 length, +0x0C u32 column (× copies for kind 1), +0x10 u64 offset in the column, +0x18 u64 slab start (the
///         start of the slab the striping layer covers); a checkpoint element adds the offset of the data in the payload to it, and +0x20 the LSN of the record
///         that holds the data.
///     </para>
/// </summary>
internal readonly struct JournalElement
{
    /// <summary>Bytes of a data record's header data.</summary>
    public const int RecordSize = 32;

    /// <summary>Bytes of a checkpoint element.</summary>
    public const int CheckpointSize = 40;

    /// <summary>Parses a data record's header data (<paramref name="data" /> of 32 bytes) or a checkpoint element (40 bytes).</summary>
    public JournalElement(ReadOnlySpan<byte> data)
    {
        Kind = (JournalRecordKind)data[0];
        Flags = (JournalRecordFlags)data[1];
        Field02 = BinaryPrimitives.ReadUInt16LittleEndian(data[0x02..]);
        HeaderBytes = BinaryPrimitives.ReadUInt32LittleEndian(data[0x04..]);
        Length = BinaryPrimitives.ReadUInt32LittleEndian(data[0x08..]);
        Column = BinaryPrimitives.ReadUInt32LittleEndian(data[0x0C..]);
        ColumnOffset = BinaryPrimitives.ReadUInt64LittleEndian(data[0x10..]);
        SlabStart = BinaryPrimitives.ReadUInt64LittleEndian(data[0x18..]);
        Lsn = data.Length >= CheckpointSize ? new JournalLsn(BinaryPrimitives.ReadUInt64LittleEndian(data[0x20..])) : JournalLsn.Null;
    }

    /// <summary>+0x00: kind (1 or 6).</summary>
    public JournalRecordKind Kind { get; }

    /// <summary>+0x01: flags (zero).</summary>
    public JournalRecordFlags Flags { get; }

    /// <summary>+0x02: zero.</summary>
    public ushort Field02 { get; }

    /// <summary>+0x04: header sectors × sector size of the entry that holds the data.</summary>
    public uint HeaderBytes { get; }

    /// <summary>+0x08: bytes.</summary>
    public uint Length { get; }

    /// <summary>+0x0C: physical column, multiplied by the copies for <see cref="JournalRecordKind.Data" />.</summary>
    public uint Column { get; }

    /// <summary>+0x10: offset in the column's address space of the slab (as when mapping a virtual offset to a column).</summary>
    public ulong ColumnOffset { get; }

    /// <summary>+0x18: slab start (virtual offset of the slab in the space); in a checkpoint element plus the data's offset in the payload.</summary>
    public ulong SlabStart { get; }

    /// <summary>+0x20 (checkpoint elements only): LSN of the record that holds the data; <see cref="JournalLsn.Null" /> otherwise.</summary>
    public JournalLsn Lsn { get; }
}