namespace DiscUtils.StorageSpaces.Enums;

/// <summary>
///     Fault domain (the space record's fault domain, nested fault domain and scope type fields). The public numbers are the same as
///     the Storage management provider's. As a scope type it says which drive id the scope GUIDs are, as the pool's allocator matches
///     them when it picks a drive: the drive id, the drive's enclosure id or its node id; 4 and 5 are assumed, not confirmed by a fixture.
/// </summary>
internal enum FaultDomainType : uint
{
    /// <summary>None (a scope type of 0: no scope).</summary>
    None = 0,

    /// <summary>Physical disk.</summary>
    PhysicalDisk = 1,

    /// <summary>Storage enclosure.</summary>
    StorageEnclosure = 2,

    /// <summary>Storage scale unit.</summary>
    StorageScaleUnit = 3,

    /// <summary>Storage chassis.</summary>
    StorageChassis = 4,

    /// <summary>Storage rack.</summary>
    StorageRack = 5
}