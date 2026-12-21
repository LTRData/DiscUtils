using System;

#nullable enable

namespace DiscUtils.Ext;

/// <summary>A stored ext attribute name and its declared storage, independent of filesystem lifetime.</summary>
/// <remarks>Enumeration validates the containing table. A referenced value inode is checked only on retrieval.</remarks>
public sealed class ExtExtendedAttributeInfo
{
    // An opaque token identifies a mount without keeping its filesystem or stream alive.
    internal object Mount { get; }

    internal uint Owner { get; }

    internal ReadOnlyMemory<byte> Name { get; }

    internal ReadOnlyMemory<byte> LocalValue { get; }

    internal uint Hash { get; }

    internal ExtExtendedAttributeInfo(object mount, uint owner, bool external,
        (byte Index, ReadOnlyMemory<byte> Name, ReadOnlyMemory<byte> Value, uint Target, int Size, uint Hash) entry)
    {
        Mount = mount;
        Owner = owner;
        IsExternal = external;
        NameIndex = entry.Index;
        Name = entry.Name;
        LocalValue = entry.Value;
        ValueInodeNumber = entry.Target == 0 ? null : entry.Target;
        ValueLength = entry.Size;
        Hash = entry.Hash;
    }

    /// <summary>Gets the stored namespace index, including unknown indexes.</summary>
    public byte NameIndex { get; }

    /// <summary>Gets whether the entry itself resides in an external attribute block.</summary>
    public bool IsExternal { get; }

    /// <summary>Gets the declared value length in bytes.</summary>
    public int ValueLength { get; }

    /// <summary>Gets the unverified value inode number, or null for a value stored with the entry.</summary>
    public uint? ValueInodeNumber { get; }

    /// <summary>Returns a copy of the literal suffix without a namespace prefix.</summary>
    public byte[] GetNameBytes() => Name.ToArray();
}