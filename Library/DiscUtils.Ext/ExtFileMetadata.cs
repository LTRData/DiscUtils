using System;

namespace DiscUtils.Ext;

/// <summary>Metadata obtained by resolving an exact sequence of ext filename components.</summary>
public sealed class ExtFileMetadata
{
    internal ExtFileMetadata(File file, UnixFileSystemInfo unixInfo)
    {
        UnixInfo = unixInfo;
        Length = file.FileLength;
        CreationTimeUtc = file.CreationTimeUtc;
        LastWriteTimeUtc = file.LastWriteTimeUtc;
        LastAccessTimeUtc = file.LastAccessTimeUtc;
    }

    /// <summary>Gets a detached copy of the inode's Unix metadata for this result.</summary>
    public UnixFileSystemInfo UnixInfo { get; }

    /// <summary>Gets the inode size in bytes.</summary>
    public long Length { get; }

    /// <summary>Gets the UTC birth time, falling back to the inode change time when unavailable.</summary>
    public DateTime CreationTimeUtc { get; }

    /// <summary>Gets the UTC modification time.</summary>
    public DateTime LastWriteTimeUtc { get; }

    /// <summary>Gets the UTC access time.</summary>
    public DateTime LastAccessTimeUtc { get; }
}
