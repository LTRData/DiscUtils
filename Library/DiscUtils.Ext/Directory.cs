//
// Copyright (c) 2008-2011, Kenneth Bell
//
// Permission is hereby granted, free of charge, to any person obtaining a
// copy of this software and associated documentation files (the "Software"),
// to deal in the Software without restriction, including without limitation
// the rights to use, copy, modify, merge, publish, distribute, sublicense,
// and/or sell copies of the Software, and to permit persons to whom the
// Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.
//

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using DiscUtils.Internal;
using DiscUtils.Streams;
using DiscUtils.Vfs;

namespace DiscUtils.Ext;

internal class Directory : File, IVfsDirectory<DirEntry, File>
{
    public Directory(Context context, uint inodeNum, Inode inode)
        : base(context, inodeNum, inode) { }

    // The byte view uses reversible ordinal keys. It shares the inode and walker, never
    // display-name caches or the VFS namespace. Latin-1 maps each byte to its own code unit.
    private readonly bool raw;
    private Directory byteView;

    private Directory(Directory source)
        : this(source.Context, source.InodeNumber, source.Inode)
    {
        raw = true;
    }

    private Directory ByteView => byteView ??= new Directory(this);

    internal IEnumerable<ExtDirectoryEntry> GetRawEntries()
        => ByteView.AllEntries.Values.Select(static entry => new ExtDirectoryEntry(entry.FileName, entry.Record.Inode));

    internal DirEntry GetRawEntry(byte[] component)
        => ByteView.Lookup(EncodingUtilities.GetLatin1Encoding().GetString(component), component);

    private sealed class Listing
    {
        internal readonly FastDictionary<DirEntry> Entries = new(StringComparer.Ordinal, static entry => entry.FileName);
        internal HashSet<string> BeforeBarrier;
        internal long BarrierBlock;
        internal long NextOffset;
        internal bool HasDataBlock;
        internal bool RoutesVerified;
        internal Dictionary<string, DirEntry> Exceptions;
        internal Dictionary<string, byte[]> OriginalNames;
    }

    private Listing listing;
    private Listing verifiedPrefix;
    private Listing legacy;
    private DirEntry lastMatch;

    private bool VerifyLeaves => Context.SuperBlock.HasMetadataChecksum
        && (Inode.Flags & InodeFlags.IndexedDirectory) == 0;

    public IReadOnlyDictionary<string, DirEntry> AllEntries
        => (listing ??= Inode.ResidentData == null ? ReadEntries(null) : ReadInline(null)).Entries;

    private Listing ReadInline(string lookup)
    {
        var indexed = (Inode.Flags & InodeFlags.IndexedDirectory) != 0;
        if (indexed && lookup == null)
        {
            throw new IOException("An inline ext directory cannot contain a directory index");
        }

        // Skip the stored parent inode. The VFS resolves dot components using the
        // traversal path, including when a directory is reached through an alias.
        var data = Inode.ResidentData;
        var result = new Listing();
        var offset = sizeof(uint);
        while (offset < data.Length)
        {
            var end = offset < 60 ? 60 : data.Length;
            var region = data.AsSpan(offset, end - offset);
            var entry = ParseRecord(region, false, out var record, out var error);
            if (error != null)
            {
                // The inode has already passed integrity checks. An earlier name
                // remains reachable, but never publish a partial listing or miss.
                if (lookup != null && result.Entries.ContainsKey(lookup))
                {
                    return result;
                }

                throw new IOException($"{error} in inline directory {InodeNumber} at offset {offset}");
            }

            if (entry != null)
            {
                Add(result, entry, offset);
            }

            // A truncated empty directory can retain a value shorter than a
            // dirent header outside i_size. Only a single unused primary qualifies.
            if ((offset == sizeof(uint)) && (record.Inode == 0) && (record.Size == 56)
                && (Inode.FileSize == 60) && data.Length is > 60 and < 68)
            {
                break;
            }

            offset += record.Size;
        }

        if (!indexed)
        {
            listing = result;
        }

        return result;
    }

