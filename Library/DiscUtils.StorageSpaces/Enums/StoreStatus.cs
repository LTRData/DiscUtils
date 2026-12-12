namespace DiscUtils.StorageSpaces.Enums;

/// <summary>Status of a metadata store copy (store header +0x30, u16).</summary>
internal enum StoreStatus : ushort
{
    /// <summary>Invalid copy.</summary>
    Invalid = 0,

    /// <summary>Stable.</summary>
    Stable = 1,

    /// <summary>A commit has begun: sequence A is effective.</summary>
    CommitBegun = 2,

    /// <summary>A commit is done: sequence B is effective.</summary>
    CommitDone = 3,

    /// <summary>Rolling back.</summary>
    Rollback = 4,

    /// <summary>Resynchronising (in memory only); never loaded.</summary>
    Resyncing = 5
}