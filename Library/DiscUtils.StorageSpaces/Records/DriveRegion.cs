namespace DiscUtils.StorageSpaces.Records;

/// <summary>
///     A data region of a drive (a 16-byte entry: big-endian u64 offset, then u64 length). Extent offsets are relative to the drive's data
///     area, which is its regions laid end to end, as Windows maps them.
/// </summary>
/// <param name="Offset">+0x00: disk offset of the region in bytes.</param>
/// <param name="Length">+0x08: length of the region in bytes.</param>
internal readonly record struct DriveRegion(ulong Offset, ulong Length)
{
    /// <summary>Size of the decoded entry.</summary>
    public const int Size = 16;
}