    private Listing ReadEntries(string lookup, bool linear = false)
    {
        // Detach before extending. A failed read or partially decoded leaf must
        // never become visible to a later lookup or complete enumeration.
        var result = verifiedPrefix ?? new Listing();
        verifiedPrefix = null;
        var entries = result.Entries;
        var content = FileContent;
        var blockSize = BlockSize();
        var blockData = ArrayPool<byte>.Shared.Rent(blockSize);
        try
        {
            var indexed = (Inode.Flags & InodeFlags.IndexedDirectory) != 0;
            if (indexed && !linear && TryReadIndexed(result, blockData, blockSize))
            {
                return result;
            }

            if (content is not IFileBuffer file)
            {
                throw new IOException("Missing ext directory block map");
            }

            var buffer = blockData.AsMemory(0, blockSize);
            foreach (var run in file.ReadLogicalBlocks(result.NextOffset / blockSize, buffer))
            {
                var pos = result.NextOffset;
                var block = pos / blockSize;
                var remaining = buffer.Span;
                if (!indexed && run.State == LogicalBlockState.Unmapped)
                {
                    if (run.Count <= 0 || run.Count > (Inode.FileSize - pos) / blockSize)
                    {
                        throw new IOException($"Invalid ext directory gap in inode {InodeNumber} at block {block}");
                    }

                    result.NextOffset = pos + (run.Count * blockSize);
                    continue;
                }

                // A legacy index restart still requires every block. An initialized
                // all-zero 64 KiB free record is legal only for ordinary linear scans.
                if (run.State != LogicalBlockState.Initialized
                    || (indexed && blockSize == 65536 && BufferUtilities.IsAllZeros(remaining)))
                {
                    throw new IOException($"Invalid ext directory block in inode {InodeNumber} at block {block} ({run.State})");
                }

                result.NextOffset = pos + blockSize;
                if (VerifyLeaves)
                {
                    if (block != 0 && IsFormerNode(remaining))
                    {
                        if (result.BeforeBarrier == null)
                        {
                            result.BeforeBarrier = new HashSet<string>(entries.Keys, StringComparer.Ordinal);
                            result.BarrierBlock = block;
                        }

                        if (lookup != null)
                        {
                            verifiedPrefix = result;
                            throw BarrierError(block);
                        }

                        continue;
                    }

                    ValidateLeaf(remaining, block);
                    remaining = remaining[..^12];
                }

                ReadRecords(result, remaining, pos, legacyIndex: indexed, fullLinearBlock: !indexed && !VerifyLeaves);
                result.HasDataBlock = true;

                // Finish the matching leaf so a malformed suffix or duplicate cannot be hidden.
                if (lookup != null && entries.ContainsKey(lookup))
                {
                    return result;
                }
            }

            // An initialized leaf with only free records is sufficient. Neither a
            // gap nor a verified former index node can establish an empty listing.
            if (result.NextOffset != Inode.FileSize || (Inode.FileSize != 0 && !result.HasDataBlock))
            {
                throw new IOException($"Missing ext directory data in inode {InodeNumber}");
            }

            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(blockData);
        }
    }

    private int BlockSize()
    {
        var size = (int)Context.SuperBlock.BlockSize;
        if (size is < 1024 or > 65536 || Inode.FileSize < 0 || (Inode.FileSize % size) != 0)
        {
            throw new IOException("Invalid ext directory block or file size");
        }

        return size;
    }

    private Htree ReadRoot(byte[] buffer, int size, bool lookup)
    {
        if (Inode.FileSize == 0)
        {
            throw new IOException($"Invalid ext directory index in empty inode {InodeNumber}");
        }

        var tree = new Htree(Context.SuperBlock, InodeNumber, Inode.FileSize / size, Inode.ChecksumSeed);
        tree.ReadRoot(FileContent, buffer, lookup);
        return tree;
    }

