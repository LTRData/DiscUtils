using System;
using System.Collections.Generic;
using System.IO;
using DiscUtils.Internal;
using DiscUtils.Streams;

namespace DiscUtils.Ext;

/// <summary>Collects the distinct logical leaves of one indexed directory before any names are decoded.</summary>
internal sealed class Htree(SuperBlock superBlock, uint inodeNumber, long blockCount, uint seed)
{
    private readonly HashSet<uint> nodes = new();

    // Preserve logical file order, even when the index references a leaf more than once.
    internal SortedSet<uint> Leaves { get; } = new();

    /// <summary>
    /// False requests one complete legacy scan. Never convert an I/O or integrity error to a restart.
    /// LARGEDIR is unsupported, so the root can point through at most one interior level.
    /// </summary>
    internal bool TryRead(IBuffer content, byte[] buffer)
    {
        var size = (int)superBlock.BlockSize;
        content.ReadExactly(0, buffer, 0, size);
        var data = buffer.AsSpan(0, size);
        if (!ReadIndex(data, 0))
        {
            return false;
        }

        foreach (var node in nodes)
        {
            content.ReadExactly((long)node * size, buffer, 0, size);
            if (!ReadIndex(data, node))
            {
                return false;
            }
        }

        return true;
    }

    private bool ReadIndex(ReadOnlySpan<byte> data, uint block)
    {
        var checksum = superBlock.HasMetadataChecksum;
        var offset = 8;
        var interior = false;
        var shortened = false;
        if (block == 0)
        {
            var parent = EndianUtilities.ToUInt32LittleEndian(data[12..]);
            var length = EndianUtilities.ToUInt16LittleEndian(data[16..]);
            shortened = length != data.Length - 12;
            if (EndianUtilities.ToUInt32LittleEndian(data) != inodeNumber
                || DirectoryRecord.RecordLength(data) != 12 || data[6] != 1 || data[8] != '.'
                || parent == 0 || parent > superBlock.InodesCount
                || data[18] != 2 || data[20] != '.' || data[21] != '.'
                || (shortened && (checksum || length != data.Length - 16 || EndianUtilities.ToUInt32LittleEndian(data[^4..]) != 0)))
            {
                throw Invalid(block, "dot records");
            }

            var infoLength = data[29];
            if (infoLength < 8 || (checksum && (infoLength != 8 || EndianUtilities.ToUInt32LittleEndian(data[24..]) != 0)))
            {
                throw Invalid(block, "root information");
            }

            offset = 24 + infoLength;
            interior = data[30] == 1;
        }
        else if (!IsNode(data))
        {
            throw Invalid(block, "interior record");
        }

        var limit = EndianUtilities.ToUInt16LittleEndian(data[offset..]);
        var count = EndianUtilities.ToUInt16LittleEndian(data[(offset + 2)..]);
        var capacity = (data.Length - offset - (checksum ? 8 : 0)) / 8;
        var used = offset + (8 * count);
        if (shortened && used > data.Length - 4)
        {
            throw Invalid(block, "short root record");
        }

        if (limit != capacity || count == 0 || count > limit)
        {
            return Restart(block, "capacity or count");
        }

        if (checksum && !ChecksumMatches(data, used, seed))
        {
            throw Invalid(block, "checksum");
        }

        if (block == 0 && (data[28] > 2 || (data[31] & 1) != 0 || data[30] > 1))
        {
            return Restart(block, "hash mode or depth");
        }

        // Slot zero holds limit/count in place of its hash. The low hash bit
        // marks continuation, so equal boundaries must still visit every child.
        var previous = 0u;
        for (var pos = offset; pos < used; pos += 8)
        {
            if (pos != offset)
            {
                var hash = EndianUtilities.ToUInt32LittleEndian(data[pos..]);
                if (hash < previous)
                {
                    return Restart(block, "decreasing hash boundary");
                }

                previous = hash;
            }

            var child = EndianUtilities.ToUInt32LittleEndian(data[(pos + 4)..]) & 0x0fffffff;
            if (child == 0 || child == block)
            {
                return Restart(block, "cycle");
            }

            if (child >= blockCount)
            {
                throw Invalid(block, $"child {child} outside directory");
            }

            if (interior)
            {
                if (!nodes.Add(child))
                {
                    throw Invalid(block, $"repeated node {child}");
                }
            }
            else
            {
                if (nodes.Contains(child))
                {
                    throw Invalid(block, $"node {child} used as leaf");
                }

                Leaves.Add(child);
            }
        }

        return true;
    }

    private bool Restart(uint block, string reason)
        => superBlock.HasMetadataChecksum ? throw Invalid(block, reason) : false;

    private IOException Invalid(uint block, string reason)
        => new($"Invalid ext directory index in inode {inodeNumber} at block {block} ({(block == 0 ? "root" : "node")}): {reason}");

    internal static bool IsNode(ReadOnlySpan<byte> data)
        => EndianUtilities.ToUInt32LittleEndian(data) == 0
        && DirectoryRecord.RecordLength(data) == data.Length
        && EndianUtilities.ToUInt16LittleEndian(data[6..]) == 0;

    // The validated capacity places the tail at the end of the block. The
    // reserve word is covered as stored, even when left over from a leaf tail.
    internal static bool ChecksumMatches(ReadOnlySpan<byte> data, int used, uint seed)
    {
        var checksum = Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, seed, data[..used]);
        Span<byte> tail = stackalloc byte[8];
        data[^8..^4].CopyTo(tail);
        tail[4..].Clear();
        return Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, checksum, tail)
            == EndianUtilities.ToUInt32LittleEndian(data[^4..]);
    }
}
