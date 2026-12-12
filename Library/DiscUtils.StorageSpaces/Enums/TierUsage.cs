namespace DiscUtils.StorageSpaces.Enums;

/// <summary>
///     Usage of a tier (a field of the tier record; <c>MSFT_StorageTier.Usage</c> numbering). The tiers of child spaces carry 4, 6 and 7 for DRT, VDT and
///     cache-lines children (WIN2025 fixtures).
/// </summary>
internal enum TierUsage : uint
{
    /// <summary>Data.</summary>
    Data = 1,

    /// <summary>Read cache.</summary>
    ReadCache = 2,

    /// <summary>Cache log.</summary>
    CacheLog = 3,

    /// <summary>Dirty-region tracking (the tier of a <see cref="SpaceUsage.DirtyRegionTracking" /> child; fixtures).</summary>
    DirtyRegionTracking = 4,

    /// <summary>Stripe-state tracking.</summary>
    StripeStateTracking = 5,

    /// <summary>Valid-data tracking (the tier of a <see cref="SpaceUsage.ValidDataTracking" /> child; fixtures).</summary>
    ValidDataTracking = 6,

    /// <summary>Cache lines (the tier of a <see cref="SpaceUsage.CacheLines" /> child; fixtures).</summary>
    CacheLines = 7
}