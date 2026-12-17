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
using LTRData.Extensions.Buffers;
using Buffer = DiscUtils.Streams.Buffer;

namespace DiscUtils.Ext;

internal class ExtentsFileBuffer : Buffer, IFileBuffer
{
    private readonly Context _context;
    private readonly Inode _inode;

    public ExtentsFileBuffer(Context context, Inode inode)
    {
        _context = context;
        _inode = inode;
    }

    public override bool CanRead => true;

    public override bool CanWrite => false;

    public override long Capacity => _inode.FileSize;

    public IEnumerable<Range<long, long>> EnumerateAllocationClusters()
    {
        var blockSize = _context.SuperBlock.BlockSize;
        if (_inode.FileSize < 0 || blockSize == 0 || _inode.FileSize > (long)uint.MaxValue * blockSize)
        {
            throw new IOException("Invalid extent file size");
        }

        // DiscUtils reports filesystem blocks even on bigalloc volumes. Count the
        // partial final block, but exclude preallocation wholly beyond EOF.
        var blocks = MathUtilities.Ceil(_inode.FileSize, blockSize);
        if (blocks == 0)
        {
            yield break;
        }

        var root = _inode.Extents;
        var path = new long[root.Header.Depth];
        foreach (var extent in EnumerateExtents(root, blocks, uint.MaxValue, path, 0))
        {
            var count = Math.Min(blocks - extent.FirstLogicalBlock, extent.NumBlocks);
            yield return new((long)extent.FirstPhysicalBlock, count);
        }
    }

    // Visit each mapped run once in logical order. The next index key bounds the
    // entire preceding subtree, including a final run that starts before EOF.
    private IEnumerable<Extent> EnumerateExtents(ExtentBlock node, long blocks, uint limit, long[] path, int depth)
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
                path[depth] = index.LeafPhysicalBlock;
                var child = LoadExtentBlock(index, node.Header.Depth - 1, path.AsSpan(0, depth + 1));
                foreach (var extent in EnumerateExtents(child, blocks, end, path, depth + 1))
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

