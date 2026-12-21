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

    public bool HasInitializedFirstBlock()
        => EnumerateExtents(0, 1).Any(static extent => !extent.IsUnwritten);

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

    private IEnumerable<Extent> EnumerateExtents(long first, long blocks)
    {
        var root = _inode.Extents;
        if (root.Header.Depth > ExtentBlock.MaxMappingDepth)
        {
            throw new IOException("Invalid extent tree depth");
        }

        return EnumerateExtents(root, first, blocks, uint.MaxValue, new long[root.Header.Depth], 0);
    }

    // Visit each mapped run once in logical order. The next index key bounds the
    // entire preceding subtree, including a final run that starts before EOF.
    private IEnumerable<Extent> EnumerateExtents(ExtentBlock node, long first, long blocks, uint limit, long[] path, int depth)
    {
        if (node.Index != null)
        {
            for (var i = 0; i < node.Index.Length; i++)
            {
                var index = node.Index[i];
                if (index.FirstLogicalBlock >= limit)
                {
                    throw new IOException("Extent index exceeds its parent range");
                }

                if (index.FirstLogicalBlock >= blocks)
                {
                    yield break;
                }

                var end = i + 1 < node.Index.Length ? Math.Min(limit, node.Index[i + 1].FirstLogicalBlock) : limit;
                if (end <= first)
                {
                    continue;
                }

                path[depth] = index.LeafPhysicalBlock;
                var child = LoadExtentBlock(index, node.Header.Depth - 1, path.AsSpan(0, depth + 1));
                foreach (var extent in EnumerateExtents(child, first, blocks, end, path, depth + 1))
                {
                    yield return extent;
                }
            }

            yield break;
        }

        if (depth != 0 && node.Extents.Length == 0)
        {
            throw new IOException("Empty indexed extent leaf");
        }

        foreach (var extent in node.Extents)
        {
            if (extent.FirstLogicalBlock >= blocks)
            {
                yield break;
            }

            // Local ranges are valid. Check the inherited boundary only when the walk
            // reaches this run, before exposing even a clipped part of it.
            if (extent.LogicalEnd > limit)
            {
                throw new IOException("Invalid allocation extent range");
            }

            if (extent.LogicalEnd > first)
            {
                yield return extent;
            }
        }
    }

    // Partition the requested byte interval at initialized runs. Gaps and unwritten
    // allocations both read as zeroes, but only gaps disappear from physical mappings.
    private IEnumerable<(long? Offset, int Count)> ReadRuns(long pos, int count)
    {
        if (pos < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pos));
        }

        var blockSize = GetBlockSize();
        if (count == 0 || pos >= _inode.FileSize)
        {
            yield break;
        }

        var end = pos + Math.Min(count, _inode.FileSize - pos);
        foreach (var extent in EnumerateExtents(pos / blockSize, MathUtilities.Ceil(end, blockSize)))
        {
            if (extent.IsUnwritten)
            {
                continue;
            }

            var start = extent.FirstLogicalBlock * blockSize;
            if (pos < start)
            {
                yield return (null, (int)(start - pos));
                pos = start;
            }

            var offset = ((long)extent.FirstPhysicalBlock * blockSize) + (pos - start);
            var next = Math.Min(end, start + (extent.NumBlocks * blockSize));
            yield return (offset, (int)(next - pos));
            pos = next;
        }

        if (pos < end)
        {
            yield return (null, (int)(end - pos));
        }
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

            var subBlock = new ExtentBlock();
            uint? checksumSeed = _context.SuperBlock.HasMetadataChecksum ? _inode.ChecksumSeed : null;
            subBlock.ReadFrom(buffer, expectedDepth, idxEntry.FirstLogicalBlock, checksumSeed);
            subBlock.ValidateEntries(_context.SuperBlock, path);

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