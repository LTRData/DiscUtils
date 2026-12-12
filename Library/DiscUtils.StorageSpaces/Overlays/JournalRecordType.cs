namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>Type of a journal record (journal record header +0x28, u64; Windows writes 2 for a data record).</summary>
internal enum JournalRecordType : ulong
{
    /// <summary>A control record (the control slots).</summary>
    Control = 1,

    /// <summary>A data record; the forward scan returns only these.</summary>
    Data = 2
}