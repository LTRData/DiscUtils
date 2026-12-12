using System.Buffers.Binary;

namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>
///     The header data of a row-valid bitmap record (16 bytes; as Windows writes the journal's bitmap blocks and reads them
///     back at replay). Its payload is <see cref="Count" /> <see cref="JournalBitmapBlock" />s.
///     <para>
///         Layout (written as four u32): +0x00 u8 kind 3, +0x01 u8 flags, +0x02 u16 zero, +0x04 u32 header bytes of its entry, +0x08 u32
///         payload length, +0x0C u32 block count.
///     </para>
/// </summary>
internal readonly struct JournalBitmapHeader
{
    /// <summary>Bytes of the header data.</summary>
    public const int Size = 16;

    /// <summary>Parses the header data.</summary>
    public JournalBitmapHeader(ReadOnlySpan<byte> data)
    {
        Kind = (JournalRecordKind)data[0];
        Flags = (JournalRecordFlags)data[1];
        Field02 = BinaryPrimitives.ReadUInt16LittleEndian(data[0x02..]);
        HeaderBytes = BinaryPrimitives.ReadUInt32LittleEndian(data[0x04..]);
        PayloadLength = BinaryPrimitives.ReadUInt32LittleEndian(data[0x08..]);
        Count = BinaryPrimitives.ReadUInt32LittleEndian(data[0x0C..]);
    }

    /// <summary>+0x00: <see cref="JournalRecordKind.Bitmap" />.</summary>
    public JournalRecordKind Kind { get; }

    /// <summary>+0x01: flags (zero).</summary>
    public JournalRecordFlags Flags { get; }

    /// <summary>+0x02: zero.</summary>
    public ushort Field02 { get; }

    /// <summary>+0x04: header sectors × sector size of the record's entry.</summary>
    public uint HeaderBytes { get; }

    /// <summary>+0x08: payload length.</summary>
    public uint PayloadLength { get; }

    /// <summary>+0x0C: number of blocks (one per parity slab).</summary>
    public uint Count { get; }
}