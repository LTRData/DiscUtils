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
using System.IO;
using DiscUtils.Internal;
using DiscUtils.Streams;

namespace DiscUtils.Ext;

internal struct ExtentBlock : IByteArraySerializable
{
    // Linux admits a wider depth range for inode metadata than for building a mapping path.
    private const int MaxRootDepth = 32;
    internal const int MaxMappingDepth = 5;
    private const int HeaderSize = 12;
    private const int EntrySize = 12;

    public Extent[] Extents;
    public ExtentHeader Header;
    public ExtentIndex[] Index;

    public int Size => HeaderSize + Header.MaxEntries * EntrySize;

    public int ReadFrom(ReadOnlySpan<byte> buffer) => ReadFrom(buffer, null, null);

    /// <summary>Validate the header and any external-node checksum before allocating or decoding entries.
    /// A child must descend exactly one level and start at its parent's index key.
    /// A supplied checksum seed denotes a checksummed external node, including a seed of zero.</summary>
    internal int ReadFrom(ReadOnlySpan<byte> buffer, int? expectedDepth, uint? expectedFirstBlock, uint? checksumSeed = null)
    {
        if (buffer.Length < HeaderSize)
        {
            throw new IOException("Truncated extent header");
        }

        Header = EndianUtilities.ToStruct<ExtentHeader>(buffer);
        if (Header.Magic != ExtentHeader.HeaderMagic)
        {
            throw new IOException("Invalid extent header magic");
        }

        var maxDepth = expectedDepth.HasValue ? MaxMappingDepth : MaxRootDepth;
        if ((Header.Depth > maxDepth) || (expectedDepth.HasValue && (Header.Depth != expectedDepth.Value)))
        {
            throw new IOException("Invalid extent tree depth");
        }

        var tailSize = checksumSeed.HasValue ? sizeof(uint) : 0;
        var capacity = (buffer.Length - HeaderSize - tailSize) / EntrySize;
        if (Header.MaxEntries == 0 || Header.MaxEntries > capacity || Header.Entries > Header.MaxEntries ||
            (Header.Depth != 0 && Header.Entries == 0))
        {
            throw new IOException("Invalid extent node capacity or entry count");
        }

        if (checksumSeed is uint seed)
        {
            // eh_max determines the tail location, including unused entry slots in the checksum.
            // Capacity validation above proves that both the prefix and the stored CRC fit.
            var tailOffset = Size;
            var storedChecksum = EndianUtilities.ToUInt32LittleEndian(buffer[tailOffset..]);
            if (Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, seed, buffer[..tailOffset]) != storedChecksum)
            {
                throw new IOException("Invalid ext extent block checksum");
            }
        }

        Extents = Header.Depth == 0 ? new Extent[Header.Entries] : null;
        Index = Header.Depth == 0 ? null : new ExtentIndex[Header.Entries];
        uint previous = 0;
        for (var i = 0; i < Header.Entries; i++)
        {
            var entry = buffer.Slice(HeaderSize + i * EntrySize, EntrySize);
            uint firstBlock;
            if (Header.Depth == 0)
            {
                Extents[i] = EndianUtilities.ToStruct<Extent>(entry);
                firstBlock = Extents[i].FirstLogicalBlock;
            }
            else
            {
                Index[i] = EndianUtilities.ToStruct<ExtentIndex>(entry);
                firstBlock = Index[i].FirstLogicalBlock;
            }

            if (i == 0 ? expectedFirstBlock.HasValue && firstBlock != expectedFirstBlock.Value : firstBlock <= previous)
            {
                throw new IOException("Invalid extent logical block order");
            }

            previous = firstBlock;
        }

        return Size;
    }

    /// <summary>Validate the entire resident node before using any entry. Preallocation can extend
    /// beyond EOF, but every run must fit the logical address space and the mounted filesystem.</summary>
    internal readonly void ValidateEntries(SuperBlock superBlock, ReadOnlySpan<long> ancestors, Action<long, int> validateExtent)
    {
        if (Extents is not null)
        {
            var previousEnd = 0L;
            foreach (var extent in Extents)
            {
                if ((extent.FirstLogicalBlock < previousEnd) || (extent.LogicalEnd > uint.MaxValue)
                    || (extent.FirstPhysicalBlock <= superBlock.FirstDataBlock)
                    || ((extent.FirstPhysicalBlock + (ulong)extent.NumBlocks) > superBlock.TotalBlocks))
                {
                    throw new IOException("Invalid allocation extent range");
                }

                previousEnd = extent.LogicalEnd;
            }

            // Check complete physical claims after structural checks, including unwritten
            // preallocation beyond EOF. No child or payload reads are needed.
            if (validateExtent is not null)
            {
                foreach (var extent in Extents)
                {
                    validateExtent((long)extent.FirstPhysicalBlock, extent.NumBlocks);
                }
            }

            return;
        }

        // Inodes without an extent tree leave both arrays unset.
        if (Index is null)
        {
            return;
        }

        foreach (var entry in Index)
        {
            var block = entry.LeafPhysicalBlock;
            if (block <= superBlock.FirstDataBlock || (ulong)block >= superBlock.TotalBlocks)
            {
                throw new IOException("Extent index points outside the filesystem data blocks");
            }

            if (ancestors.IndexOf(block) >= 0)
            {
                throw new IOException("Cyclic extent index");
            }
        }

        if (validateExtent is not null)
        {
            foreach (var entry in Index)
            {
                validateExtent(entry.LeafPhysicalBlock, 1);
            }
        }
    }

    void IByteArraySerializable.WriteTo(Span<byte> buffer)
    {
        throw new NotImplementedException();
    }
}