namespace DiscUtils.StorageSpaces.Enums;

/// <summary>
///     Extent flags (a u16 of the extent record). Windows rejects a record with a bit outside the set its version allows.
/// </summary>
[Flags]
internal enum ExtentFlags : ushort
{
    /// <summary>No flags.</summary>
    None = 0,

    /// <summary>The copy is stale (Windows marks the column <see cref="ColumnState.StaleMetadata" />).</summary>
    Stale = 0x1,

    /// <summary>The owner id is a tier record id, not a space record id.</summary>
    Tiered = 0x4
}