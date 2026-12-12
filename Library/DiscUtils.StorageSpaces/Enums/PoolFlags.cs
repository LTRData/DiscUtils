namespace DiscUtils.StorageSpaces.Enums;

/// <summary>
///     Pool record flags (a u16 of the pool record). Windows rejects a record with a bit outside the set its version allows.
/// </summary>
[Flags]
internal enum PoolFlags : ushort
{
    /// <summary>No flags.</summary>
    None = 0,

    /// <summary>Freed extents are zeroed (Windows zeroes an extent when the pool's allocator frees it; a pool setting).</summary>
    ClearOnDeallocate = 0x1,

    /// <summary>
    ///     A user-settable pool attribute (a pool setting) that Windows never acts on; likely EnclosureAwareDefault or
    ///     IsPowerProtected (assumed, not confirmed by a fixture).
    /// </summary>
    UnusedSetting = 0x2,

    /// <summary>Every drive is on a shareable bus (SAS or iSCSI) (Windows sets it when drives are added; read-only).</summary>
    SharedBus = 0x4,

    /// <summary>A rebalance is scheduled (Windows keeps its start time with the pool).</summary>
    RebalanceScheduled = 0x8,

    /// <summary>A rebalance is in progress (set by the first phase of a rebalance).</summary>
    RebalanceInProgress = 0x10
}