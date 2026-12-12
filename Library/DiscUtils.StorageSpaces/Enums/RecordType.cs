namespace DiscUtils.StorageSpaces.Enums;

/// <summary>Type of a metadata store record (record header +0x00, u8). No other types exist: Windows rejects any other when it loads the store.</summary>
internal enum RecordType : byte
{
    /// <summary>The pool.</summary>
    Pool = 1,

    /// <summary>A physical disk.</summary>
    Drive = 2,

    /// <summary>A space: a virtual disk or one of its child spaces.</summary>
    Space = 3,

    /// <summary>An allocation of a space's column copy on a drive.</summary>
    Extent = 4,

    /// <summary>The state of an unhealthy column; only in space config stores.</summary>
    Column = 5,

    /// <summary>A storage tier.</summary>
    Tier = 6,

    /// <summary>The drives holding store copies (config version 11 and later).</summary>
    Metadata = 7
}
