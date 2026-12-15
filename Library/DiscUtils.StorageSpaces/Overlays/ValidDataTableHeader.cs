using System.Buffers.Binary;
using DiscUtils.StorageSpaces.Overlays.Internal;

namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>
///     The valid-data table header ("SPVDT", 0x60 bytes at offset 0 of the usage 10 child, little-endian), as Windows writes it when it
///     creates the table and reads it when it opens the table.
/// </summary>
internal sealed class ValidDataTableHeader : SlotsHeader
{
    /// <summary>Reads the header from the first sector of the child.</summary>
    public ValidDataTableHeader(ReadOnlySpan<byte> header)
        : base(header)
    {
        GroupSize = BinaryPrimitives.ReadUInt64LittleEndian(header[0x50..]);
        Granule = BinaryPrimitives.ReadUInt32LittleEndian(header[0x58..]);
        GroupCount = BinaryPrimitives.ReadUInt32LittleEndian(header[0x5C..]);
    }

    /// <summary>+0x50, u64: bytes of the space per group (span); a size Windows takes from the parent space when it creates the table.</summary>
    public ulong GroupSize { get; }

    /// <summary>+0x58, u32: bytes per bitmap bit (the device's granule).</summary>
    public uint Granule { get; }

    /// <summary>+0x5C, u32: groups in the space when created (space size / <see cref="GroupSize" />). Windows does not read it back.</summary>
    public uint GroupCount { get; }

    /// <summary>Granules (bitmap bits) per group.</summary>
    public ulong GranulesPerGroup => Granule == 0 ? 0 : GroupSize / Granule;

    /// <summary>The largest entry: a raw bitmap of a whole group, ((granules + 7) / 8 + 19) &amp; ~7.</summary>
    public uint LargestEntry => (uint)((((GranulesPerGroup + 7) >> 3) + 19) & ~7ul);

    /// <summary>
    ///     The checks Windows makes when it opens the table that do not need the device: a non-zero granule and group, at most 2^32 granules
    ///     per group, and the slot and checkpoint layout. Windows also requires the granule to equal its device's, and the group size to be at
    ///     most a size it takes from the parent space at run time; a reader has neither.
    /// </summary>
    public bool IsValid(uint sectorSize) => Granule != 0 && GroupSize != 0 && GranulesPerGroup is > 0 and <= uint.MaxValue && IsLayoutValid(sectorSize, LargestEntry);
}