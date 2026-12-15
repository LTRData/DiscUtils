namespace DiscUtils.StorageSpaces;

/// <summary>
///     The state of a structure a space reads through or past: its write journal, its dirty-region table or its write-back cache. Each lives in a
///     child space of the space.
/// </summary>
public enum StorageSpaceOverlayState
{
    /// <summary>The space has no such structure.</summary>
    None = 0,

    /// <summary>The structure loaded and holds nothing that is not yet in the space's own data.</summary>
    Clean = 1,

    /// <summary>
    ///     The structure loaded and holds data or state not yet written back (logged writes, dirty regions, or a cache Windows did not shut down
    ///     cleanly); reads apply it.
    /// </summary>
    Dirty = 2,

    /// <summary>The child space exists but its content did not load; reads go past it to the space's own data.</summary>
    NotLoaded = 3
}
