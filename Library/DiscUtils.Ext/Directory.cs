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
using DiscUtils.CoreCompat;
using DiscUtils.Internal;
using DiscUtils.Streams;
using DiscUtils.Vfs;

namespace DiscUtils.Ext;

internal class Directory : File, IVfsDirectory<DirEntry, File>
{
    private const string EncryptedDirectory = "Encrypted ext directory names are unsupported";

    public Directory(Context context, uint inodeNum, Inode inode)
        : base(context, inodeNum, inode)
    {
        casefold = (inode.Flags & InodeFlags.Casefold) != 0;
    }

    private readonly bool casefold;
    private readonly bool linkTarget;
    private Directory targetView;
    private bool FoldAliases => casefold && (!raw || linkTarget);
    private bool Strict => (Context.SuperBlock.EncodingFlags & 1) != 0;

    // The byte view uses reversible ordinal keys. It shares the inode and walker, never
    // display-name caches or the VFS namespace. Latin-1 maps each byte to its own code unit.
    private readonly bool raw;
    private Directory byteView;

    private Directory(Directory source, bool target = false)
        : this(source.Context, source.InodeNumber, source.Inode)
    {
        raw = true;
        linkTarget = target;
    }

    private Directory ByteView => byteView ??= new Directory(this);

    internal IEnumerable<ExtDirectoryEntry> GetRawEntries()
        => ByteView.AllEntries.Values.Select(static entry => new ExtDirectoryEntry(entry.FileName, entry.Record.Inode));

    internal DirEntry GetRawEntry(byte[] component, bool target = false)
    {
        // Stored targets compare bytes independently of both display
        // recovery and exact raw lookup.
        var view = casefold && target ? targetView ??= new Directory(this, true) : ByteView;

        return view.Lookup(EncodingUtilities.GetLatin1Encoding().GetString(component), component);
    }

    // Only directories with folded aliases pay for the additional identity.
    // Latin-1 is a reversible byte key. Invalid UTF-8 cannot collide with any
    // valid folded output, even when the latter is empty.
    private sealed class FoldedEntry(DirectoryRecord record, Func<uint, UnixFileType> type,
        byte[] original, string key, bool valid, bool reversible) : DirEntry(record, type)
    {
        internal byte[] Original { get; } = original;
        internal string Key { get; } = key;
        internal bool Valid { get; } = valid;
        internal bool Reversible { get; } = reversible;
    }

    private static string FoldKey(ReadOnlySpan<byte> bytes, out bool valid)
    {
        Span<byte> folded = stackalloc byte[Casefold.MaxFoldedLength];
        return EncodingUtilities.GetLatin1Encoding().GetString(LookupBytes(bytes, folded, out valid));
    }

    private uint Hash(Htree tree, ReadOnlySpan<byte> bytes)
        => casefold ? FoldHash(tree, bytes) : tree.Hash(bytes);

    private static uint FoldHash(Htree tree, ReadOnlySpan<byte> bytes)
    {
        Span<byte> folded = stackalloc byte[Casefold.MaxFoldedLength];
        return tree.Hash(LookupBytes(bytes, folded, out _));
    }

    private static ReadOnlySpan<byte> LookupBytes(ReadOnlySpan<byte> bytes, Span<byte> folded, out bool valid)
    {
        valid = Casefold.TryFold(bytes, folded, out var length);
        return valid ? folded[..length] : bytes;
    }

    private sealed class Listing
    {
        internal readonly FastDictionary<DirEntry> Entries = new(StringComparer.Ordinal, static entry => entry.FileName);
        internal Dictionary<string, FoldedEntry> Aliases;
        internal HashSet<string> DisplayKeys;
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

    // Identify this view without keeping the directory or its listings alive.
    private object probeOwner;

    private bool VerifyLeaves => Context.SuperBlock.HasMetadataChecksum
        && (Inode.Flags & InodeFlags.IndexedDirectory) == 0;

    public IReadOnlyDictionary<string, DirEntry> AllEntries
    {
        get
        {
            RequireUnencrypted(EncryptedDirectory);
            return (listing ??= Inode.ResidentData == null ? ReadEntries(null) : ReadInline(null)).Entries;
        }
    }

    private Listing ReadInline(string lookup, string key = null)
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
                if (lookup != null && Find(result, lookup, key) != null)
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

