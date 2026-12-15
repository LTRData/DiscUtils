using System.Buffers.Binary;
using DiscUtils.StorageSpaces.Overlays.Internal;

namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>
///     A valid-data table entry (VDT entry, little-endian) in a checkpoint or slot, decoded as Windows decodes it: one group's
///     bitmap. Its size is (<see cref="Length" /> + 19) &amp; ~7.
/// </summary>
internal readonly ref struct ValidDataTableEntry
{
    /// <summary>Bytes before the data.</summary>
    public const int HeaderSize = 12;

    private ValidDataTableEntry(ReadOnlySpan<byte> entry, uint size)
    {
        Offset = BinaryPrimitives.ReadUInt64LittleEndian(entry);
        Encoding = (BitmapEncoding)BinaryPrimitives.ReadUInt16LittleEndian(entry[0x08..]);
        Length = BinaryPrimitives.ReadUInt16LittleEndian(entry[0x0A..]);
        Data = entry.Slice(HeaderSize, Length);
        EntrySize = size;
    }

    /// <summary>+0x00, u64: a byte offset in the space inside the group (the group is offset / group size).</summary>
    public ulong Offset { get; }

    /// <summary>+0x08, u16: bitmap encoding.</summary>
    public BitmapEncoding Encoding { get; }

    /// <summary>+0x0A, u16: bytes of data.</summary>
    public ushort Length { get; }

    /// <summary>+0x0C: the encoded bitmap.</summary>
    public ReadOnlySpan<byte> Data { get; }

    /// <summary>Bytes the entry takes: (<see cref="Length" /> + 19) &amp; ~7.</summary>
    public uint EntrySize { get; }

    /// <summary>Reads the entry at the start of <paramref name="remaining" />; fails when it does not fit.</summary>
    public static bool TryCreate(ReadOnlySpan<byte> remaining, out ValidDataTableEntry entry)
    {
        entry = default;

        if (remaining.Length < HeaderSize)
        {
            return false;
        }

        var size = (BinaryPrimitives.ReadUInt16LittleEndian(remaining[0x0A..]) + 19u) & ~7u;

        if ((uint)remaining.Length < size)
        {
            return false;
        }

        entry = new ValidDataTableEntry(remaining, size);
        return true;
    }
}