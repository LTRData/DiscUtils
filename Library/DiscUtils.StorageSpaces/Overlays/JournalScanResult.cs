namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>What <see cref="JournalLog.Scan" /> found at an LSN (the outcomes of Windows' forward scan).</summary>
internal enum JournalScanResult
{
    /// <summary>The entry is not valid (or not readable) and the copy is not near the ring end: the log ends here on this copy.</summary>
    Error,

    /// <summary>A data record (type 2).</summary>
    Data,

    /// <summary>Status 261: another record type, or an invalid entry near the ring end (the writer wrapped); continue at the next LSN.</summary>
    Skip
}