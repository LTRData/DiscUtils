using DiscUtils.Streams;

namespace DiscUtils.Ext;

/// <summary>A stored ext directory name and its inode number, independent of filename decoding.</summary>
/// <remarks>Enumeration does not resolve the inode or guarantee that a lookup can reach it.</remarks>
public sealed class ExtDirectoryEntry
{
    private readonly string _key;

    internal ExtDirectoryEntry(string key, uint inode)
    {
        _key = key;
        Inode = inode;
    }

    /// <summary>Gets the one-based inode number recorded in the directory.</summary>
    public long Inode { get; }

    /// <summary>Returns a fresh copy of the exact filename bytes without padding or a terminator.</summary>
    /// <remarks>These bytes may include host path separators or other unsafe extraction characters.</remarks>
    public byte[] GetNameBytes() => EncodingUtilities.GetLatin1Encoding().GetBytes(_key);
}
