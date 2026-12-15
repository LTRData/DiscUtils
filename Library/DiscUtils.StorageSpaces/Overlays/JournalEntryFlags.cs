namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>Flags of a journal entry header (entry header +0x38).</summary>
[Flags]
internal enum JournalEntryFlags : uint
{
    /// <summary>No flag.</summary>
    None = 0,

    /// <summary>The payload sectors carry fix-ups (Windows sets it when it encodes the payload); Windows requires it to decode the payload.</summary>
    PayloadFixups = 0x1,

    /// <summary>The header sectors carry fix-ups (Windows sets it when it encodes the header); Windows requires it to decode the header.</summary>
    HeaderFixups = 0x2
}