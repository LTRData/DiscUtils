namespace DiscUtils.StorageSpaces.Enums;

/// <summary>
///     Usage of a space (a byte of the space record). The public MSFT_VirtualDisk.Usage value is this value + 17 (as the Storage
///     management provider converts it).
/// </summary>
internal enum SpaceUsage : byte
{
    /// <summary>The pool's config space, holding the space config stores.</summary>
    Configuration = 1,

    /// <summary>A top-level data space (a virtual disk).</summary>
    Data = 2,

    /// <summary>Legacy shared log and dirty-region child.</summary>
    Journal = 3,

    /// <summary>Read cache.</summary>
    ReadCache = 4,

    /// <summary>Journal child (log[0]).</summary>
    CacheLog = 5,

    /// <summary>Dirty-region table child.</summary>
    DirtyRegionTracking = 6,

    /// <summary>Stripe-state table child (log[2]).</summary>
    StripeStateTracking = 7,

    /// <summary>Snapshot child.</summary>
    Snapshot = 8,

    /// <summary>Simple (reserve) child.</summary>
    Simple = 9,

    /// <summary>Valid-data table child.</summary>
    ValidDataTracking = 10,

    /// <summary>Write-back cache child.</summary>
    CacheLines = 11
}