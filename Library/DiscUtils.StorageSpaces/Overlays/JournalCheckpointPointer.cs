using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>
///     Where a checkpoint record is (part of the host info): +0 LSN, +8 u32 header bytes of its entry (where the payload starts), +12 u32
///     payload length (40 bytes per element).
/// </summary>
/// <param name="Lsn">+0: the checkpoint record's LSN.</param>
/// <param name="HeaderBytes">+8: header sectors × sector size of its entry.</param>
/// <param name="Length">+12: payload length.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct JournalCheckpointPointer(JournalLsn Lsn, uint HeaderBytes, uint Length)
{
    /// <summary>Bytes of the pointer.</summary>
    public const int Size = 16;

    /// <summary>Parses a pointer.</summary>
    public JournalCheckpointPointer(ReadOnlySpan<byte> data)
        : this(new JournalLsn(BinaryPrimitives.ReadUInt64LittleEndian(data)), BinaryPrimitives.ReadUInt32LittleEndian(data[8..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[12..])) { }
}