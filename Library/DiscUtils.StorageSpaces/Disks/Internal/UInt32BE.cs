#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value
using System.Buffers.Binary;

namespace DiscUtils.StorageSpaces.Disks.Internal;

/// <summary>A big-endian <see cref="uint" /> as stored.</summary>
internal readonly struct UInt32BE
{
    private readonly uint _stored;

    /// <summary>The value.</summary>
    public uint Value => BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(_stored) : _stored;
}