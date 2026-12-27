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
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Streams;
using DiscUtils.Streams.Compatibility;
using Buffer = DiscUtils.Streams.Buffer;

namespace DiscUtils.Ext;

internal class ExtentsFileBuffer : Buffer, IFileBuffer
{
    private readonly Context _context;
    private readonly Inode _inode;

    private readonly Action<long> _validateBlock;

    public ExtentsFileBuffer(Context context, Inode inode, Action<long> validateBlock = null)
    {
        _context = context;
        _inode = inode;
        _validateBlock = validateBlock;
    }

    public override bool CanRead => true;

    public override bool CanWrite => false;

    public override long Capacity => _inode.FileSize;

    public long? GetInitializedFirstBlock()
    {
        foreach (var extent in EnumerateExtents(0, 1))
        {
            if (!extent.IsUnwritten)
            {
                return (long)extent.FirstPhysicalBlock;
            }
        }

        return null;
    }

    private long GetBlockSize()
    {
        var blockSize = _context.SuperBlock.BlockSize;
        if (_inode.FileSize < 0 || blockSize == 0 || _inode.FileSize > (long)uint.MaxValue * blockSize)
        {
            throw new IOException("Invalid extent file size");
        }

        return blockSize;
    }

    public IEnumerable<Range<long, long>> EnumerateAllocationClusters()
    {
        // DiscUtils reports filesystem blocks even on bigalloc volumes.
        var blockSize = GetBlockSize();
        var blocks = MathUtilities.Ceil(_inode.FileSize, blockSize);
        foreach (var extent in EnumerateExtents(0, blocks))
        {
            var count = Math.Min(blocks - extent.FirstLogicalBlock, extent.NumBlocks);
            yield return new((long)extent.FirstPhysicalBlock, count);
        }
    }

    public IEnumerable<StreamExtent> EnumerateAllocationExtents()
    {
        var blockSize = GetBlockSize();
        var blocks = MathUtilities.Ceil(_inode.FileSize, blockSize);
        foreach (var extent in EnumerateExtents(0, blocks))
        {
            var remaining = _inode.FileSize - (extent.FirstLogicalBlock * blockSize);
            var length = Math.Min(remaining, extent.NumBlocks * blockSize);
            yield return new((long)extent.FirstPhysicalBlock * blockSize, length);
        }
    }

    public IEnumerable<(LogicalBlockState State, long Count, long? PhysicalBlock)> ReadLogicalBlocks(long first, Memory<byte> destination,
        bool includePartial = false)
    {
        var size = GetBlockSize();
        var length = _inode.FileSize;
        var blocks = includePartial ? MathUtilities.Ceil(length, size) : length / size;
        if (first < 0 || first > blocks)
        {
            throw new ArgumentOutOfRangeException(nameof(first));
        }

        if (destination.Length != size)
        {
            throw new ArgumentException("Expected one filesystem block", nameof(destination));
        }

        // Keep the validated extent path for this walk only. A byte read merges
        // holes and unwritten allocations, but these have different map states.
        var logical = first;
        foreach (var extent in EnumerateExtents(first, blocks))
        {
            if (logical < extent.FirstLogicalBlock)
            {
                yield return (LogicalBlockState.Unmapped, extent.FirstLogicalBlock - logical, null);
                logical = extent.FirstLogicalBlock;
            }

            var end = Math.Min(blocks, extent.LogicalEnd);
            var physical = (long)extent.FirstPhysicalBlock + (logical - extent.FirstLogicalBlock);
            if (extent.IsUnwritten)
            {
                yield return (LogicalBlockState.Unwritten, end - logical, physical);
                logical = end;
                continue;
            }

            for (; logical < end; logical++, physical++)
            {
                _validateBlock?.Invoke(physical);
                _context.RawStream.Position = checked(physical * size);
                _context.RawStream.ReadExactly(destination.Span);
                yield return (LogicalBlockState.Initialized, 1, physical);
            }
        }

        if (logical < blocks)
        {
            yield return (LogicalBlockState.Unmapped, blocks - logical, null);
        }
    }

