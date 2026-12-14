namespace DiscUtils;

/// <summary>Availability of a reconstructed logical disk with the supplied members.</summary>
public enum LogicalDiskStatus
{
    /// <summary>The disk is fully available.</summary>
    Healthy = 0,

    /// <summary>The disk is accessible with reduced redundancy or other limitations.</summary>
    Degraded = 1,

    /// <summary>The disk cannot be opened with the supplied members.</summary>
    Failed = 2
}
