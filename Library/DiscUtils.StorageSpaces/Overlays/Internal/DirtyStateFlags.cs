namespace DiscUtils.StorageSpaces.Overlays.Internal;

/// <summary>The state word of a write-back cache state-marker slot (slot header +0x3C, u32).</summary>
[Flags]
internal enum DirtyStateFlags : uint
{
    /// <summary>Clean: the cache was shut down cleanly.</summary>
    None = 0,

    /// <summary>Unclean: the cache is (or was, at a crash) in use; the cache's replay at open marks every data line for replay.</summary>
    Unclean = 0x1
}