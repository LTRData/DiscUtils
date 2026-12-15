namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>
///     The signature byte in the second-to-last byte of every journal entry sector (the sector marker, checked as Windows checks each
///     sector); the last byte is the entry's USN (the low byte of its LSN lap).
/// </summary>
internal enum JournalSectorMarker : byte
{
    /// <summary>A sector in the middle of an entry.</summary>
    Middle = 0x04,

    /// <summary>The last sector of an entry (or of its header sectors when the entry has no payload).</summary>
    Last = 0x24,

    /// <summary>The first sector of an entry of more than one sector.</summary>
    First = 0x44,

    /// <summary>The sector of a one-sector entry.</summary>
    Only = 0x64
}