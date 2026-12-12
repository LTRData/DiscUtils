using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using DiscUtils.Internal;
using DiscUtils.StorageSpaces.Enums;

namespace DiscUtils.StorageSpaces.Disks;

/// <summary>
///     The drive header at the start of the Spaces partition (512 bytes of the first sector), decoded as Windows decodes it with its
///     drive header field table (Windows Server 2025 and the 2028 preview).
///     <para>
///         Layout: +0x00 "SPACEDB ", +0x08 u16 version 1–3, +0x0A u16 size 0x200, +0x0C u32 CRC-32 of the 512 bytes with this field
///         zeroed, then the version's fields from +0x10, big-endian (<see cref="Layout" />).
///     </para>
/// </summary>
internal sealed class DriveHeader
{
    /// <summary>Bytes of the header (the rest of the sector is unused).</summary>
    public const int Size = 0x200;

    /// <summary>Offset of the version's fields.</summary>
    private const int FieldsOffset = 0x10;

    private DriveHeader(ushort version, uint checksum, DriveHeaderLayout layout)
    {
        Version = version;
        Checksum = checksum;
        Layout = layout;
    }

    private static ReadOnlySpan<byte> Signature => "SPACEDB "u8;

    /// <summary>+0x08: header version (1 for config versions 1–8, 2 for 9–21, 3 for 22 and later).</summary>
    public ushort Version { get; }

    /// <summary>+0x0C: CRC-32 (IEEE) of the 512 bytes with this field zeroed.</summary>
    public uint Checksum { get; }

    /// <summary>The fields as this header's version stores them, from +0x10.</summary>
    public DriveHeaderLayout Layout { get; }

    /// <summary>
    ///     Whether the drive holds a copy of the pool store: <see cref="DriveHeaderFlags.HoldsStoreCopy" />, which version 1 does not store
    ///     because every drive of its pools holds one (Windows' decoder sets the flags to 1 for it).
    /// </summary>
    public bool HoldsStoreCopy => Layout switch
    {
        DriveHeaderLayoutV1 => true,
        DriveHeaderLayoutV2To3 v => v.Flags.HasFlag(DriveHeaderFlags.HoldsStoreCopy)
    };

    /// <summary>Validates and decodes a drive header from the first 512 bytes of a Spaces partition.</summary>
    public static bool TryParse(ReadOnlySpan<byte> sector, [NotNullWhen(true)] out DriveHeader? header)
    {
        header = null;

        if (sector.Length < Size || !sector.StartsWith(Signature))
        {
            return false;
        }

        var version = BinaryPrimitives.ReadUInt16BigEndian(sector[0x08..]);
        var size = BinaryPrimitives.ReadUInt16BigEndian(sector[0x0A..]);
        var stored = BinaryPrimitives.ReadUInt32BigEndian(sector[0x0C..]);

        if (size != Size || stored != Crc(sector[..Size]) || !DriveHeaderLayout.TryRead(version, sector[FieldsOffset..Size], out var layout))
        {
            return false;
        }

        header = new DriveHeader(version, stored, layout);
        return true;
    }

    /// <summary>CRC-32 of a 512-byte header with its checksum field (+0x0C) taken as zero.</summary>
    internal static uint Crc(ReadOnlySpan<byte> header)
    {
        var crc = new Crc32LittleEndian(Crc32Algorithm.Common);
        crc.Process(header[..0x0C]);
        crc.Process([0, 0, 0, 0]);
        crc.Process(header[0x10..]);
        return crc.Value;
    }
}