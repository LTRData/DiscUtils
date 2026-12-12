namespace DiscUtils.StorageSpaces.Overlays.Internal;

/// <summary>Flags of a checkpoint (checkpoint header +0x20, u32).</summary>
[Flags]
internal enum CheckpointFlags : uint
{
    /// <summary>No flags.</summary>
    None = 0,

    /// <summary>
    ///     The write-back cache was not shut down cleanly when the checkpoint was written (when Windows reads the cache's checkpoint it sets its
    ///     dirty state to 4 from this bit). The valid-data table writes 0.
    /// </summary>
    Unclean = 0x1
}