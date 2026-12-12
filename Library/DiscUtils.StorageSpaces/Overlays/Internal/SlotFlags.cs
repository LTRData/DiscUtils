namespace DiscUtils.StorageSpaces.Overlays.Internal;

/// <summary>Flags of a slot (slot header +0x20, u32).</summary>
[Flags]
internal enum SlotFlags : uint
{
    /// <summary>No flags: the slot holds entries.</summary>
    None = 0,

    /// <summary>
    ///     The slot is a write-back cache state marker (written when Windows records the cache's dirty state): it holds a
    ///     <see cref="DirtyStateFlags" /> word at +0x3C instead of entries.
    /// </summary>
    StateMarker = 0x1
}