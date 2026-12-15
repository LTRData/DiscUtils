using System.Buffers.Binary;

namespace DiscUtils.StorageSpaces.Overlays.Internal;

/// <summary>
///     The fields an "SPVDT" or "SPCACHE" header (0x60 bytes at child offset 0, little-endian) shares: the unit prefix and the layout of the
///     slot-log areas (slot ring and two checkpoint areas), as Windows takes them from the header when it opens the valid-data table or the
///     write-back cache. +0x50..+0x5F belong to the derived header.
/// </summary>
internal abstract class SlotsHeader
{
    /// <summary>The smallest header size Windows accepts.</summary>
    public const uint MinimumSize = 0x60;

    /// <summary>Reads the shared fields of <paramref name="header" /> (at least <see cref="MinimumSize" /> bytes).</summary>
    protected SlotsHeader(ReadOnlySpan<byte> header)
    {
        Unit = new SlotUnitHeader(header);
        SlotsOffset = BinaryPrimitives.ReadUInt64LittleEndian(header[0x30..]);
        SlotSize = BinaryPrimitives.ReadUInt32LittleEndian(header[0x38..]);
        SlotCount = BinaryPrimitives.ReadUInt32LittleEndian(header[0x3C..]);
        CheckpointOffset = BinaryPrimitives.ReadUInt64LittleEndian(header[0x40..]);
        CheckpointAreaSize = BinaryPrimitives.ReadUInt32LittleEndian(header[0x48..]);
        CheckpointAreaCount = BinaryPrimitives.ReadUInt32LittleEndian(header[0x4C..]);
    }

    /// <summary>+0x00..+0x2F: the unit prefix (signature, device GUID, version 1, header size, flags 0, CRC32, sequence 1).</summary>
    public SlotUnitHeader Unit { get; }

    /// <summary>+0x30, u64: child offset of the slot ring.</summary>
    public ulong SlotsOffset { get; }

    /// <summary>+0x38, u32: bytes per slot; max(sector size, 4096) when created.</summary>
    public uint SlotSize { get; }

    /// <summary>+0x3C, u32: slots in the ring; 1024 when created.</summary>
    public uint SlotCount { get; }

    /// <summary>+0x40, u64: child offset of checkpoint area 0; area 1 follows at + <see cref="CheckpointAreaSize" />.</summary>
    public ulong CheckpointOffset { get; }

    /// <summary>+0x48, u32: bytes per checkpoint area.</summary>
    public uint CheckpointAreaSize { get; }

    /// <summary>+0x4C, u32: checkpoint areas; 2 when created. Windows always alternates between two.</summary>
    public uint CheckpointAreaCount { get; }

    /// <summary>
    ///     Checks the slot and checkpoint layout as Windows does when it opens the slot log: offsets and sizes non-zero sector multiples, a slot at most 256 KiB that divides 1 MiB and
    ///     holds the largest
    ///     entry after its 56-byte header, and a ring of at most 4 GiB.
    /// </summary>
    public bool IsLayoutValid(uint sectorSize, uint largestEntry) =>
        SlotsOffset != 0 && SlotsOffset % sectorSize == 0
                         && SlotSize != 0 && SlotSize % sectorSize == 0 && SlotSize <= 0x40000 && 0x100000 % SlotSize == 0
                         && SlotCount != 0 && (ulong)SlotSize * SlotCount <= uint.MaxValue && SlotSize >= (ulong)largestEntry + SlotHeader.EntriesOffset
                         && CheckpointOffset != 0 && CheckpointOffset % sectorSize == 0
                         && CheckpointAreaSize != 0 && CheckpointAreaSize % sectorSize == 0;
}