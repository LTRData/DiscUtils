using System.Buffers.Binary;
using DiscUtils.StorageSpaces.Overlays.Internal;

namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>
///     A write-back cache line entry (little-endian) in a checkpoint or slot, decoded as Windows decodes it: a line's index and sector bitmap. Its size is (<see cref="Length" /> +
///     23) &amp; ~7.
/// </summary>
internal readonly ref struct WriteBackCacheLineEntry
{
    /// <summary>Bytes before the data.</summary>
    public const int HeaderSize = 16;

    /// <summary>The line index that frees the line.</summary>
    public const uint FreedIndex = uint.MaxValue;

    private const ulong ParityBit = 1ul << 63;

    private WriteBackCacheLineEntry(ReadOnlySpan<byte> entry, uint size)
    {
        var home = BinaryPrimitives.ReadUInt64LittleEndian(entry);
        HomeOffset = home & ~ParityBit;
        IsParity = (home & ParityBit) != 0;
        LineIndex = BinaryPrimitives.ReadUInt32LittleEndian(entry[0x08..]);
        Encoding = (BitmapEncoding)BinaryPrimitives.ReadUInt16LittleEndian(entry[0x0C..]);
        Length = BinaryPrimitives.ReadUInt16LittleEndian(entry[0x0E..]);
        Data = entry.Slice(HeaderSize, Length);
        EntrySize = size;
    }

    /// <summary>+0x00, u64 bits 0–62: the home byte offset in the space.</summary>
    public ulong HomeOffset { get; }

    /// <summary>+0x00, u64 bit 63: a parity line (a RAID5 write-hole backup), never read for data.</summary>
    public bool IsParity { get; }

    /// <summary>+0x08, u32: the cache line index; <see cref="FreedIndex" /> frees the line.</summary>
    public uint LineIndex { get; }

    /// <summary>+0x0C, u16: bitmap encoding.</summary>
    public BitmapEncoding Encoding { get; }

    /// <summary>+0x0E, u16: bytes of data.</summary>
    public ushort Length { get; }

    /// <summary>+0x10: the encoded sector bitmap.</summary>
    public ReadOnlySpan<byte> Data { get; }

    /// <summary>Bytes the entry takes: (<see cref="Length" /> + 23) &amp; ~7.</summary>
    public uint EntrySize { get; }

    /// <summary>Reads the entry at the start of <paramref name="remaining" />; fails when it does not fit.</summary>
    public static bool TryCreate(ReadOnlySpan<byte> remaining, out WriteBackCacheLineEntry entry)
    {
        entry = default;

        if (remaining.Length < HeaderSize)
        {
            return false;
        }

        var size = (BinaryPrimitives.ReadUInt16LittleEndian(remaining[0x0E..]) + 23u) & ~7u;

        if ((uint)remaining.Length < size)
        {
            return false;
        }

        entry = new WriteBackCacheLineEntry(remaining, size);
        return true;
    }
}