using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DiscUtils.Internal;
using DiscUtils.Streams;

namespace DiscUtils.Ext;

/// <summary>Reads either all index slots or just the candidate path and its continuations.</summary>
internal sealed class Htree(SuperBlock superBlock, uint inodeNumber, long blockCount, uint seed, bool cacheProbe)
{
    internal readonly struct Slot(uint hash, uint block)
    {
        internal uint Hash { get; } = hash;
        internal uint Block { get; } = block;
    }

    // Slot zero includes the inherited lower boundary, including the continuation bit.
    // The upper boundary is checked by the walker on every visit.
    private readonly struct Node(int level, Slot index, Slot[] slots)
    {
        internal Slot[] Slots { get; } = slots;

        internal bool Matches(int childLevel, Slot child)
            => level == childLevel && index.Block == child.Block && index.Hash == child.Hash;
    }

    /// <summary>
    /// A successful probe owns only decoded, immutable index slots. Copy recency into
    /// the new walk so a failed probe cannot evict nodes or publish partial results.
    /// </summary>
    internal sealed class ProbeSnapshot(object owner, Htree tree)
    {
        private readonly Slot[] root = tree.root;
        private readonly byte depth = tree.depth;
        private readonly int version = tree.version;
        private readonly Node recent = tree.recent;
        private readonly Node previous = tree.previous;

        internal object Owner { get; } = owner;

        internal void Restore(Htree target)
        {
            target.root = root;
            target.depth = depth;
            target.version = version;
            target.recent = recent;
            target.previous = previous;
        }
    }

    private Node recent;
    private Node previous;
    private Slot[] root;
    private HashSet<uint> probeNodes;
    private byte depth;
    private int version;

    internal bool IsDeep => depth == 2;

    // Only explicit legacy format conditions can request a restart. A miss never sets this.
    internal bool RequiresScan { get; private set; }

    internal uint Hash(ReadOnlySpan<byte> name)
        => DirectoryHash.Compute(name, version, superBlock.HashSeed).Major;

    internal void ReadRoot(IBuffer content, byte[] buffer, bool lookup)
    {
        root = ReadIndex(content, buffer, default, lookup);
        if (!RequiresScan)
        {
            depth = buffer[30];
            version = buffer[28] + ((superBlock.Flags & 2) != 0 ? 3 : 0);
        }
    }

