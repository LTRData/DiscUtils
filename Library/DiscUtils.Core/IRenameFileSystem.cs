using System;

namespace DiscUtils;

/// <summary>Mutually exclusive modes for an atomic namespace operation.</summary>
[Flags]
public enum RenameOptions
{
    /// <summary>Move the entry, replacing a compatible destination if present.</summary>
    None = 0,
    /// <summary>Fail atomically if any destination entry exists, even an alias.</summary>
    NoReplace = 1,
    /// <summary>Swap two existing entries atomically.</summary>
    Exchange = 2
}

/// <summary>Outcome of a rename. Every refusal leaves the filesystem and handles unchanged.</summary>
public enum RenameResult
{
    /// <summary>Reserved for an unknown outcome. Providers must never return this value.</summary>
    Unknown = 0,

    /// <summary>The namespace changed atomically.</summary>
    Success = 1,

    /// <summary>The operation succeeded without changing either binding.</summary>
    NoChange = 2,

    /// <summary>A required entry or parent is missing.</summary>
    NotFound = 3,

    /// <summary>The no-replace destination already exists.</summary>
    DestinationExists = 4,

    /// <summary>A directory was required at a path component or destination.</summary>
    NotDirectory = 5,

    /// <summary>A non-directory would replace a directory.</summary>
    IsDirectory = 6,

    /// <summary>The destination directory contains entries.</summary>
    DirectoryNotEmpty = 7,

    /// <summary>The options or move are invalid, including a directory cycle.</summary>
    InvalidArgument = 8,

    /// <summary>The requested semantics are unavailable.</summary>
    Unsupported = 9,

    /// <summary>A sharing or lifetime conflict prevents the operation.</summary>
    Busy = 10,

    /// <summary>The filesystem is read-only.</summary>
    ReadOnly = 11,

    /// <summary>The provider denied permission.</summary>
    AccessDenied = 12,

    /// <summary>The entries belong to different rename domains.</summary>
    CrossDevice = 13,

    /// <summary>A name or path exceeds provider limits.</summary>
    NameTooLong = 14,

    /// <summary>Insufficient space prevented the operation.</summary>
    NoSpace = 15
}

/// <summary>Optional atomic rename support for files and directories.</summary>
public interface IRenameFileSystem : IFileSystem
{
    /// <summary>Moves or exchanges exact entries in this filesystem in one observable transition.</summary>
    /// <param name="sourcePath">The existing source entry.</param>
    /// <param name="destinationPath">The exact destination entry, including its final name.</param>
    /// <param name="options">One mode. Unknown or combined flags return <see cref="RenameResult.InvalidArgument"/>.</param>
    /// <returns>Inspect both <see cref="RenameResult.Success"/> and <see cref="RenameResult.NoChange"/>.
    /// An ordinary rename between hard links to the same file succeeds without changes.
    /// Advanced modes may return <see cref="RenameResult.Unsupported"/>.</returns>
    /// <remarks>All retained streams must keep their original objects, including displaced targets.
    /// Refuse before mutation if that guarantee cannot be met. Atomic visibility does not imply
    /// crash durability. After an unexpected failure the outcome may require inspection.</remarks>
    /// <exception cref="ArgumentNullException">A path is null.</exception>
    /// <exception cref="ObjectDisposedException">The filesystem has been disposed.</exception>
    /// <exception cref="System.IO.IOException">An unexpected storage failure or uncertain completion.</exception>
    RenameResult Rename(string sourcePath, string destinationPath, RenameOptions options);
}
