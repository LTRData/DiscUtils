using System.Buffers.Binary;

namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>
///     The header data of a checkpoint record (56 bytes; as Windows writes a journal checkpoint and checks it in the replay
///     at open). Its payload is <see cref="ElementCount" /> 40-byte <see cref="JournalElement" />s.
///     <para>
///         Layout: +0x00 u8 kind 5, +0x01 u8 flags 1, +0x02 u16 zero, +0x04 u32 header bytes of its entry, +0x08 u32 payload length,
///         +0x0C u32 zero, +0x10 low LSN (the previous checkpoint's high), +0x18 high LSN (the log end when written: the replay start), +0x20 the
///         previous checkpoint (<see cref="JournalCheckpointPointer" />), +0x30 u32 element count, +0x34 u32 zero.
///     </para>
/// </summary>
internal readonly struct JournalCheckpointHeader
{
    /// <summary>Bytes of the header data.</summary>
    public const int Size = 56;

    /// <summary>Parses the header data.</summary>
    public JournalCheckpointHeader(ReadOnlySpan<byte> data)
    {
        Kind = (JournalRecordKind)data[0];
        Flags = (JournalRecordFlags)data[1];
        Field02 = BinaryPrimitives.ReadUInt16LittleEndian(data[0x02..]);
        HeaderBytes = BinaryPrimitives.ReadUInt32LittleEndian(data[0x04..]);
        PayloadLength = BinaryPrimitives.ReadUInt32LittleEndian(data[0x08..]);
        Field0C = BinaryPrimitives.ReadUInt32LittleEndian(data[0x0C..]);
        LowLsn = new JournalLsn(BinaryPrimitives.ReadUInt64LittleEndian(data[0x10..]));
        HighLsn = new JournalLsn(BinaryPrimitives.ReadUInt64LittleEndian(data[0x18..]));
        Previous = new JournalCheckpointPointer(data.Slice(0x20, JournalCheckpointPointer.Size));
        ElementCount = BinaryPrimitives.ReadUInt32LittleEndian(data[0x30..]);
        Field34 = BinaryPrimitives.ReadUInt32LittleEndian(data[0x34..]);
    }

    /// <summary>+0x00: <see cref="JournalRecordKind.Checkpoint" />.</summary>
    public JournalRecordKind Kind { get; }

    /// <summary>+0x01: <see cref="JournalRecordFlags.Checkpoint" />.</summary>
    public JournalRecordFlags Flags { get; }

    /// <summary>+0x02: zero.</summary>
    public ushort Field02 { get; }

    /// <summary>+0x04: header sectors × sector size of the checkpoint's entry.</summary>
    public uint HeaderBytes { get; }

    /// <summary>+0x08: payload length; must equal the host info's.</summary>
    public uint PayloadLength { get; }

    /// <summary>+0x0C: zero.</summary>
    public uint Field0C { get; }

    /// <summary>+0x10: low end of the LSNs the elements cover (the previous checkpoint's high).</summary>
    public JournalLsn LowLsn { get; }

    /// <summary>+0x18: high end: the log end when the checkpoint was written; the newest checkpoint's is the replay start.</summary>
    public JournalLsn HighLsn { get; }

    /// <summary>+0x20: the previous checkpoint; must be below this one's LSN.</summary>
    public JournalCheckpointPointer Previous { get; }

    /// <summary>+0x30: number of 40-byte elements; 40 × count must fit the payload.</summary>
    public uint ElementCount { get; }

    /// <summary>+0x34: zero.</summary>
    public uint Field34 { get; }
}