    private Listing ReadEntries(string lookup, bool linear = false, string key = null, Htree compatibility = null)
    {
        // Detach before extending. A failed read or partially decoded leaf must
        // never become visible to a later lookup or complete enumeration.
        var result = verifiedPrefix ?? new Listing();
        verifiedPrefix = null;
        if (compatibility != null)
        {
            // The root has already been validated by the successful index probe.
            result.NextOffset = Context.SuperBlock.BlockSize;
        }

        var entries = result.Entries;
        var content = FileContent;
        var blockSize = BlockSize();
        var blockData = ArrayPool<byte>.Shared.Rent(blockSize);
        try
        {
            var indexed = (Inode.Flags & InodeFlags.IndexedDirectory) != 0;
            if (indexed && !linear && compatibility == null && TryReadIndexed(result, blockData, blockSize))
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
                ReadOnlySpan<byte> remaining = buffer.Span;
                if ((!indexed || compatibility != null) && run.State == LogicalBlockState.Unmapped)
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
                if (compatibility != null)
                {
                    if (compatibility.IsCompatibilityNode(remaining, checked((uint)block)))
                    {
                        continue;
                    }

                    remaining = LeafRecords(remaining, checked((uint)block));
                }
                else if (VerifyLeaves)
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

                ReadRecords(result, remaining, pos, legacyIndex: indexed && compatibility == null && !casefold, fullLinearBlock: !indexed && !VerifyLeaves);
                result.HasDataBlock = true;

                // Finish the matching leaf so a malformed suffix or duplicate cannot be hidden.
                if (lookup != null && Find(result, lookup, key) != null)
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

    // Block zero is the index root, so a default slot never matches a leaf.
    internal readonly struct ProbeLeaf(uint block, byte[] data = null, DirectoryRecord[] records = null)
    {
        internal uint Block { get; } = block;
        internal byte[] Data { get; } = data;

        // A new entry must resolve its own inode type even when the name is shared.
        internal DirEntry Find(string name, Context context)
        {
            foreach (var record in records)
            {
                if (record.Name == name)
                {
                    return new DirEntry(record, context.ReadInodeType);
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Publish the index and two most recently used first leaves together. A first
    /// visit remembers only the block number. Never retain a listing or its entries.
    /// </summary>
    internal sealed class ProbeSnapshot
    {
        internal ProbeSnapshot(Htree.ProbeSnapshot index, ProbeSnapshot prior, ProbeLeaf leaf)
        {
            Index = index;
            Recent = prior?.Recent ?? default;
            Previous = prior?.Previous ?? default;
            if (leaf.Block != 0)
            {
                if (Recent.Block != leaf.Block)
                {
                    Previous = Recent;
                }

                Recent = leaf;
            }
        }

        internal Htree.ProbeSnapshot Index { get; }
        internal ProbeLeaf Recent { get; }
        internal ProbeLeaf Previous { get; }

        internal ProbeLeaf GetLeaf(uint block)
            => Recent.Block == block ? Recent : Previous.Block == block ? Previous : default;
    }

    private Htree ReadRoot(byte[] buffer, int size, bool lookup, out ProbeSnapshot prior)
    {
        prior = null;
        if (Inode.FileSize == 0)
        {
            throw new IOException($"Invalid ext directory index in empty inode {InodeNumber}");
        }

        var cacheProbe = lookup && !casefold && Context.SuperBlock.HasMetadataChecksum;
        var tree = new Htree(Context.SuperBlock, InodeNumber, Inode.FileSize / size, Inode.ChecksumSeed, cacheProbe);
        if (cacheProbe)
        {
            probeOwner ??= new object();
            if (Context.LastProbe is { } snapshot && snapshot.Index.Owner == probeOwner)
            {
                prior = snapshot;
                snapshot.Index.Restore(tree);
                return tree;
            }
        }

        tree.ReadRoot(FileContent, buffer, lookup);
        return tree;
    }

    private bool NeedsIdentityCheck(string name)
        => Context.Options.FileNameEncoding != Encoding.UTF8 || name.IndexOf('_') >= 0 || name.IndexOf('\ufffd') >= 0;

    private void PublishProbe(Htree tree, ProbeSnapshot prior, ProbeLeaf leaf)
    {
        if (probeOwner != null)
        {
            Context.LastProbe = new ProbeSnapshot(new Htree.ProbeSnapshot(probeOwner, tree), prior, leaf);
        }
    }

    private static ProbeLeaf CaptureLeaf(uint block, ReadOnlySpan<byte> data, Listing prefix, ProbeLeaf cached)
    {
        if (prefix.Entries.Count > 64)
        {
            return default;
        }

        if (cached.Block == 0)
        {
            return new ProbeLeaf(block);
        }

        // Copy before advancing the walker, which shares the rented block buffer.
        var records = new DirectoryRecord[prefix.Entries.Count];
        for (var i = 0; i < records.Length; i++)
        {
            records[i] = prefix.Entries[i].Record;
        }

        return new ProbeLeaf(block, data.ToArray(), records);
    }

    private DirEntry LookupIndexed(string name, byte[] bytes, string key)
    {
        if (!casefold && lastMatch?.FileName == name)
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

        if (!casefold && listing?.RoutesVerified == true)
        {
            if (listing.Exceptions != null && listing.Exceptions.TryGetValue(name, out var exception))
            {
                return exception;
            }

            return listing.Entries.TryGetValue(name, out var known) ? known : null;
        }

        if (casefold)
        {
            if (ambiguous && listing.Entries.TryGetValue(name, out var exact))
            {
                var stored = (FoldedEntry)exact;
                EnsureValid(stored);
                bytes = stored.Original;
            }

            if (bytes == null)
            {
                return null;
            }
        }
        else if (ambiguous)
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
            var tree = ReadRoot(buffer, size, true, out var prior);
            if (tree.RequiresScan)
            {
                // A root format restart is independent of the key.
                listing ??= ReadEntries(null, true);
                listing.RoutesVerified = true;
                return Find(listing, name, key);
            }

            var visited = new HashSet<uint>();
            var reuse = probeOwner != null && size <= 4096 && ReferenceEquals(Context.Options.FileNameEncoding, Encoding.UTF8);
            var first = default(ProbeLeaf);
            Listing prefix = null;
            foreach (var slot in tree.Walk(FileContent, buffer, Hash(tree, bytes)))
            {
                if (!visited.Add(slot.Block))
                {
                    continue;
                }

                var data = ReadLeaf(buffer, size, slot.Block);
                var eligible = reuse && visited.Count == 1;
                var cached = eligible ? prior?.GetLeaf(slot.Block) ?? default : default;
                DirEntry match;
                if (cached.Data != null && data.SequenceEqual(cached.Data))
                {
                    first = cached;
                    match = cached.Find(name, Context);
                }
                else
                {
                    if (prefix == null)
                    {
                        prefix = new Listing();
                        if (first.Data != null)
                        {
                            // A cached miss continued into another leaf. Restore the
                            // verified prefix for duplicate checks at the original offsets.
                            ReadRecords(prefix, first.Data, (long)first.Block * size);
                        }
                    }

                    ReadRecords(prefix, data, (long)slot.Block * size);
                    match = Find(prefix, name, key);
                    first = eligible ? CaptureLeaf(slot.Block, data, prefix, cached) : default;
                }

                if (match != null)
                {
                    // Retain one positive result for repeated path components. The
                    // matching leaf and its entire candidate prefix are now valid.
                    if (!casefold)
                    {
                        PublishProbe(tree, prior, first);
                        lastMatch = match;
                    }

                    return match;
                }
            }

            if (!tree.RequiresScan)
            {
                // Older writers may have routed the same spelling with different
                // Unicode data. Only an exhausted, clean probe permits this retry.
                if (!casefold || (Context.SuperBlock.EncodingFlags & 2) != 0)
                {
                    PublishProbe(tree, prior, first);
                    return null;
                }

                return Find(ReadEntries(name, key: key, compatibility: tree), name, key);
            }

            // Only a structural restart authorizes a linear lookup. A restart during
            // enumeration alone must never authorize later point queries.
            var fallback = legacy ??= casefold ? ReadEntries(null, true) : listing ?? ReadEntries(null, true);
            return Find(fallback, name, key);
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

        var tree = ReadRoot(buffer, size, false, out _);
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

                if (casefold)
                {
                    // Visibility never proves a direct or compatibility lookup.
                    continue;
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

        result.RoutesVerified = !casefold;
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
                        var hash = Hash(tree, data.Slice(8, data[6]));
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

        if (record.Inode == 0 || record.Name is "." or "..")
        {
            return null;
        }

        if (!FoldAliases)
        {
            return new DirEntry(record, Context.ReadInodeType);
        }

        var bytes = data.Slice(8, data[6]).ToArray();
        var key = FoldKey(bytes, out var valid);
        var reversible = raw || (valid && (!NeedsIdentityCheck(record.Name)
            || bytes.AsSpan().SequenceEqual(Encode(record.Name))));
        return new FoldedEntry(record, Context.ReadInodeType, bytes, key, valid, reversible);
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
        if (entry is FoldedEntry folded)
        {
            AddIdentity(result, folded, offset);
        }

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

    private void AddIdentity(Listing result, FoldedEntry entry, long offset)
    {
        result.Aliases ??= new Dictionary<string, FoldedEntry>(StringComparer.Ordinal);
        if (result.Aliases.ContainsKey(entry.Key))
        {
            throw Duplicate(entry, offset);
        }

        // A lossy display is exact-only. Its spelling must not also resolve
        // through a different reversible alias, regardless of record order.
        if (entry.Reversible)
        {
            if (result.DisplayKeys?.Contains(entry.Key) == true)
            {
                throw Duplicate(entry, offset);
            }
        }
        else if (Encode(entry.FileName) is { } display)
        {
            var key = FoldKey(display, out _);
            if (result.Aliases.TryGetValue(key, out var other) && other.Reversible)
            {
                throw Duplicate(entry, offset);
            }

            (result.DisplayKeys ??= new HashSet<string>(StringComparer.Ordinal)).Add(key);
        }

        result.Aliases.Add(entry.Key, entry);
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
        RequireUnencrypted(EncryptedDirectory);
        string key = null;
        if (casefold && (!raw || linkTarget || Strict))
        {
            bytes ??= Encode(name);
            if (bytes != null)
            {
                key = FoldKey(bytes, out var valid);
                if (!valid && Strict)
                {
                    if (linkTarget)
                    {
                        throw new IOException("Invalid UTF-8 in ext symbolic link target");
                    }

                    throw new ArgumentException("Invalid UTF-8 in strict ext directory", nameof(bytes));
                }
            }
        }

        // A complete inline listing uses the ordinary cached lookup below.
        // Conflicting index flags and damaged prefixes never publish a listing.
        if (listing == null && Inode.ResidentData != null)
        {
            return Find(ReadInline(name, key), name, key);
        }

        if ((Inode.Flags & InodeFlags.IndexedDirectory) != 0
            && (Context.SuperBlock.CompatibleFeatures & CompatibleFeatures.DirectoryIndex) != 0)
        {
            return LookupIndexed(name, bytes, key);
        }

        if (listing != null || !VerifyLeaves)
        {
            listing ??= ReadEntries(null);
            return CheckLookup(listing, name, key);
        }

        if (verifiedPrefix != null && CheckLookup(verifiedPrefix, name, key) is { } cached)
        {
            return cached;
        }

        var result = ReadEntries(name, key: key);
        if (result.NextOffset == Inode.FileSize)
        {
            listing = result;
        }
        else
        {
            verifiedPrefix = result;
        }

        return Find(result, name, key);
    }

    // Recursive searches already have the entry, but descent still requires a reachable name.
    private DirEntry CheckLookup(Listing known, string name, string key)
    {
        var entry = Find(known, name, key);
        if (known.BeforeBarrier != null && (entry == null || !known.BeforeBarrier.Contains(entry.FileName)))
        {
            throw BarrierError(known.BarrierBlock);
        }

        return entry;
    }

    // Only round-trippable input can supply a folded alias. A lossy display
    // may still identify an exact stored spelling, even beyond 255 UTF-8 bytes.
    private byte[] Encode(string name)
    {
        var encoding = Context.Options.FileNameEncoding;
        try
        {
            if ((encoding == Encoding.UTF8 && name.Length > 255) || encoding.GetByteCount(name) > 255)
            {
                return null;
            }

            var bytes = encoding.GetBytes(name);
            return encoding.GetString(bytes) == name ? bytes : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private void EnsureValid(FoldedEntry entry)
    {
        if (!entry.Valid && Strict)
        {
            throw new IOException("Invalid stored UTF-8 in strict ext directory");
        }
    }

    private DirEntry Find(Listing result, string name, string key)
    {
        result.Entries.TryGetValue(name, out var exact);
        if (result.Aliases == null)
        {
            return exact;
        }

        if (exact is FoldedEntry stored)
        {
            EnsureValid(stored);
            return stored;
        }

        return key != null && result.Aliases.TryGetValue(key, out var candidate) && candidate.Reversible
            ? candidate : null;
    }

    public DirEntry CreateNewFile(string name)
    {
        // Clear cache
        listing = null;
        legacy = null;
        lastMatch = null;
        probeOwner = null;
        verifiedPrefix = null;

        throw new NotImplementedException();
    }
}