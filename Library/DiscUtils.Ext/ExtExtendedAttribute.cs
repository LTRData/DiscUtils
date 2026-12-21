using System;

#nullable enable

namespace DiscUtils.Ext;

/// <summary>A stored ext attribute snapshot, independent of the filesystem lifetime.</summary>
/// <remarks>Values are uninterpreted disk bytes, including for ACLs. No access checks are applied.</remarks>
public sealed class ExtExtendedAttribute
{
    private readonly ReadOnlyMemory<byte> _name;
    private readonly ReadOnlyMemory<byte> _value;

    internal ExtExtendedAttribute(byte index, ReadOnlyMemory<byte> name, ReadOnlyMemory<byte> value, bool external)
    {
        NameIndex = index;
        _name = name;
        _value = value;
        IsExternal = external;
    }

    /// <summary>Gets the stored namespace index, including unknown indexes.</summary>
    public byte NameIndex { get; }

    /// <summary>Gets whether the entry resides in an external attribute block.</summary>
    public bool IsExternal { get; }

    /// <summary>Gets the stored value length in bytes.</summary>
    public int ValueLength => _value.Length;

    /// <summary>Returns a copy of the literal suffix without a namespace prefix.</summary>
    public byte[] GetNameBytes() => _name.ToArray();

    /// <summary>Returns a copy of the stored value, which may be empty.</summary>
    public byte[] GetValueBytes() => _value.ToArray();
}