    private bool NeedsIdentityCheck(string name)
        => Context.Options.FileNameEncoding != Encoding.UTF8 || name.IndexOf('_') >= 0 || name.IndexOf('\ufffd') >= 0;

    private DirEntry LookupIndexed(string name, byte[] bytes)
    {
        if (lastMatch?.FileName == name)
        {
            return lastMatch;
        }

        // Lossy decoding and sanitization can map several byte strings to a single key.
        // Establish uniqueness over all reached records before trusting such a key.
        var ambiguous = !raw && NeedsIdentityCheck(name);
        if (ambiguous)
        {
            listing ??= ReadEntries(null);
        }

        if (listing?.RoutesVerified == true)
        {
            if (listing.Exceptions != null && listing.Exceptions.TryGetValue(name, out var exception))
            {
                return exception;
            }

            return listing.Entries.TryGetValue(name, out var known) ? known : null;
        }

        if (ambiguous)
        {
            // A legacy listing may have restarted on a decreasing boundary. Its names
            // are still subject to the original point probe, using the stored bytes.
            if (listing.OriginalNames == null || !listing.OriginalNames.TryGetValue(name, out bytes))
            {
                return null;
            }
        }
        else if (!raw)
        {
            if (name.Length > 255 || Encoding.UTF8.GetByteCount(name) > 255)
            {
                return null;
            }

            bytes = Encoding.UTF8.GetBytes(name);
            if (Encoding.UTF8.GetString(bytes) != name)
            {
                return null;
            }
        }

        var size = BlockSize();
        var buffer = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            var tree = ReadRoot(buffer, size, true);
            if (tree.RequiresScan)
            {
                // A root format restart is independent of the key.
                listing ??= ReadEntries(null, true);
                listing.RoutesVerified = true;
                return listing.Entries.TryGetValue(name, out var item) ? item : null;
            }

            var visited = new HashSet<uint>();
            var prefix = new Listing();
            foreach (var slot in tree.Walk(FileContent, buffer, tree.Hash(bytes)))
            {
                if (!visited.Add(slot.Block))
                {
                    continue;
                }

                var data = ReadLeaf(buffer, size, slot.Block);
                ReadRecords(prefix, data, (long)slot.Block * size);
                if (prefix.Entries.TryGetValue(name, out var match))
                {
                    // Retain one positive result for repeated path components. The
                    // matching leaf and its entire candidate prefix are now valid.
                    lastMatch = match;
                    return match;
                }
            }

            if (!tree.RequiresScan)
            {
                return null;
            }

            // Only a structural restart authorizes a linear lookup. A restart during
            // enumeration alone must never authorize later point queries.
            var fallback = legacy ??= listing ?? ReadEntries(null, true);
            return fallback.Entries.TryGetValue(name, out var entry) ? entry : null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private ReadOnlySpan<byte> ReadLeaf(byte[] buffer, int size, uint block)
    {
        FileContent.ReadExactly((long)block * size, buffer, 0, size);
        return LeafRecords(buffer.AsSpan(0, size), block);
    }

    private ReadOnlySpan<byte> LeafRecords(ReadOnlySpan<byte> leaf, uint block)
    {
        if (Context.SuperBlock.HasMetadataChecksum)
        {
            ValidateLeaf(leaf, block);
            return leaf[..^12];
        }

        if (BufferUtilities.IsAllZeros(leaf))
        {
            throw new IOException($"Invalid ext directory leaf in inode {InodeNumber} at block {block}");
        }

        return leaf;
    }

    /// <summary>
    /// Keep a leaf's slot positions for repeated references. On ordered keys a slot
    /// accepts majors from its masked lower bound up to the next unmasked boundary.
    /// </summary>
    private sealed class Leaf(int firstPosition)
    {
        internal int FirstPosition { get; } = firstPosition;
        internal List<int> OtherPositions;
        internal List<(DirEntry Entry, long Offset, uint Hash)> Entries;
        internal uint? MaximumHash;
        internal uint Floor;

        internal bool Accepts(List<Htree.Slot> slots, uint hash)
        {
            var low = 0;
            var high = OtherPositions?.Count ?? 0;
            while (low <= high)
            {
                var mid = low + ((high - low) / 2);
                var pos = mid == 0 ? FirstPosition : OtherPositions[mid - 1];
                if ((slots[pos].Hash & ~1u) > hash)
                {
                    high = mid - 1;
                }
                else if (pos + 1 < slots.Count && slots[pos + 1].Hash <= hash)
                {
                    low = mid + 1;
                }
                else
                {
                    return true;
                }
            }

            return false;
        }
    }

    private bool TryReadIndexed(Listing result, byte[] buffer, int size)
    {
        if ((Context.SuperBlock.CompatibleFeatures & CompatibleFeatures.DirectoryIndex) == 0)
        {
            return false;
        }

        var tree = ReadRoot(buffer, size, false);
        if (tree.RequiresScan)
        {
            return false;
        }

        var slots = new List<Htree.Slot>();
        var leaves = new Dictionary<uint, Leaf>();
        foreach (var slot in tree.Walk(FileContent, buffer, null))
        {
            if (slots.Count != 0 && slot.Hash < slots[^1].Hash)
            {
                if (Context.SuperBlock.HasMetadataChecksum)
                {
                    throw new IOException($"Invalid ext directory index in inode {InodeNumber} (decreasing node boundary)");
                }

                return false;
            }

            if (slots.Count == int.MaxValue)
            {
                throw new IOException($"Too many ext directory index slots in inode {InodeNumber}");
            }

            if (!leaves.TryGetValue(slot.Block, out var leaf))
            {
                leaves.Add(slot.Block, new Leaf(slots.Count));
            }
            else
            {
                (leaf.OtherPositions ??= new()).Add(slots.Count);
            }

            slots.Add(slot);
        }

        if (tree.RequiresScan)
        {
            return false;
        }

        // Keep physical I/O in logical file order. Reading a large fragmented directory
        // in hash order repeatedly evicts the backing disk's cached blocks.
        var blocks = leaves.Keys.ToArray();
        Array.Sort(blocks);
        ReadIndexedLeaves(tree, leaves, blocks, buffer, size);

        // The first batch includes the dot records. An odd boundary continues the
        // batch, and an empty batch advances without raising its lower bound.
        var floor = 0u;
        var populated = true;
        for (var i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            if (i != 0 && populated && (slot.Hash & 1) == 0)
            {
                floor = slot.Hash;
                populated = false;
            }

            var leaf = leaves[slot.Block];
            // Floors are monotone. The first occurrence admits every visible name.
            if (leaf.FirstPosition == i)
            {
                leaf.Floor = floor;
            }

            populated |= leaf.MaximumHash >= floor;
        }

        // Preserve logical record order. Only store differences between listing and
        // lookup, including names omitted by a batch but reachable by a point query.
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        foreach (var block in blocks)
        {
            var leaf = leaves[block];
            if (leaf.Entries == null)
            {
                continue;
            }

            foreach (var (entry, offset, hash) in leaf.Entries)
            {
                var visible = hash >= leaf.Floor;
                if (visible)
                {
                    if (hidden.Contains(entry.FileName))
                    {
                        throw Duplicate(entry, offset);
                    }

                    Add(result, entry, offset);
                }
                else if (result.Entries.ContainsKey(entry.FileName) || !hidden.Add(entry.FileName))
                {
                    throw Duplicate(entry, offset);
                }

                var reachable = leaf.Accepts(slots, hash);
                if (visible != reachable)
                {
                    result.Exceptions ??= new Dictionary<string, DirEntry>(StringComparer.Ordinal);
                    result.Exceptions[entry.FileName] = reachable ? entry : null;
                }
            }

            leaf.Entries.Clear();
        }

        result.RoutesVerified = true;
        return true;
    }

    private void ReadIndexedLeaves(Htree tree, Dictionary<uint, Leaf> leaves, uint[] blocks, byte[] buffer, int size)
    {
        // Deep indexes can reference hundreds of thousands of adjacent leaves.
        // Map each contiguous batch once, never crossing an unreferenced block.
        var capacity = tree.IsDeep ? (128 * 1024) / size : 1;
        var batch = capacity == 1 ? buffer : ArrayPool<byte>.Shared.Rent(capacity * size);
        try
        {
            var remaining = 0;
            var start = 0;
            for (var i = 0; i < blocks.Length; i++)
            {
                var block = blocks[i];
                var offset = (long)block * size;
                if (remaining == 0)
                {
                    remaining = 1;
                    while (remaining < capacity && remaining < blocks.Length - i && blocks[i + remaining] == block + remaining)
                    {
                        remaining++;
                    }

                    FileContent.ReadExactly(offset, batch, 0, remaining * size);
                    start = 0;
                }

                var data = LeafRecords(batch.AsSpan(start, size), block);
                start += size;
                remaining--;
                var leaf = leaves[block];
                while (!data.IsEmpty)
                {
                    var entry = ReadRecord(data, out var length);
                    if (entry != null)
                    {
                        var hash = tree.Hash(data.Slice(8, data[6]));
                        (leaf.Entries ??= new()).Add((entry, offset, hash));
                        if (!leaf.MaximumHash.HasValue || hash > leaf.MaximumHash.Value)
                        {
                            leaf.MaximumHash = hash;
                        }
                    }

                    offset += length;
                    data = data[length..];
                }
            }
        }
        finally
        {
            if (batch != buffer)
            {
                ArrayPool<byte>.Shared.Return(batch);
            }
        }
    }

    private DirEntry ReadRecord(ReadOnlySpan<byte> data, out int length, bool fullLinearBlock = false)
    {
        var entry = ParseRecord(data, fullLinearBlock, out var record, out var error);
        length = record.Size;
        return error == null ? entry : throw new IOException(error);
    }

    private DirEntry ParseRecord(ReadOnlySpan<byte> data, bool fullLinearBlock, out DirectoryRecord record, out string error)
    {
        record = new DirectoryRecord(Context.Options.FileNameEncoding);
        error = record.Parse(data, fullLinearBlock, raw);
        if (error != null)
        {
            return null;
        }

        if (record.Inode > Context.SuperBlock.InodesCount)
        {
            error = "Directory entry references an invalid inode";
            return null;
        }

        return record.Inode != 0 && record.Name is not "." and not ".."
            ? new DirEntry(record, Context.ReadInodeType)
            : null;
    }

    private void ReadRecords(Listing result, ReadOnlySpan<byte> remaining, long recordOffset, bool legacyIndex = false, bool fullLinearBlock = false)
    {
        while (!remaining.IsEmpty)
        {
            var entry = ReadRecord(remaining, out var length, fullLinearBlock);
            fullLinearBlock = false;
            if (entry != null)
            {
                Add(result, entry, recordOffset);
                if (legacyIndex && !raw && NeedsIdentityCheck(entry.FileName))
                {
                    result.OriginalNames ??= new Dictionary<string, byte[]>(StringComparer.Ordinal);
                    result.OriginalNames.Add(entry.FileName, remaining.Slice(8, remaining[6]).ToArray());
                }
            }

            recordOffset += length;
            remaining = remaining[length..];
        }
    }

    private string DiagnosticName(DirEntry entry)
        => raw ? BitConverter.ToString(EncodingUtilities.GetLatin1Encoding().GetBytes(entry.FileName)) : entry.FileName;

    private IOException Duplicate(DirEntry entry, long offset)
        => new($"Duplicate ext directory name '{DiagnosticName(entry)}' in inode {InodeNumber} at offset {offset}");

    private void Add(Listing result, DirEntry entry, long offset)
    {
        try
        {
            result.Entries.Add(entry);
        }
        catch (ArgumentException ex) when (result.Entries.TryGetValue(entry.FileName, out var previous))
        {
            throw new IOException(
                $"Duplicate ext directory name '{DiagnosticName(entry)}' in inode {InodeNumber} at offset {offset} " +
                $"(inodes {previous.Record.Inode} and {entry.Record.Inode})", ex);
        }
    }

    private void ValidateLeaf(ReadOnlySpan<byte> data, long block)
    {
        var tail = data[^12..];
        if (EndianUtilities.ToUInt32LittleEndian(tail) != 0
            || EndianUtilities.ToUInt16LittleEndian(tail[4..]) != 12 || tail[6] != 0 || tail[7] != 0xde)
        {
            throw new IOException($"Invalid ext directory tail in inode {InodeNumber} at block {block}");
        }

        var checksum = Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, Inode.ChecksumSeed, data[..^12]);
        if (checksum != EndianUtilities.ToUInt32LittleEndian(tail[8..]))
        {
            throw new IOException($"Invalid ext directory checksum in inode {InodeNumber} at block {block}");
        }
    }

