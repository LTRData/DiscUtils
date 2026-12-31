using System;
using System.IO;
using DiscUtils.Internal;
using DiscUtils.Streams;

namespace DiscUtils.Ext;

/// <summary>Meaning of a stored ext multiple mount protection sequence.</summary>
public enum ExtMultiMountProtectionSequenceKind
{
    /// <summary>The record contains the clean unmount marker.</summary>
    Clean,

    /// <summary>An ordinary counter value, which can remain after a writer has stopped.</summary>
    Ordinary,

    /// <summary>The record contains the filesystem checker marker.</summary>
    FileSystemCheck,

    /// <summary>The value is outside the counter range and is not a recognized marker.</summary>
    Unknown
}

/// <summary>A snapshot of an ext multiple mount protection (MMP) record.</summary>
/// <remarks>
/// The snapshot remains usable after filesystem disposal. A single observation cannot
/// establish current ownership, journal consistency or whether writing would be safe.
/// </remarks>
public sealed class ExtMultiMountProtectionInfo
{
    internal const int RecordSize = 1024;

    internal ExtMultiMountProtectionInfo(SuperBlock sb, long block, ReadOnlySpan<byte> record)
    {
        if (EndianUtilities.ToUInt32LittleEndian(record) != 0x004D4D50)
        {
            throw new IOException($"Invalid ext MMP magic at block {block}");
        }

        // The checksum covers the fixed record including padding, up to but
        // excluding the checksum itself, even on larger filesystem blocks.
        const int checksumOffset = RecordSize - sizeof(uint);
        if (sb.HasMetadataChecksum &&
            (Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, sb.ChecksumSeed, record[..checksumOffset])
                != EndianUtilities.ToUInt32LittleEndian(record[checksumOffset..])))
        {
            throw new IOException($"Invalid ext MMP checksum at block {block}");
        }

        BlockNumber = block;
        UpdateIntervalSeconds = sb.MultiMountProtectionInterval;
        Sequence = EndianUtilities.ToUInt32LittleEndian(record[4..]);
        LastUpdateSeconds = EndianUtilities.ToUInt64LittleEndian(record[8..]);
        CheckIntervalSeconds = EndianUtilities.ToUInt16LittleEndian(record[0x70..]);
        ChecksumVerified = sb.HasMetadataChecksum;
    }

    /// <summary>Filesystem block containing the record, in units of <see cref="ExtFileSystem.ClusterSize"/>.</summary>
    public long BlockNumber { get; }

    /// <summary>Raw update interval from the superblock, in seconds.</summary>
    public ushort UpdateIntervalSeconds { get; }

    /// <summary>Raw check interval from the MMP record, in seconds.</summary>
    public ushort CheckIntervalSeconds { get; }

    /// <summary>Stored sequence value, including any marker or unknown value.</summary>
    public uint Sequence { get; }

    /// <summary>Classification of the stored sequence without inferring live activity.</summary>
    public ExtMultiMountProtectionSequenceKind SequenceKind => Sequence switch
    {
        0xFF4D4D50 => ExtMultiMountProtectionSequenceKind.Clean,
        0xE24D4D50 => ExtMultiMountProtectionSequenceKind.FileSystemCheck,
        <= 0xE24D4D4F => ExtMultiMountProtectionSequenceKind.Ordinary,
        _ => ExtMultiMountProtectionSequenceKind.Unknown
    };

    /// <summary>Raw last update timestamp in seconds since the Unix epoch.</summary>
    public ulong LastUpdateSeconds { get; }

    /// <summary>True if the record checksum was verified. False if metadata checksums are disabled.</summary>
    public bool ChecksumVerified { get; }
}