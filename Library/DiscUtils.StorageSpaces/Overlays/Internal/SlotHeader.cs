using System.Buffers.Binary;

namespace DiscUtils.StorageSpaces.Overlays.Internal;

/// <summary>
///     A slot header ("SPSLOT", 0x38 bytes, little-endian), as Windows writes it when it appends entries to the slot log. Entries follow at +0x38; a write-back cache state marker (
///     <see cref="SlotFlags.StateMarker" />) holds
///     {u32 8, u32 <see cref="DirtyStateFlags" />} there instead.
/// </summary>
internal sealed class SlotHeader
{
    /// <summary>Offset of the first entry.</summary>
    public const int EntriesOffset = 0x38;

    /// <summary>Reads the header of <paramref name="slot" /> (at least 0x40 bytes).</summary>
    public SlotHeader(ReadOnlySpan<byte> slot)
    {
        Unit = new SlotUnitHeader(slot);
        EntryCount = BinaryPrimitives.ReadUInt32LittleEndian(slot[0x30..]);
        Field34 = BinaryPrimitives.ReadUInt32LittleEndian(slot[0x34..]);
        StateSize = BinaryPrimitives.ReadUInt32LittleEndian(slot[0x38..]);
        DirtyState = (DirtyStateFlags)BinaryPrimitives.ReadUInt32LittleEndian(slot[0x3C..]);
    }

    /// <summary>+0x00..+0x2F: the unit prefix ("SPSLOT", slot size, flags, sequence).</summary>
    public SlotUnitHeader Unit { get; }

    /// <summary>+0x20 (in the prefix): slot flags.</summary>
    public SlotFlags Flags => (SlotFlags)Unit.Flags;

    /// <summary>+0x30, u32: entries in the slot.</summary>
    public uint EntryCount { get; }

    /// <summary>+0x34, u32: not written by Windows (0).</summary>
    public uint Field34 { get; }

    /// <summary>+0x38, u32 (state markers only): size of the state entry (8).</summary>
    public uint StateSize { get; }

    /// <summary>+0x3C, u32 (state markers only): the cache's dirty state.</summary>
    public DirtyStateFlags DirtyState { get; }
}