using System.Buffers.Binary;
using DiscUtils.Internal;

namespace DiscUtils.StorageSpaces.Overlays.Internal;

/// <summary>
///     A checkpoint header ("SPCHECK", 0x50 bytes at the start of a checkpoint area, little-endian), as Windows writes it for the slot log
///     and checks it when it reads the checkpoint. The entries are a full snapshot of the table or cache.
/// </summary>
internal sealed class CheckpointHeader
{
    /// <summary>Size of the header (and the smallest checkpoint).</summary>
    public const uint Size = 0x50;

    /// <summary>Reads the header at the start of <paramref name="checkpoint" /> (at least <see cref="Size" /> bytes).</summary>
    public CheckpointHeader(ReadOnlySpan<byte> checkpoint)
    {
        Unit = new SlotUnitHeader(checkpoint);
        EntriesChecksum = BinaryPrimitives.ReadUInt32LittleEndian(checkpoint[0x30..]);
        TotalSize = BinaryPrimitives.ReadUInt32LittleEndian(checkpoint[0x34..]);
        NextSlot = BinaryPrimitives.ReadUInt32LittleEndian(checkpoint[0x38..]);
        Field3C = BinaryPrimitives.ReadUInt32LittleEndian(checkpoint[0x3C..]);
        EntriesOffset = BinaryPrimitives.ReadUInt64LittleEndian(checkpoint[0x40..]);
        EntriesLength = BinaryPrimitives.ReadUInt32LittleEndian(checkpoint[0x48..]);
        EntryCount = BinaryPrimitives.ReadUInt32LittleEndian(checkpoint[0x4C..]);
    }

    /// <summary>+0x00..+0x2F: the unit prefix ("SPCHECK", header size 0x50, sequence).</summary>
    public SlotUnitHeader Unit { get; }

    /// <summary>+0x20 (in the prefix): checkpoint flags.</summary>
    public CheckpointFlags Flags => (CheckpointFlags)Unit.Flags;

    /// <summary>+0x30, u32: CRC32 over the bytes from <see cref="EntriesOffset" /> to <see cref="TotalSize" />.</summary>
    public uint EntriesChecksum { get; }

    /// <summary>+0x34, u32: bytes of the checkpoint, header included.</summary>
    public uint TotalSize { get; }

    /// <summary>+0x38, u32: the slot the ring walk starts at after this checkpoint.</summary>
    public uint NextSlot { get; }

    /// <summary>+0x3C, u32: not written by Windows (0).</summary>
    public uint Field3C { get; }

    /// <summary>+0x40, u64: offset of the first entry in the checkpoint (the sector size when written).</summary>
    public ulong EntriesOffset { get; }

    /// <summary>+0x48, u32: bytes of entries.</summary>
    public uint EntriesLength { get; }

    /// <summary>+0x4C, u32: entries (groups or lines).</summary>
    public uint EntryCount { get; }

    /// <summary>
    ///     Windows' check of a checkpoint: header size at least 0x50, the checkpoint within <paramref name="areaSize" />, the entries within
    ///     it, and the CRC32 of <c>[EntriesOffset, TotalSize)</c>.
    /// </summary>
    public bool IsValid(ReadOnlySpan<byte> checkpoint, uint areaSize)
    {
        return Unit.UnitSize >= Size && TotalSize <= areaSize && TotalSize <= (uint)checkpoint.Length && EntriesOffset <= TotalSize
               && EntriesLength <= TotalSize && EntriesOffset + EntriesLength <= TotalSize
               && EntriesChecksum == Crc32LittleEndian.Compute(Crc32Algorithm.Common, checkpoint[(int)EntriesOffset..(int)TotalSize]);
    }
}