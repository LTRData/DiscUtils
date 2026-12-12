namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>Flags of a journal data record: the second byte of its header data.</summary>
[Flags]
internal enum JournalRecordFlags : byte
{
    /// <summary>No flag.</summary>
    None = 0,

    /// <summary>The forward scan skips the record whatever its kind (checkpoints carry it).</summary>
    Checkpoint = 0x1
}