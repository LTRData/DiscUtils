namespace DiscUtils.StorageSpaces;

/// <summary>
///     Why copies of a space's columns are not read (<see cref="StorageSpace.CopyFaults" />, and <see cref="StorageSpace.OverlayCopyFaults" /> for
///     its journal and cache children): the causes found across the allocated slabs, by the test the reads themselves use. A space whose
///     <see cref="StorageSpace.Status" /> is not healthy has at least one in either.
/// </summary>
[Flags]
public enum StorageSpaceCopyFaults : uint
{
    /// <summary>Every copy is read.</summary>
    None = 0,

    /// <summary>The drive holding a copy is not among the disks given (it is missing).</summary>
    DriveMissing = 0x1,

    /// <summary>A copy's extent is marked stale: it missed writes, so Windows does not read it.</summary>
    StaleExtent = 0x2,

    /// <summary>A copy's column has a column record (its state is not active, for example lost communication or stale metadata).</summary>
    ColumnNotActive = 0x4,

    /// <summary>An extent names a drive the pool does not list.</summary>
    DriveNotInPool = 0x8,

    /// <summary>A copy's extent lies outside its drive's regions.</summary>
    OutsideDriveRegions = 0x10,

    /// <summary>A journal, cache or valid-data child of the space did not load, so the space is read without it.</summary>
    OverlayNotLoaded = 0x20,

    /// <summary>
    ///     A column copy has no extent in a slab where another copy of the column has one. In a pool that lost a member while online, Windows
    ///     recorded the replacement under a copy number above the space's copy count, which is not read.
    /// </summary>
    CopyWithoutExtent = 0x40,

    /// <summary>A fixed slab or an entire column of an allocated slab has no extent.</summary>
    MissingAllocation = 0x80
}