        for (var i = 0; i < node.Extents.Length; i++)
        {
            var extent = node.Extents[i];
            if (extent.FirstLogicalBlock >= blocks)
            {
                yield break;
            }

            var end = i + 1 < node.Extents.Length ? Math.Min(limit, node.Extents[i + 1].FirstLogicalBlock) : limit;
            if ((long)extent.FirstLogicalBlock + extent.NumBlocks > end ||
                extent.FirstPhysicalBlock <= _context.SuperBlock.FirstDataBlock ||
                extent.FirstPhysicalBlock + (ulong)extent.NumBlocks > _context.SuperBlock.TotalBlocks)
            {
                throw new IOException("Invalid allocation extent range");
            }

            yield return extent;
        }
    }

    public IEnumerable<StreamExtent> EnumerateAllocationExtents()
    {
        var blockSize = (int)_context.SuperBlock.BlockSize;

        var totalRead = 0;
        var totalBytesRemaining = _inode.FileSize;

        var extents = _inode.Extents;

        while (totalBytesRemaining > 0)
        {
            var logicalBlock = (uint)(totalRead / blockSize);
            var blockOffset = (int)(totalRead - logicalBlock * blockSize);
            int numRead;

            var extent = FindExtent(extents, logicalBlock);

            if (extent == null)
            {
                numRead = (int)Math.Min(totalBytesRemaining, blockSize - blockOffset);
            }
            else if (extent.Value.FirstLogicalBlock > logicalBlock)
            {
                numRead =
                    (int)
                    Math.Min(totalBytesRemaining,
                        (extent.Value.FirstLogicalBlock - logicalBlock) * blockSize - blockOffset);
            }
            else
            {
                var physicalBlock = logicalBlock - extent.Value.FirstLogicalBlock + (long)extent.Value.FirstPhysicalBlock;
                var toRead =
                    (int)
                    Math.Min(totalBytesRemaining,
                        (extent.Value.NumBlocks - (logicalBlock - extent.Value.FirstLogicalBlock)) * blockSize - blockOffset);

                if (toRead == 0)
                {
                    numRead = blockSize;
                }
                else
                {
                    var position = physicalBlock * blockSize + blockOffset;

                    yield return new(position, toRead);

                    numRead = toRead;
                }
            }

            totalBytesRemaining -= numRead;
            totalRead += numRead;
        }
    }

    /// <summary>Logical reads see zeroes for unwritten allocations. Bound the clear by
    /// the request (already clipped to EOF) and the next possible data boundary.</summary>
    private static int ZeroBytes(Extent? extent, uint logicalBlock, int blockOffset, int blockSize, int remaining)
    {
        if (!extent.HasValue)
        {
            return Math.Min(remaining, blockSize - blockOffset);
        }

        var run = extent.Value;
        long blocks = (long)run.FirstLogicalBlock - logicalBlock;
        if (blocks <= 0)
        {
            if (!run.IsUnwritten)
            {
                return 0;
            }

            blocks += run.NumBlocks;
        }

        return (int)Math.Min(remaining, blocks * blockSize - blockOffset);
    }

    public override int Read(long pos, byte[] buffer, int offset, int count)
    {
        if (pos > _inode.FileSize)
        {
            return 0;
        }

        var blockSize = (int)_context.SuperBlock.BlockSize;

        var totalRead = 0;
        var totalBytesRemaining = (int)Math.Min(count, _inode.FileSize - pos);

        var extents = _inode.Extents;

        while (totalBytesRemaining > 0)
        {
            var logicalBlock = (uint)((pos + totalRead) / blockSize);
            var blockOffset = (int)(pos + totalRead - logicalBlock * blockSize);
            var extent = FindExtent(extents, logicalBlock);
            var numRead = ZeroBytes(extent, logicalBlock, blockOffset, blockSize, totalBytesRemaining);
            if (numRead > 0)
            {
                Array.Clear(buffer, offset + totalRead, numRead);
            }
            else
            {
                var physicalBlock = logicalBlock - extent.Value.FirstLogicalBlock + (long)extent.Value.FirstPhysicalBlock;
                var toRead =
                    (int)
                    Math.Min(totalBytesRemaining,
                        (extent.Value.NumBlocks - (logicalBlock - extent.Value.FirstLogicalBlock)) * blockSize - blockOffset);

                if (toRead == 0)
                {
                    buffer.AsSpan(offset + totalRead, blockSize).Clear();
                    numRead = blockSize;
                }
                else
                {
                    _context.RawStream.Position = physicalBlock * blockSize + blockOffset;
                    numRead = _context.RawStream.Read(buffer, offset + totalRead, toRead);
                }
            }

            totalBytesRemaining -= numRead;
            totalRead += numRead;
        }

        return totalRead;
    }

    public override async ValueTask<int> ReadAsync(long pos, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (pos > _inode.FileSize)
        {
            return 0;
        }

        var blockSize = (int)_context.SuperBlock.BlockSize;

        var totalRead = 0;
        var totalBytesRemaining = (int)Math.Min(buffer.Length, _inode.FileSize - pos);

        var extents = _inode.Extents;

        while (totalBytesRemaining > 0)
        {
            var logicalBlock = (uint)((pos + totalRead) / blockSize);
            var blockOffset = (int)(pos + totalRead - logicalBlock * blockSize);
            var extent = FindExtent(extents, logicalBlock);
            var numRead = ZeroBytes(extent, logicalBlock, blockOffset, blockSize, totalBytesRemaining);
            if (numRead > 0)
            {
                buffer.Span.Slice(totalRead, numRead).Clear();
            }
            else
            {
                var physicalBlock = logicalBlock - extent.Value.FirstLogicalBlock + (long)extent.Value.FirstPhysicalBlock;
                var toRead =
                    (int)
                    Math.Min(totalBytesRemaining,
                        (extent.Value.NumBlocks - (logicalBlock - extent.Value.FirstLogicalBlock)) * blockSize - blockOffset);

                if (toRead == 0)
                {
                    buffer.Span.Slice(totalRead, blockSize).Clear();
                    numRead = blockSize;
                }
                else
                {
                    _context.RawStream.Position = physicalBlock * blockSize + blockOffset;
                    await _context.RawStream.ReadExactlyAsync(buffer.Slice(totalRead, toRead), cancellationToken).ConfigureAwait(false);
                    numRead = toRead;
                }
            }

            totalBytesRemaining -= numRead;
            totalRead += numRead;
        }

        return totalRead;
    }

    public override int Read(long pos, Span<byte> buffer)
    {
        if (pos > _inode.FileSize)
        {
            return 0;
        }

        var blockSize = (int)_context.SuperBlock.BlockSize;

        var totalRead = 0;
        var totalBytesRemaining = (int)Math.Min(buffer.Length, _inode.FileSize - pos);

        var extents = _inode.Extents;

        while (totalBytesRemaining > 0)
        {
            var logicalBlock = (uint)((pos + totalRead) / blockSize);
            var blockOffset = (int)(pos + totalRead - logicalBlock * blockSize);
            var extent = FindExtent(extents, logicalBlock);
            var numRead = ZeroBytes(extent, logicalBlock, blockOffset, blockSize, totalBytesRemaining);
            if (numRead > 0)
            {
                buffer.Slice(totalRead, numRead).Clear();
            }
            else
            {
                var physicalBlock = logicalBlock - extent.Value.FirstLogicalBlock + (long)extent.Value.FirstPhysicalBlock;
                var toRead =
                    (int)
                    Math.Min(totalBytesRemaining,
                        (extent.Value.NumBlocks - (logicalBlock - extent.Value.FirstLogicalBlock)) * blockSize - blockOffset);

                if (toRead == 0)
                {
                    buffer.Slice(totalRead, blockSize).Clear();
                    numRead = blockSize;
                }
                else
                {
                    _context.RawStream.Position = physicalBlock * blockSize + blockOffset;
                    numRead = _context.RawStream.Read(buffer.Slice(totalRead, toRead));
                }
            }

            totalBytesRemaining -= numRead;
            totalRead += numRead;
        }

        return totalRead;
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

    public override IEnumerable<Streams.StreamExtent> GetExtentsInRange(long start, long count)
    {
        return StreamExtent.Intersect(
            SingleValueEnumerable.Get(new Streams.StreamExtent(0, Capacity)),
            new Streams.StreamExtent(start, count));
    }

    private Extent? FindExtent(ExtentBlock node, uint logicalBlock)
    {
        if (node.Index != null)
        {
            // Each validated descent consumes one level. Keep only the current lookup's path
            // so that a second lookup can legitimately visit the same blocks.
            Span<long> path = stackalloc long[ExtentBlock.MaxDepth];
            var visited = 0;
            while (node.Index != null)
            {
                var selected = 0;
                while (selected + 1 < node.Index.Length && node.Index[selected + 1].FirstLogicalBlock <= logicalBlock)
                {
                    selected++;
                }

                var index = node.Index[selected];
                path[visited++] = index.LeafPhysicalBlock;
                node = LoadExtentBlock(index, node.Header.Depth - 1, path[..visited]);
            }
        }

        if (node.Extents != null)
        {
            Extent? entry = null;

            if (node.Extents.Length == 0)
            {
                return null;
            }

            if (node.Extents[0].FirstLogicalBlock >= logicalBlock)
            {
                return node.Extents[0];
            }

            for (var i = 0; i < node.Extents.Length; ++i)
            {
                if (node.Extents[i].FirstLogicalBlock > logicalBlock)
                {
                    entry = node.Extents[i - 1];
                    break;
                }
            }

            entry ??= node.Extents[node.Extents.Length - 1];

            // The search can select the predecessor of a hole. Once an unwritten
            // allocation ends, neither the gap nor the next block belongs to it.
            if (entry.Value.IsUnwritten && logicalBlock - entry.Value.FirstLogicalBlock >= entry.Value.NumBlocks)
            {
                return null;
            }

            return entry;
        }

        return null;
    }

    private ExtentBlock LoadExtentBlock(ExtentIndex idxEntry, int expectedDepth, ReadOnlySpan<long> path)
    {
        var blockSize = _context.SuperBlock.BlockSize;

        // ValidateIndexes bounded the 48-bit address by TotalBlocks, which fits the mounted stream.
        _context.RawStream.Position = checked(idxEntry.LeafPhysicalBlock * blockSize);

        byte[] allocated = null;

        var buffer = blockSize <= 1024
            ? stackalloc byte[(int)blockSize]
            : (allocated = ArrayPool<byte>.Shared.Rent((int)blockSize)).AsSpan(0, (int)blockSize);

        try
        {
            _context.RawStream.ReadExactly(buffer);

            var subBlock = new ExtentBlock();
            subBlock.ReadFrom(buffer, expectedDepth, idxEntry.FirstLogicalBlock);
            subBlock.ValidateIndexes(_context.SuperBlock, path);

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