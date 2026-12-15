namespace DiscUtils.StorageSpaces.Enums;

/// <summary>
///     Usage of a drive (a field of the drive record), stored values. The Storage management provider swaps 4 and 5 for the public
///     MSFT_PhysicalDisk.Usage.
/// </summary>
public enum DriveUsage : uint
{
    /// <summary>Unknown.</summary>
    Unknown = 0,

    /// <summary>Auto-select.</summary>
    AutoSelect = 1,

    /// <summary>Manual-select.</summary>
    ManualSelect = 2,

    /// <summary>Hot spare.</summary>
    HotSpare = 3,

    /// <summary>Journal (public 5).</summary>
    Journal = 4,

    /// <summary>Retired (public 4).</summary>
    Retired = 5
}