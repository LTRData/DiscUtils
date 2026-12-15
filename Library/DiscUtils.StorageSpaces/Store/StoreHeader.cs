using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using DiscUtils.StorageSpaces.Disks;
using DiscUtils.StorageSpaces.Enums;
using DiscUtils.Streams;

namespace DiscUtils.StorageSpaces.Store;

/// <summary>
///     The header of a metadata store copy (512 bytes at store offset 0, as Windows decodes it). The pool store follows the drive header; each space's config store lives in the
///     config space. Big-endian.
///     <para>
///         Layout: +0x00 "SDBC    ", +0x08 u16 version 1, +0x0A u16 size 0x200, +0x0C u32 CRC-32 (field zeroed), +0x10 GUID (pool or space),
///         +0x20 u32 block count, +0x24 u32 block size (64), +0x28 u32 blocks in use (including the 8 header blocks), +0x2C u32, +0x30 u16 status,
///         +0x32 6 bytes, +0x38 u64 sequence A, +0x40 u64 sequence B, +0x48 u64 zero.
///     </para>
/// </summary>
internal sealed class StoreHeader
{
    /// <summary>Block size Windows requires.</summary>
    public const uint RequiredBlockSize = 64;

    /// <summary>Blocks taken by the header (512 bytes): records start at block 8.</summary>
    public const uint HeaderBlocks = 8;

    private StoreHeader(ReadOnlySpan<byte> header)
    {
        Version = BinaryPrimitives.ReadUInt16BigEndian(header[0x08..]);
        Checksum = BinaryPrimitives.ReadUInt32BigEndian(header[0x0C..]);
        Id = EndianUtilities.ToGuidBigEndian(header.Slice(0x10, 16));
        BlockCount = BinaryPrimitives.ReadUInt32BigEndian(header[0x20..]);
        BlockSize = BinaryPrimitives.ReadUInt32BigEndian(header[0x24..]);
        BlocksInUse = BinaryPrimitives.ReadUInt32BigEndian(header[0x28..]);
        Reserved2C = BinaryPrimitives.ReadUInt32BigEndian(header[0x2C..]);
        Status = (StoreStatus)BinaryPrimitives.ReadUInt16BigEndian(header[0x30..]);
        SequenceA = BinaryPrimitives.ReadUInt64BigEndian(header[0x38..]);
        SequenceB = BinaryPrimitives.ReadUInt64BigEndian(header[0x40..]);
        WriteTime = BinaryPrimitives.ReadUInt64BigEndian(header[0x48..]);
    }

    private static ReadOnlySpan<byte> Signature => "SDBC    "u8;

    /// <summary>+0x08: version (1).</summary>
    public ushort Version { get; }

    /// <summary>+0x0C: CRC-32 of the 512 bytes with this field zeroed.</summary>
    public uint Checksum { get; }

    /// <summary>+0x10: pool GUID (pool store) or virtual disk GUID (space config store).</summary>
    public Guid Id { get; }

    /// <summary>+0x20: store size in blocks.</summary>
    public uint BlockCount { get; }

    /// <summary>+0x24: block size (64).</summary>
    public uint BlockSize { get; }

    /// <summary>+0x28: blocks in use, including the 8 header blocks.</summary>
    public uint BlocksInUse { get; }

    /// <summary>+0x2C: reserved (Windows' field table for the header skips it, and Windows zeroes the sector before it writes a header).</summary>
    public uint Reserved2C { get; }

    /// <summary>+0x30: status.</summary>
    public StoreStatus Status { get; }

    /// <summary>+0x38: sequence A.</summary>
    public ulong SequenceA { get; }

    /// <summary>+0x40: sequence B.</summary>
    public ulong SequenceB { get; }

    /// <summary>
    ///     +0x48: when the header was written, as a FILETIME (Windows stores the system time when it writes the header; win2025-tiered:
    ///     2026-12-10 22:48:33 UTC).
    /// </summary>
    public ulong WriteTime { get; }

    /// <summary>
    ///     The effective sequence: B when a commit is done, else A. It is also both sequences after Windows finishes loading the store (status 3:
    ///     A := B; status 2 or 4: B := A), which the read-only reader does not write back.
    /// </summary>
    public ulong EffectiveSequence => Status == StoreStatus.CommitDone ? SequenceB : SequenceA;

    /// <summary>Store size in bytes.</summary>
    public ulong Length => (ulong)BlockCount * BlockSize;

    /// <summary>Validates and decodes a store header.</summary>
    public static bool TryParse(ReadOnlySpan<byte> header, [NotNullWhen(true)] out StoreHeader? store)
    {
        store = null;

        if (header.Length < DriveHeader.Size || !header.StartsWith(Signature)
                                             || BinaryPrimitives.ReadUInt16BigEndian(header[0x0A..]) != DriveHeader.Size
                                             || BinaryPrimitives.ReadUInt32BigEndian(header[0x0C..]) != DriveHeader.Crc(header[..DriveHeader.Size]))
        {
            return false;
        }

        var parsed = new StoreHeader(header);

        if (parsed.Version != 1 || parsed.BlockSize != RequiredBlockSize || parsed.BlocksInUse < HeaderBlocks || parsed.BlocksInUse > parsed.BlockCount)
        {
            return false;
        }

        store = parsed;
        return true;
    }
}