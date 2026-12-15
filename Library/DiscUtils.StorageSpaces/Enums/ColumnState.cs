namespace DiscUtils.StorageSpaces.Enums;

/// <summary>State of a column copy (a byte of the column record, as stored), as MSFT_PhysicalExtent.OperationalStatus shows it.</summary>
internal enum ColumnState : byte
{
    /// <summary>Unknown; Windows reads a stored 0 as <see cref="StaleMetadata" />.</summary>
    Unknown = 0,

    /// <summary>Active.</summary>
    Active = 1,

    /// <summary>Lost communication (drive missing).</summary>
    LostCommunication = 2,

    /// <summary>Stale metadata.</summary>
    StaleMetadata = 3,

    /// <summary>Needs reallocation.</summary>
    NeedReallocation = 4,

    /// <summary>Needs regeneration.</summary>
    NeedRegeneration = 5,

    /// <summary>Regenerating.</summary>
    Regenerating = 6,

    /// <summary>Not allocated.</summary>
    NotAllocated = 7,

    /// <summary>Pending deletion.</summary>
    PendingDeletion = 8
}