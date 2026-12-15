namespace DiscUtils.StorageSpaces.Enums;

/// <summary>Drive header flags (drive header +0x40 in versions 2 and 3; implied 1 in version 1).</summary>
[Flags]
internal enum DriveHeaderFlags : ushort
{
    /// <summary>No flags.</summary>
    None = 0,

    /// <summary>The drive holds a copy of the pool store.</summary>
    HoldsStoreCopy = 0x1
}