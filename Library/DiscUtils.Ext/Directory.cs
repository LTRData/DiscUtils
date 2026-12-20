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
using DiscUtils.Internal;
using DiscUtils.Streams;
using DiscUtils.Vfs;

namespace DiscUtils.Ext;

internal class Directory : File, IVfsDirectory<DirEntry, File>
{
    public Directory(Context context, uint inodeNum, Inode inode)
        : base(context, inodeNum, inode) { }

    private sealed class Listing
    {
        internal readonly FastDictionary<DirEntry> Entries = new(StringComparer.Ordinal, static entry => entry.FileName);
        internal HashSet<string> BeforeBarrier;
        internal long BarrierBlock;
        internal long NextOffset;
    }

    private Listing listing;
    private Listing verifiedPrefix;

    private bool VerifyLeaves => Context.SuperBlock.HasMetadataChecksum
        && (Inode.Flags & InodeFlags.IndexedDirectory) == 0;

    public IReadOnlyDictionary<string, DirEntry> AllEntries => (listing ??= ReadEntries(null)).Entries;

    private Listing ReadEntries(string lookup)
    {
        // Detach before extending. A failed read or partially decoded leaf must
        // never become visible to a later lookup or complete enumeration.
        var result = verifiedPrefix ?? new Listing();
        verifiedPrefix = null;
        var entries = result.Entries;
        var content = FileContent;
        var blockSize = (int)Context.SuperBlock.BlockSize;
        if (blockSize is < 1024 or > 65536 || Inode.FileSize < 0 || (Inode.FileSize % blockSize) != 0)
        {
            throw new IOException("Invalid ext directory block or file size");
        }

        var blockData = ArrayPool<byte>.Shared.Rent(blockSize);
        try
        {
            var indexed = (Inode.Flags & InodeFlags.IndexedDirectory) != 0;
            if (indexed && TryReadIndexed(entries, blockData, blockSize))
            {
                return result;
            }

            for (var pos = result.NextOffset; pos < Inode.FileSize; pos += blockSize)
            {
                content.ReadExactly(pos, blockData, 0, blockSize);
                var remaining = blockData.AsSpan(0, blockSize);
                // A zero rec_len can mean a full 64 KiB record, but a hole is not an unused entry.
                if (indexed && blockSize == 65536 && BufferUtilities.IsAllZeros(remaining))
                {
                    throw new IOException($"Invalid ext directory block in inode {InodeNumber} at block {pos / blockSize}");
                }

                if (VerifyLeaves)
                {
                    var block = pos / blockSize;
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

                ReadRecords(entries, remaining, pos);

                // Finish the matching leaf so a malformed suffix or duplicate cannot be hidden.
                result.NextOffset = pos + blockSize;
                if (lookup != null && entries.ContainsKey(lookup))
                {
                    return result;
                }
            }

            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(blockData);
        }
    }

    private bool TryReadIndexed(FastDictionary<DirEntry> entries, byte[] buffer, int blockSize)
    {
        if ((Context.SuperBlock.CompatibleFeatures & CompatibleFeatures.DirectoryIndex) == 0)
        {
            if (Context.SuperBlock.HasMetadataChecksum)
            {
                throw new IOException($"Invalid ext directory index flag in inode {InodeNumber} without DIR_INDEX");
            }

            return false;
        }

        if (Inode.FileSize == 0)
        {
            throw new IOException($"Invalid ext directory index in empty inode {InodeNumber}");
        }

        var tree = new Htree(Context.SuperBlock, InodeNumber, Inode.FileSize / blockSize, Inode.ChecksumSeed);
        var content = FileContent;
        if (!tree.TryRead(content, buffer))
        {
            return false;
        }

        foreach (var block in tree.Leaves)
        {
            var offset = (long)block * blockSize;
            content.ReadExactly(offset, buffer, 0, blockSize);
            var leaf = buffer.AsSpan(0, blockSize);
            if (Context.SuperBlock.HasMetadataChecksum)
            {
                ValidateLeaf(leaf, block);
                leaf = leaf[..^12];
            }
            else if (BufferUtilities.IsAllZeros(leaf))
            {
                throw new IOException($"Invalid ext directory leaf in inode {InodeNumber} at block {block}");
            }

            ReadRecords(entries, leaf, offset);
        }

        return true;
    }

    private void ReadRecords(FastDictionary<DirEntry> entries, ReadOnlySpan<byte> remaining, long recordOffset)
    {
        while (!remaining.IsEmpty)
        {
            var record = new DirectoryRecord(Context.Options.FileNameEncoding);
            var length = record.ReadFrom(remaining);
            if (record.Inode > Context.SuperBlock.InodesCount)
            {
                throw new IOException("Directory entry references an invalid inode");
            }

            if (record.Inode != 0 && record.Name is not "." and not "..")
            {
                try
                {
                    entries.Add(new DirEntry(record, Context.ReadInodeType));
                }
                catch (ArgumentException ex) when (entries.TryGetValue(record.Name, out var previous))
                {
                    throw new IOException(
                        $"Duplicate ext directory name '{record.Name}' in inode {InodeNumber} at offset {recordOffset} " +
                        $"(inodes {previous.Record.Inode} and {record.Inode})", ex);
                }
            }

            recordOffset += length;
            remaining = remaining[length..];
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

    public DirEntry GetEntryByName(string name)
    {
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
    internal void CheckLookup(string name)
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
        verifiedPrefix = null;

        throw new NotImplementedException();
    }
}