    private ExtentCursor EnumerateExtents(long first, long blocks)
    {
        var root = _inode.Extents;
        if (root.Header.Depth > ExtentBlock.MaxMappingDepth)
        {
            throw new IOException("Invalid extent tree depth");
        }

        if (root.Header.Depth == 0)
        {
            return new ExtentCursor(root.Extents, first, blocks, uint.MaxValue, indexed: false);
        }

        // Only external indexes need cycle checks. Exactly one slot per index
        // level also determines the expected child depth during descent.
        var path = root.Header.Depth == 1 ? Array.Empty<long>() : new long[root.Header.Depth - 1];
        return new ExtentCursor(EnumerateIndex(root.Index, first, blocks, uint.MaxValue, path, 0));
    }

    // Visit each mapped run once in logical order. The next index key bounds the
    // entire preceding subtree, including a final run that starts before EOF.
    private IEnumerator<Extent> EnumerateIndex(ExtentIndex[] entries, long first, long blocks, uint limit, long[] path, int level)
    {
        for (var i = 0; i < entries.Length; i++)
        {
            var index = entries[i];
            if (index.FirstLogicalBlock >= limit)
            {
                throw new IOException("Extent index exceeds its parent range");
            }

            if (index.FirstLogicalBlock >= blocks)
            {
                yield break;
            }

            var end = i + 1 < entries.Length ? Math.Min(limit, entries[i + 1].FirstLogicalBlock) : limit;
            if (end <= first)
            {
                continue;
            }

            var childDepth = path.Length - level;
            ExtentBlock child;
            if (childDepth == 0)
            {
                child = LoadExtentBlock(index, 0, default);
            }
            else
            {
                // Include the current index but exclude stale slots from earlier branches.
                path[level] = index.LeafPhysicalBlock;
                child = LoadExtentBlock(index, childDepth, path.AsSpan(0, level + 1));
            }

            foreach (var extent in child.Header.Depth == 0
                ? new ExtentCursor(child.Extents, first, blocks, end, indexed: true)
                : new ExtentCursor(EnumerateIndex(child.Index, first, blocks, end, path, level + 1)))
            {
                yield return extent;
            }
        }
    }

    // Each consumer owns one walk. A leaf needs only its array and bounds, while
    // an index owns the recursive iterator that keeps its ancestor path alive.
    private struct ExtentCursor : IDisposable
    {
        private readonly IEnumerator<Extent> _index;
        private readonly Extent[] _entries;
        private readonly long _first;
        private readonly long _blocks;
        private readonly uint _limit;
        private int _next;

        internal ExtentCursor(IEnumerator<Extent> index)
        {
            _index = index;
        }

        internal ExtentCursor(Extent[] entries, long first, long blocks, uint limit, bool indexed)
        {
            // A rightmost child can inherit the same limit as the root, but only
            // the root may describe an empty extent tree.
            if (indexed && entries.Length == 0)
            {
                throw new IOException("Empty indexed extent leaf");
            }

            _entries = entries;
            _first = first;
            _blocks = blocks;
            _limit = limit;
        }

        public readonly ExtentCursor GetEnumerator() => this;

        public readonly Extent Current => _entries == null ? _index.Current : _entries[_next - 1];

        public bool MoveNext()
        {
            if (_entries == null)
            {
                // A default cursor represents an empty byte request.
                return _index != null && _index.MoveNext();
            }

            while (_next < _entries.Length)
            {
                var extent = _entries[_next];
                if (extent.FirstLogicalBlock >= _blocks)
                {
                    return false;
                }

                // Check the inherited boundary only on a visited run, before
                // exposing even a clipped part of it.
                if (extent.LogicalEnd > _limit)
                {
                    throw new IOException("Invalid allocation extent range");
                }

                _next++;
                if (extent.LogicalEnd > _first)
                {
                    return true;
                }
            }

            return false;
        }

