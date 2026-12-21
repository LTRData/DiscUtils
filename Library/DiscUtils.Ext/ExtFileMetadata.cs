using System;

namespace DiscUtils.Ext;

/// <summary>A snapshot of the inode resolved by a string or raw ext path.</summary>
public sealed class ExtFileMetadata
{
    internal ExtFileMetadata(File file, UnixFileSystemInfo unixInfo)
    {
        UnixInfo = unixInfo;
        RawUserId = unchecked((uint)unixInfo.UserId);
        RawGroupId = unchecked((uint)unixInfo.GroupId);
        ChangeTimeUtc = file.Inode.ChangeTimeUtc;
        BirthTimeUtc = file.Inode.BirthTimeUtc;
        Length = file.FileLength;
        CreationTimeUtc = file.CreationTimeUtc;
        LastWriteTimeUtc = file.LastWriteTimeUtc;
        LastAccessTimeUtc = file.LastAccessTimeUtc;
    }

    /// <summary>Gets a detached copy of the inode's Unix metadata for this result.</summary>
    public UnixFileSystemInfo UnixInfo { get; }

    /// <summary>Gets the stored 32-bit user ID without host mapping.</summary>
    public uint RawUserId { get; }

    /// <summary>Gets the stored 32-bit group ID without host mapping.</summary>
    public uint RawGroupId { get; }

    /// <summary>Gets the UTC time of the last inode status change.</summary>
    public DateTime ChangeTimeUtc { get; }

    /// <summary>Gets the UTC birth time, or null if the inode does not declare a birth time.</summary>
    public DateTime? BirthTimeUtc { get; }

    /// <summary>Gets the inode size in bytes.</summary>
    public long Length { get; }

    /// <summary>Gets the UTC birth time, falling back to the inode change time when unavailable.</summary>
    public DateTime CreationTimeUtc { get; }

    /// <summary>Gets the UTC modification time.</summary>
    public DateTime LastWriteTimeUtc { get; }

    /// <summary>Gets the UTC access time.</summary>
    public DateTime LastAccessTimeUtc { get; }
}
