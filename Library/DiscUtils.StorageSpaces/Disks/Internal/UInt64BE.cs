#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value
using System.Buffers.Binary;

namespace DiscUtils.StorageSpaces.Disks.Internal;

/// <summary>A big-endian <see cref="ulong" /> as stored.</summary>
internal readonly struct UInt64BE
{
    private readonly ulong _stored;

    /// <summary>The value.</summary>
    public ulong Value => BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(_stored) : _stored;
}