    /// <summary>Walk the entire index or just the probe path and its collision chain.</summary>
    internal IEnumerable<Slot> Walk(IBuffer content, byte[] buffer, uint? key)
    {
        var nodes = new HashSet<uint>();
        if (key.HasValue)
        {
            probeNodes = nodes;
        }

        var repeated = new HashSet<uint>();
        var leaves = IsDeep ? new HashSet<uint>() : null;
        var path = new uint[depth + 1];
        var tail = superBlock.HasMetadataChecksum ? 8 : 0;
        var available = (long)superBlock.BlockSize - tail;
        // Allow the full legacy fanout even for small directories with repeated slots.
        var budget = Math.Max(blockCount, ((available - 32) / 8) * ((available - 8) / 8));
        var finished = false;
        // The lowest nodes in a deep tree are often scattered across the whole
        // directory. During complete checksummed enumeration only, fetch them
        // in file order in bounded batches, then visit their slots in hash order.
        var batchSize = (16 * 1024 * 1024) / (int)superBlock.BlockSize;
        var pending = IsDeep && !key.HasValue && superBlock.HasMetadataChecksum
            ? new List<(Slot Index, uint Parent, uint? Upper)>()
            : null;
        foreach (var slot in Visit(root, 0, null, key.HasValue))
        {
            yield return slot;
        }

        if (pending?.Count > 0)
        {
            foreach (var slot in ReadBatch())
            {
                yield return slot;
            }
        }

        IEnumerable<Slot> ReadBatch()
        {
            var children = new Dictionary<uint, Slot[]>();
            foreach (var (index, _, upper) in pending.OrderBy(item => item.Index.Block))
            {
                children.Add(index.Block, ReadChildren(index, upper, 2));
            }

            foreach (var (index, parent, upper) in pending)
            {
                path[1] = parent;
                path[2] = index.Block;
                foreach (var leaf in Visit(children[index.Block], 2, upper, false))
                {
                    yield return leaf;
                }
            }

            pending.Clear();
        }

        Slot[] ReadChildren(Slot index, uint? upper, int level)
        {
            Slot[] children;
            if (cacheProbe)
            {
                if (!recent.Matches(level, index))
                {
                    var next = previous.Matches(level, index)
                        ? previous
                        : new Node(level, index, ReadIndex(content, buffer, index, true));
                    previous = recent;
                    recent = next;
                }

                children = recent.Slots;
            }
            else
            {
                children = ReadIndex(content, buffer, index, key.HasValue);
            }

            if (superBlock.HasMetadataChecksum && children[^1].Hash > upper)
            {
                throw Invalid(index.Block, "decreasing hash boundary");
            }

            return children;
        }

        // Depth was checked at the root. Each of at most three frames owns its
        // slots, so descendants can reuse the same block buffer.
        IEnumerable<Slot> Visit(Slot[] slots, int level, uint? upper, bool probe)
        {
            if (level < depth)
            {
                foreach (var slot in slots)
                {
                    if (!nodes.Add(slot.Block))
                    {
                        repeated.Add(slot.Block);
                    }
                }
            }

            var first = probe ? Select(slots, key.Value) : 0;
            for (var i = first; i < slots.Length; i++)
            {
                var child = slots[i];
                if (i != first && key.HasValue && (child.Hash & ~1u) != key.Value)
                {
                    finished = true;
                    yield break;
                }

                var block = path[level];
                if (Array.IndexOf(path, child.Block, 0, level + 1) >= 0)
                {
                    Restart(block, "cycle");
                    yield break;
                }

                if (child.Block >= blockCount)
                {
                    throw Invalid(block, $"child {child.Block} outside directory");
                }

                if (level == depth)
                {
                    if (nodes.Contains(child.Block))
                    {
                        throw Invalid(block, $"node {child.Block} used as leaf");
                    }

                    if (IsDeep && --budget < 0)
                    {
                        throw Invalid(block, "directory index slot limit exceeded");
                    }

                    leaves?.Add(child.Block);
                    yield return child;
                    continue;
                }

                if (repeated.Contains(child.Block))
                {
                    throw Invalid(block, $"repeated node {child.Block}");
                }

                if (leaves?.Contains(child.Block) == true)
                {
                    throw Invalid(block, $"node {child.Block} used as leaf");
                }

                // Even a last or only child inherits the nearest ancestor's bound.
                var limit = i + 1 < slots.Length ? slots[i + 1].Hash : upper;
                if (level == 1 && pending != null)
                {
                    pending.Add((child, block, limit));
                    if (pending.Count == batchSize)
                    {
                        foreach (var leaf in ReadBatch())
                        {
                            yield return leaf;
                        }
                    }

                    continue;
                }

                var children = ReadChildren(child, limit, level + 1);
                if (RequiresScan)
                {
                    yield break;
                }

                path[level + 1] = child.Block;
                // After any continuation transition descend along the left edge.
                foreach (var leaf in Visit(children, level + 1, limit, probe && i == first))
                {
                    yield return leaf;
                }

                if (finished || RequiresScan)
                {
                    yield break;
                }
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

    private Slot[] ReadIndex(IBuffer content, byte[] buffer, Slot index, bool lookup)
    {
        var block = index.Block;
        var size = (int)superBlock.BlockSize;
        content.ReadExactly((long)block * size, buffer, 0, size);
        return ParseIndex(buffer.AsSpan(0, size), index, lookup);
    }

    // A physical compatibility scan encounters index blocks outside the probe.
    // Validate their local structure without following unrelated child pointers.
    internal bool IsCompatibilityNode(ReadOnlySpan<byte> data, uint block)
    {
        // The probe knows every node at depth one. At depth two, children of
        // unvisited parents are unknown. A single unused record can fill a
        // checksum-free leaf, so its header alone cannot establish a node.
        if (!probeNodes.Contains(block)
            && (!IsNode(data) || (!superBlock.HasMetadataChecksum
                && (!IsDeep || BufferUtilities.IsAllZeros(data[8..])))))
        {
            return false;
        }

        if (ParseIndex(data, new Slot(0, block), true).Length == 0)
        {
            throw Invalid(block, "interior record");
        }

        return true;
    }

    private Slot[] ParseIndex(ReadOnlySpan<byte> data, Slot index, bool lookup)
    {
        var block = index.Block;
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
                || data[18] != 2 || data[20] != '.' || data[21] != '.')
            {
                throw Invalid(block, "dot records");
            }

            // A stale INDEX flag can describe an ordinary linear directory. A
            // minimal dotdot record followed by a live, structurally valid record
            // distinguishes this from the usual root with a malformed dx header.
            // On checksum-free volumes only, let the existing complete linear
            // scan validate every record and mapping before returning anything.
            if (!checksum && length == 12)
            {
                var record = new DirectoryRecord();
                if (record.Parse(data[24..], false, true) == null
                    && record.Inode != 0 && record.Inode <= superBlock.InodesCount
                    && record.Name is not "." and not "..")
                {
                    return Restart(block, "linear directory with index flag");
                }
            }

            if (shortened && (checksum || length != data.Length - 16 || EndianUtilities.ToUInt32LittleEndian(data[^4..]) != 0))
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

        if (block == 0 && (data[28] > 2 || (data[31] & 1) != 0 || data[30] > (superBlock.HasLargeDirectory ? 2 : 1)))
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