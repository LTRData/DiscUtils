namespace DiscUtils.StorageSpaces.Enums;

/// <summary>
///     Space flags (a u16 of the space record). Windows rejects a record with a bit outside the set its version allows.
/// </summary>
[Flags]
internal enum SpaceFlags : ushort
{
    /// <summary>No flags.</summary>
    None = 0,

    /// <summary>The space may not be modified.</summary>
    NoModify = 0x1,

    /// <summary>System space.</summary>
    System = 0x2,

    /// <summary>Critical space.</summary>
    Critical = 0x4
}