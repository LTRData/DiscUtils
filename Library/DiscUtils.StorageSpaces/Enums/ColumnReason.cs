namespace DiscUtils.StorageSpaces.Enums;

/// <summary>Reason for a column state (a byte of the column record, as stored), as MSFT_PhysicalExtent.OperationalDetails shows it.</summary>
internal enum ColumnReason : byte
{
    /// <summary>Unknown.</summary>
    Unknown = 0,

    /// <summary>Missing.</summary>
    Missing = 1,

    /// <summary>Failure.</summary>
    Failure = 2,

    /// <summary>I/O error.</summary>
    IoError = 3,

    /// <summary>Hardware error.</summary>
    HardwareError = 4,

    /// <summary>Regeneration write error.</summary>
    RegenerationWriteError = 5,

    /// <summary>Retired.</summary>
    Retired = 6,

    /// <summary>New.</summary>
    New = 7,

    /// <summary>Regeneration read error.</summary>
    RegenerationReadError = 8
}