        public readonly void Dispose() => _index?.Dispose();
    }

    // Partition the requested byte interval at initialized runs. Gaps and unwritten
    // allocations both read as zeroes, but only gaps disappear from physical mappings.
    private ByteRuns ReadRuns(long pos, int count)
    {
        if (pos < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pos));
        }

        var blockSize = GetBlockSize();
        if (count == 0 || pos >= _inode.FileSize)
        {
            return default;
        }

        return MapRuns(pos, pos + Math.Min(count, _inode.FileSize - pos), blockSize);
    }

    // Only bounded verity reads can request runs past logical EOF.
    private ByteRuns MapRuns(long pos, long end, long blockSize)
    {
        var extents = EnumerateExtents(pos / blockSize, MathUtilities.Ceil(end, blockSize));
        return new ByteRuns(extents, pos, end, blockSize);
    }

    // Single-use cursor. Each read owns one extent walk, including across asynchronous
    // transfers. The default value represents an empty request with no walk to dispose.
    private struct ByteRuns(ExtentCursor extents, long position, long end, long blockSize) : IDisposable
    {
        private bool _pendingData;

        public (long? Offset, int Count) Current { get; private set; }

        public readonly ByteRuns GetEnumerator() => this;

        public bool MoveNext()
        {
            // Resume the selected walk even after copying the last byte. An ancestor
            // can still report an invalid inherited index boundary on its next step.
            while (_pendingData || extents.MoveNext())
            {
                var extent = extents.Current;
                if (extent.IsUnwritten)
                {
                    continue;
                }

                var start = extent.FirstLogicalBlock * blockSize;
                if (position < start)
                {
                    // Hold this extent while the caller clears the preceding gap.
                    _pendingData = true;
                    Current = (null, (int)(start - position));
                    position = start;
                    return true;
                }

                _pendingData = false;
                var offset = ((long)extent.FirstPhysicalBlock * blockSize) + (position - start);
                var next = Math.Min(end, start + (extent.NumBlocks * blockSize));
                Current = (offset, (int)(next - position));
                position = next;
                return true;
            }

            if (position < end)
            {
                Current = (null, (int)(end - position));
                position = end;
                return true;
            }

            return false;
        }

        // A verity transfer must fit in one run. Complete validation before exposing it.
        internal (long? Offset, int Count) Single()
        {
            try
            {
                if (!MoveNext())
                {
                    throw new InvalidOperationException("Sequence contains no elements");
                }

                var run = Current;
                if (MoveNext())
                {
                    throw new InvalidOperationException("Sequence contains more than one element");
                }

                return run;
            }
            finally
            {
                Dispose();
            }
        }

        public readonly void Dispose() => extents.Dispose();
    }

    public override int Read(long pos, byte[] buffer, int offset, int count)
        => Read(pos, buffer.AsSpan(offset, count));

    public override int Read(long pos, Span<byte> buffer)
    {
        var total = 0;
        foreach (var run in ReadRuns(pos, buffer.Length))
        {
            var destination = buffer.Slice(total, run.Count);
            if (run.Offset.HasValue)
            {
                _context.RawStream.Position = run.Offset.Value;
                _context.RawStream.ReadExactly(destination);
            }
            else
            {
                destination.Clear();
            }

            total += run.Count;
        }

        return total;
    }

    public override async ValueTask<int> ReadAsync(long pos, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var total = 0;
        foreach (var run in ReadRuns(pos, buffer.Length))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var destination = buffer.Slice(total, run.Count);
            if (run.Offset.HasValue)
            {
                _context.RawStream.Position = run.Offset.Value;
                await _context.RawStream.ReadExactlyAsync(destination, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                destination.Span.Clear();
            }

            total += run.Count;
        }

        return total;
    }

    public override void Write(long pos, byte[] buffer, int offset, int count)
    {
        throw new NotImplementedException();
    }

    public override void Write(long pos, ReadOnlySpan<byte> buffer) =>
        throw new NotImplementedException();

    public override void SetCapacity(long value)
    {
        throw new NotImplementedException();
    }

    public override IEnumerable<StreamExtent> GetExtentsInRange(long start, long count)
    {
        var range = new LogicalFileRange(start, count, Capacity);
        if (range.End <= range.Start)
        {
            yield break;
        }

        var blockSize = GetBlockSize();
        foreach (var extent in EnumerateExtents(range.Start / blockSize, MathUtilities.Ceil(range.End, blockSize)))
        {
            if (!extent.IsUnwritten)
            {
                yield return range.Clip(extent.FirstLogicalBlock * blockSize, extent.NumBlocks * blockSize);
            }
        }
    }

    /// <summary>Locate the trailer by logical extent order. Neither i_blocks nor the last
    /// physical address identifies it. Do not walk unrelated data or hash subtrees.</summary>
    internal VerityDescriptor ValidateVerityMetadata()
    {
        var blockSize = GetBlockSize();
        var node = _inode.Extents;
        if (node.Header.Depth > ExtentBlock.MaxMappingDepth)
        {
            throw new IOException("Invalid extent tree depth");
        }

        Span<long> path = stackalloc long[node.Header.Depth];
        var depth = 0;
        while (node.Index != null)
        {
            var index = node.Index[^1];
            if (index.FirstLogicalBlock == uint.MaxValue)
            {
                throw new IOException("Extent index exceeds its parent range");
            }

            path[depth++] = index.LeafPhysicalBlock;
            node = LoadExtentBlock(index, node.Header.Depth - 1, path[..depth]);
        }

        if ((node.Extents.Length == 0) || node.Extents[^1].IsUnwritten)
        {
            throw new IOException("Invalid ext verity trailer mapping");
        }

        var last = node.Extents[^1];
        var trailer = (last.LogicalEnd * blockSize) - sizeof(uint);
        var start = MathUtilities.RoundUp(_inode.FileSize, 65536L);
        if (trailer < start)
        {
            throw new IOException("Invalid ext verity trailer position");
        }

        Span<byte> size = stackalloc byte[sizeof(uint)];
        _context.RawStream.Position = checked((((long)last.FirstPhysicalBlock + last.NumBlocks) * blockSize) - size.Length);
        _context.RawStream.ReadExactly(size);
        var length = EndianUtilities.ToUInt32LittleEndian(size);
        if ((length > int.MaxValue) || (length > trailer))
        {
            throw new IOException("Invalid ext verity trailer length");
        }

        var position = MathUtilities.RoundDown(trailer - length, blockSize);
        if (position < start)
        {
            throw new IOException("Invalid ext verity descriptor position");
        }

        if (length is < VerityDescriptor.HeaderSize or > VerityDescriptor.MaxSize)
        {
            throw new IOException("Invalid ext verity descriptor size");
        }

        var buffer = ArrayPool<byte>.Shared.Rent((int)length);
        try
        {
            var offset = 0;
            foreach (var run in MapRuns(position, position + length, blockSize))
            {
                if (run.Offset is not long physical)
                {
                    throw new IOException("Invalid ext verity descriptor mapping");
                }

                _context.RawStream.Position = physical;
                _context.RawStream.ReadExactly(buffer.AsSpan(offset, run.Count));
                offset += run.Count;
            }

            return VerityDescriptor.Validate(buffer.AsSpan(0, offset), _inode.FileSize, blockSize, start, position);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Position the shared stream for one verified-reader transfer within a single
    /// filesystem block. Gaps and unwritten data are logical zeros, never tree storage.</summary>
    internal Stream PrepareVerityRead(long position, Memory<byte> destination, bool tree)
    {
        var blockSize = GetBlockSize();
        var run = MapRuns(position, checked(position + destination.Length), blockSize).Single();
        if (run.Offset is long physical)
        {
            _context.RawStream.Position = physical;
            return _context.RawStream;
        }

        if (tree)
        {
            throw new IOException($"Missing ext verity tree storage at {position}");
        }

        destination.Span.Clear();
        return null;
    }

    // Each indexed inode decode creates a distinct nonempty root index array. Its identity
    // survives copies of the inode struct without retaining the file or its mapping delegate.
    internal readonly struct LeafKey(ExtentIndex[] root, ExtentIndex index, uint? seed)
    {
        private ExtentIndex[] Root { get; } = root;
        private long Block { get; } = index.LeafPhysicalBlock;
        private uint First { get; } = index.FirstLogicalBlock;
        private uint? Seed { get; } = seed;

        internal bool Matches(LeafKey other)
            => Root == other.Root && Block == other.Block && First == other.First && Seed == other.Seed;
    }

    internal sealed class LeafSnapshot(LeafKey key, byte[] bytes, ExtentBlock leaf)
    {
        internal ExtentBlock Leaf { get; } = leaf;

        internal bool Matches(LeafKey current, ReadOnlySpan<byte> fresh)
            => key.Matches(current) && fresh.SequenceEqual(bytes);
    }

    // One resident leaf per mount. The last qualifying key is only an admission hint.
    internal sealed class LeafVisit(LeafKey key, LeafSnapshot resident)
    {
        internal LeafSnapshot Resident { get; } = resident;

        internal bool IsRepeat(LeafKey current) => key.Matches(current);
    }

    private ExtentBlock LoadExtentBlock(ExtentIndex idxEntry, int expectedDepth, ReadOnlySpan<long> path)
    {
        var blockSize = _context.SuperBlock.BlockSize;

        // ValidateEntries bounded the 48-bit address by TotalBlocks, which fits the mounted stream.
        _validateBlock?.Invoke(idxEntry.LeafPhysicalBlock);
        _context.RawStream.Position = checked(idxEntry.LeafPhysicalBlock * blockSize);

        byte[] allocated = null;

        var buffer = blockSize <= 1024
            ? stackalloc byte[(int)blockSize]
            : (allocated = ArrayPool<byte>.Shared.Rent((int)blockSize)).AsSpan(0, (int)blockSize);

        try
        {
            _context.RawStream.ReadExactly(buffer);

            uint? checksumSeed = _context.SuperBlock.HasMetadataChecksum ? _inode.ChecksumSeed : null;
            // Index validation depends on the active ancestry. Only a leaf's local
            // checks are reusable. The walker still enforces the current parent limit.
            var eligible = expectedDepth == 0 && blockSize <= 4096 && _validateBlock == null
                && _inode.ValidateMapping != null && _inode.FileType == UnixFileType.Regular
                && (_inode.Flags & (InodeFlags.Verity | InodeFlags.Encrypted)) == 0;
            var previous = eligible ? _context.LastExtentLeaf : null;
            var key = eligible ? new LeafKey(_inode.Extents.Index, idxEntry, checksumSeed) : default;
            if (previous?.Resident is LeafSnapshot resident && resident.Matches(key, buffer))
            {
                if (!previous.IsRepeat(key))
                {
                    _context.LastExtentLeaf = new LeafVisit(key, resident);
                }

                return resident.Leaf;
            }

            var subBlock = new ExtentBlock();
            subBlock.ReadFrom(buffer, expectedDepth, idxEntry.FirstLogicalBlock, checksumSeed);
            subBlock.ValidateEntries(_context.SuperBlock, path, _inode.ValidateMapping);

            // Admit on a second successful visit. Never overwrite an array that a
            // suspended enumeration may still be using, even after eviction.
            if (eligible && subBlock.Header.Entries >= 32)
            {
                var snapshot = previous != null && previous.IsRepeat(key)
                    ? new LeafSnapshot(key, buffer.ToArray(), subBlock)
                    : previous?.Resident;
                _context.LastExtentLeaf = new LeafVisit(key, snapshot);
            }

            return subBlock;
        }
        finally
        {
            if (allocated is not null)
            {
                ArrayPool<byte>.Shared.Return(allocated);
            }
        }
    }
}