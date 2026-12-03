namespace DiscUtils.DeduplicationRole.Reparse.Enums;

/// <summary>
///     How a deduplicated file records what was recalled since its optimization (<see cref="DedupFileEntry" /> property 6). Windows Server 2025
///     accepts only 0 and 2.
/// </summary>
internal enum DedupBitmapType : uint
{
    /// <summary>The "RbRp" recall bitmap (<see cref="DedupRecallBitmap" />); every Server 2025 NTFS lab file.</summary>
    Normal = 0,

    /// <summary>Refused by the filter.</summary>
    Snapshot = 1,

    /// <summary>The stub's own allocation tells the recalled ranges and RbRp is not used; every ReFS lab file.</summary>
    FileSystem = 2
}