namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>Kind of a journal data record: the first byte of its header data (as the replay at open reads it).</summary>
internal enum JournalRecordKind : byte
{
    /// <summary>Not a kind.</summary>
    None = 0,

    /// <summary>
    ///     Data element whose column field is column × copies (written when the striping layer logs a write while a pool-level value Windows holds at run time,
    ///     not stored in the pool record, is at most 8).
    /// </summary>
    Data = 1,

    /// <summary>Journaled parity (log[1]); the striping layer replays it to home and it adds nothing to a data read.</summary>
    Parity = 2,

    /// <summary>Row-valid bitmaps (the journal's bitmap blocks); the last one is read after the scan.</summary>
    Bitmap = 3,

    /// <summary>Checkpoint (a journal checkpoint); written with <see cref="JournalRecordFlags.Checkpoint" />.</summary>
    Checkpoint = 5,

    /// <summary>Data element whose column field is the column itself (when that pool-level value is above 8).</summary>
    DataColumn = 6
}