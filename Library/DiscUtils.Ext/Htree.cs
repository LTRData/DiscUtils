using System;
using System.Collections.Generic;
using System.IO;
using DiscUtils.Internal;
using DiscUtils.Streams;

namespace DiscUtils.Ext;

/// <summary>Reads either all index slots or just the candidate path and its continuations.</summary>
internal sealed class Htree(SuperBlock superBlock, uint inodeNumber, long blockCount, uint seed)
{
    internal readonly struct Slot(uint hash, uint block)
    {
        internal uint Hash { get; } = hash;
        internal uint Block { get; } = block;
    }

    private Slot[] root;
    private bool interior;
    private int version;

    // Only explicit legacy format conditions can request a restart. A miss never sets this.
    internal bool RequiresScan { get; private set; }

    internal uint Hash(ReadOnlySpan<byte> name)
        => DirectoryHash.Compute(name, version, superBlock.HashSeed).Major;

    internal void ReadRoot(IBuffer content, byte[] buffer, bool lookup)
    {
        root = ReadIndex(content, buffer, default, lookup);
        if (!RequiresScan)
        {
            interior = buffer[30] == 1;
            version = buffer[28] + ((superBlock.Flags & 2) != 0 ? 3 : 0);
        }
    }

    /// <summary>
    /// A null key walks the whole index. Each loop advances by slot, including over repeated
    /// leaves. LARGEDIR is unsupported, so only one interior level is possible.
    /// </summary>
    internal IEnumerable<Slot> Walk(IBuffer content, byte[] buffer, uint? key)
    {
        var nodes = new HashSet<uint>();
        var repeated = new HashSet<uint>();
        if (interior)
        {
            foreach (var slot in root)
            {
                if (!nodes.Add(slot.Block))
                {
                    repeated.Add(slot.Block);
                }
            }
        }

        var first = key.HasValue ? Select(root, key.Value) : 0;
        for (var i = first; i < root.Length; i++)
        {
            var parent = root[i];
            if (i != first && key.HasValue && (parent.Hash & ~1u) != key.Value)
            {
                yield break;
            }

            if (!ValidChild(0, parent.Block))
            {
                yield break;
            }

            if (!interior)
            {
                yield return parent;
                continue;
            }

            if (repeated.Contains(parent.Block))
            {
                throw Invalid(0, $"repeated node {parent.Block}");
            }

            var children = ReadIndex(content, buffer, parent, key.HasValue);
            if (RequiresScan)
            {
                yield break;
            }

            // The next root slot bounds this node even if the probe never enters its
            // sibling. Legacy enumeration checks the flattened sequence in Directory.
            if (superBlock.HasMetadataChecksum && i + 1 < root.Length && children[^1].Hash > root[i + 1].Hash)
            {
                throw Invalid(parent.Block, "decreasing hash boundary");
            }

            // After crossing a root boundary, continue at the left edge of the next node.
            var start = i == first && key.HasValue ? Select(children, key.Value) : 0;
            for (var j = start; j < children.Length; j++)
            {
                var child = children[j];
                if (j != start && key.HasValue && (child.Hash & ~1u) != key.Value)
                {
                    yield break;
                }

                if (!ValidChild(parent.Block, child.Block))
                {
                    yield break;
                }

                if (nodes.Contains(child.Block))
                {
                    throw Invalid(parent.Block, $"node {child.Block} used as leaf");
                }

                yield return child;
            }
        }
    }

    // Match dx_probe's inclusive endpoints and lower midpoint even on unordered legacy
    // tables. The low bit participates in selection, but not in continuation comparison.
    private static int Select(Slot[] slots, uint key)
    {
        var low = 1;
        var high = slots.Length - 1;
        while (low <= high)
        {
            var mid = (low + high) / 2;
            if (slots[mid].Hash > key)
            {
                high = mid - 1;
            }
            else
            {
                low = mid + 1;
            }
        }

        return high;
    }

    private bool ValidChild(uint block, uint child)
    {
        if (child == 0 || child == block)
        {
            Restart(block, "cycle");
            return false;
        }

        if (child >= blockCount)
        {
            throw Invalid(block, $"child {child} outside directory");
        }

        return true;
    }

    private Slot[] ReadIndex(IBuffer content, byte[] buffer, Slot index, bool lookup)
    {
        var block = index.Block;
        var size = (int)superBlock.BlockSize;
        content.ReadExactly((long)block * size, buffer, 0, size);
        var data = buffer.AsSpan(0, size);
        var checksum = superBlock.HasMetadataChecksum;
        var offset = 8;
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

        var slots = new Slot[count];
        for (var i = 0; i < count; i++)
        {
            var pos = offset + (i * 8);
            // Slot zero stores limit/count. Its implicit key includes the parent's
            // continuation bit and is zero only by default at the root.
            var hash = i == 0 ? index.Hash : EndianUtilities.ToUInt32LittleEndian(data[pos..]);
            if (i != 0 && hash < slots[i - 1].Hash && (checksum || !lookup))
            {
                return Restart(block, "decreasing hash boundary");
            }

            slots[i] = new Slot(hash, EndianUtilities.ToUInt32LittleEndian(data[(pos + 4)..]) & 0x0fffffff);
        }

        return slots;
    }

    private Slot[] Restart(uint block, string reason)
    {
        if (superBlock.HasMetadataChecksum)
        {
            throw Invalid(block, reason);
        }

        RequiresScan = true;
        return Array.Empty<Slot>();
    }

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
