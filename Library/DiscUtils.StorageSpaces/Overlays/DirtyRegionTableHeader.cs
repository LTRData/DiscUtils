using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using DiscUtils.Internal;
#if !NET8_0_OR_GREATER
using DiscUtils.StorageSpaces.Compat;
#endif

namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>
///     One copy of the dirty-region table (the DRT header, little-endian; checked as Windows checks it when it loads the table).
///     <para>
///         Layout: +0x00 u64 signature "SPACEDRT", +0x08 u64 sequence, +0x10 u32 region count (at most 0x3FD), +0x14 u32 CRC-32 of the
///         24 + 8 × count bytes with this field zeroed, +0x18 u64 region indices. A copy is 0x2000 bytes.
///     </para>
/// </summary>
internal sealed class DirtyRegionTableHeader
{
    /// <summary>Bytes of one copy (the buffer Windows allocates for the table when it opens the DRT).</summary>
    public const int CopySize = 0x2000;

    /// <summary>Most regions a copy may list (Windows' check of a copy).</summary>
    public const uint MaxCount = 0x3FD;

    /// <summary>"SPACEDRT" read as a little-endian u64.</summary>
    public const ulong ExpectedSignature = 0x5452444543415053;

    private const int FixedSize = 0x18;

    private readonly ulong[] _regions;

    private DirtyRegionTableHeader(ReadOnlySpan<byte> data, uint count)
    {
        Signature = BinaryPrimitives.ReadUInt64LittleEndian(data);
        Sequence = BinaryPrimitives.ReadUInt64LittleEndian(data[0x08..]);
        Count = count;
        Checksum = BinaryPrimitives.ReadUInt32LittleEndian(data[0x14..]);
        _regions = MemoryMarshal.Cast<byte, ulong>(data.Slice(FixedSize, (int)count * 8)).ToArray();

        if (!BitConverter.IsLittleEndian)
        {
            BinaryPrimitives.ReverseEndianness(_regions, _regions);
        }
    }

    /// <summary>+0x00: "SPACEDRT".</summary>
    public ulong Signature { get; }

    /// <summary>+0x08: sequence; the valid copy with the highest one wins.</summary>
    public ulong Sequence { get; }

    /// <summary>+0x10: number of region indices.</summary>
    public uint Count { get; }

    /// <summary>+0x14: CRC-32 (IEEE) of the 24 + 8 × <see cref="Count" /> bytes with this field zeroed.</summary>
    public uint Checksum { get; }

    /// <summary>+0x18: region indices (slab offset &gt;&gt; log2 of the pool slab size).</summary>
    public ReadOnlySpan<ulong> Regions => _regions;

    /// <summary>Validates a copy as Windows does: signature, count ≤ 0x3FD, length and CRC.</summary>
    public static bool TryParse(ReadOnlySpan<byte> data, [NotNullWhen(true)] out DirtyRegionTableHeader? header)
    {
        header = null;

        if (data.Length < FixedSize || BinaryPrimitives.ReadUInt64LittleEndian(data) != ExpectedSignature)
        {
            return false;
        }

        var count = BinaryPrimitives.ReadUInt32LittleEndian(data[0x10..]);

        if (count > MaxCount)
        {
            return false;
        }

        var length = FixedSize + ((int)count * 8);

        if (data.Length < length)
        {
            return false;
        }

        var crc = new Crc32LittleEndian(Crc32Algorithm.Common);
        crc.Process(data[..0x14]);
        crc.Process([0, 0, 0, 0]);
        crc.Process(data[FixedSize..length]);

        if (crc.Value != BinaryPrimitives.ReadUInt32LittleEndian(data[0x14..]))
        {
            return false;
        }

        header = new DirtyRegionTableHeader(data, count);
        return true;
    }
}