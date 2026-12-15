namespace DiscUtils.StorageSpaces.Enums;

/// <summary>
///     Media type (a field of the drive, space and tier records), as the metadata stores it. The Storage management provider converts these
///     values for the public <c>MSFT_PhysicalDisk.MediaType</c> (noted per member).
/// </summary>
public enum MediaType : uint
{
    /// <summary>Unspecified; a space allocates on any media.</summary>
    Unspecified = 0,

    /// <summary>HDD (public 3).</summary>
    Hdd = 1,

    /// <summary>SSD (public 4).</summary>
    Ssd = 2,

    /// <summary>Journal-only allocation (the name is assumed; seen only in older pools).</summary>
    Journal = 3,

    /// <summary>SCM (public 5).</summary>
    Scm = 4,

    /// <summary>A child or internal space (the name is assumed; seen only in older pools).</summary>
    Child = 5
}