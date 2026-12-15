namespace DiscUtils.StorageSpaces.Enums;

/// <summary>
///     Drive record flags (a u16 of the drive record). Windows rejects a record with a bit outside the set its version allows.
/// </summary>
[Flags]
internal enum DriveFlags : ushort
{
    /// <summary>No flags.</summary>
    None = 0,

    /// <summary>
    ///     The drive was retired for a hardware error (Windows sets it, with usage Retired, when it retires a drive for reason 4); Windows
    ///     then reports it as <c>STATUS_DEVICE_HARDWARE_ERROR</c>.
    /// </summary>
    RetiredHardwareError = 0x1,

    /// <summary>The drive holds a copy of the pool store (counted by the quorum).</summary>
    HoldsStoreCopy = 0x2
}