    // Older writers can clear INDEX while leaving checksummed interior nodes in place.
    // Recognize only an inert full-block record. Never follow its index pointers.
    private bool IsFormerNode(ReadOnlySpan<byte> data)
    {
        if ((Context.SuperBlock.CompatibleFeatures & CompatibleFeatures.DirectoryIndex) == 0
            || !Htree.IsNode(data))
        {
            return false;
        }

        var limit = EndianUtilities.ToUInt16LittleEndian(data[8..]);
        var count = EndianUtilities.ToUInt16LittleEndian(data[10..]);
        if (limit != (data.Length - 16) / 8 || count == 0 || count > limit
            || EndianUtilities.ToUInt32LittleEndian(data[^8..]) != 0)
        {
            return false;
        }

        return Htree.ChecksumMatches(data, 8 + (count * 8), Inode.ChecksumSeed);
    }

    private IOException BarrierError(long block)
        => new($"Invalid ext directory lookup across former index node in inode {InodeNumber} at block {block}");

    public DirEntry Self => null;

    public DirEntry GetEntryByName(string name) => Lookup(name, null);

    private DirEntry Lookup(string name, byte[] bytes)
    {
        // A complete inline listing uses the ordinary cached lookup below.
        // Conflicting index flags and damaged prefixes never publish a listing.
        if (listing == null && Inode.ResidentData != null)
        {
            return ReadInline(name).Entries.TryGetValue(name, out var found) ? found : null;
        }

        if ((Inode.Flags & InodeFlags.IndexedDirectory) != 0
            && (Context.SuperBlock.CompatibleFeatures & CompatibleFeatures.DirectoryIndex) != 0)
        {
            return LookupIndexed(name, bytes);
        }

        CheckLookup(name);
        if (listing != null || !VerifyLeaves)
        {
            return AllEntries.TryGetValue(name, out var entry) ? entry : null;
        }

        if (verifiedPrefix != null && verifiedPrefix.Entries.TryGetValue(name, out var cached))
        {
            return cached;
        }

        var result = ReadEntries(name);
        if (result.NextOffset == Inode.FileSize)
        {
            listing = result;
        }
        else
        {
            verifiedPrefix = result;
        }

        return result.Entries.TryGetValue(name, out var match) ? match : null;
    }

    // Recursive searches already have the entry, but descent still requires a reachable name.
    private void CheckLookup(string name)
    {
        var known = listing ?? verifiedPrefix;
        if (known?.BeforeBarrier != null && !known.BeforeBarrier.Contains(name))
        {
            throw BarrierError(known.BarrierBlock);
        }
    }

    public DirEntry CreateNewFile(string name)
    {
        // Clear cache
        listing = null;
        legacy = null;
        lastMatch = null;
        verifiedPrefix = null;

        throw new NotImplementedException();
    }
}