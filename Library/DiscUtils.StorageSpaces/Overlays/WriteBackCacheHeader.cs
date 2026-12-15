using System.Buffers.Binary;
using DiscUtils.StorageSpaces.Overlays.Internal;

namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>
///     The write-back cache header ("SPCACHE", 0x60 bytes at offset 0 of the usage 11 child, little-endian), as Windows writes it when it
///     creates the cache and reads it when it opens the cache.
/// </summary>
internal sealed class WriteBackCacheHeader : SlotsHeader
{
    /// <summary>Reads the header from the first sector of the child.</summary>
    public WriteBackCacheHeader(ReadOnlySpan<byte> header) : base(header)
    {
        LineBase = BinaryPrimitives.ReadUInt64LittleEndian(header[0x50..]);
        LineSize = BinaryPrimitives.ReadUInt32LittleEndian(header[0x58..]);
        LineCount = BinaryPrimitives.ReadUInt32LittleEndian(header[0x5C..]);
    }

    /// <summary>+0x50, u64: child offset of line 0's data; line i is at + i × <see cref="LineSize" />.</summary>
    public ulong LineBase { get; }

    /// <summary>+0x58, u32: bytes per line; a line caches the line-aligned range of the space it covers.</summary>
    public uint LineSize { get; }

    /// <summary>+0x5C, u32: lines in the cache.</summary>
    public uint LineCount { get; }

    /// <summary>Bits per line bitmap: one per sector.</summary>
    public uint BitsPerLine(uint sectorSize) => LineSize / sectorSize;

    /// <summary>The largest line entry: a raw bitmap of a whole line, ((bits + 7) / 8 + 23) &amp; ~7.</summary>
    public uint LargestEntry(uint sectorSize) => (uint)((((ulong)BitsPerLine(sectorSize) + 7) >> 3) + 23) & ~7u;

    /// <summary>
    ///     The checks Windows makes when it opens the cache (all its feature-gated ones taken as enabled): a slot of max(sector, 4096) bytes, a non-zero line
    ///     size that is a sector multiple, 1 to 0xFFFFFFE0 lines, room for the largest entry in a slot, and the slot and checkpoint layout.
    /// </summary>
    public bool IsValid(uint sectorSize) => SlotSize == Math.Max(sectorSize, 4096u) && LineSize != 0 && LineSize % sectorSize == 0 && LineCount is >= 1 and <= 0xFFFFFFE0 &&
                                            IsLayoutValid(sectorSize, LargestEntry(sectorSize));
}