using System.Buffers.Binary;

namespace DiscUtils.StorageSpaces.Disks.Internal;

// Blittable field types for fixed layouts read with MemoryMarshal: each holds the stored bytes and swaps them on read, so a struct of them
// can be read over a buffer in one step. Their fields are only ever filled by that read, so the compiler sees them as never assigned.
#pragma warning disable CS0649

/// <summary>A big-endian <see cref="ushort" /> as stored.</summary>
internal readonly struct UInt16BE
{
    private readonly ushort _stored;

    /// <summary>The value.</summary>
    public ushort Value => BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(_stored) : _stored;
}