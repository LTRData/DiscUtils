namespace DiscUtils.StorageSpaces.Enums;

/// <summary>Record header flags (record header +0x04, u16), applied against the store status when Windows loads the store.</summary>
[Flags]
internal enum RecordFlags : ushort
{
    /// <summary>No flags.</summary>
    None = 0,

    /// <summary>Written by a commit that has not finished: dropped when the store status is <see cref="StoreStatus.CommitDone" />.</summary>
    Superseded = 0x1,

    /// <summary>Part of the commit in progress: kept only when the store status is <see cref="StoreStatus.CommitDone" />.</summary>
    Committing = 0x2
}