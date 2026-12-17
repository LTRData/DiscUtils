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
        if (_inode.FileSize == 0)
        {
            yield break;
        }

        var blockSize = (int)_context.SuperBlock.BlockSize;

        var totalRead = 0;
        var totalBlocksRemaining = _inode.FileSize;

        var extents = _inode.Extents;

        while (totalBlocksRemaining > 0)
        {
            var logicalBlock = (uint)totalRead;

            int numRead;

            var extent = FindExtent(extents, logicalBlock);

            if (extent == null)
            {
                numRead = 1;
            }
            else if (extent.Value.FirstLogicalBlock > logicalBlock)
            {
                numRead =
                    (int)
                    Math.Min(totalBlocksRemaining,
                        extent.Value.FirstLogicalBlock - logicalBlock);
            }
            else
            {
                var physicalBlock = logicalBlock - extent.Value.FirstLogicalBlock + (long)extent.Value.FirstPhysicalBlock;
                var toRead =
                    (int)
                    Math.Min(totalBlocksRemaining,
                        extent.Value.NumBlocks - (logicalBlock - extent.Value.FirstLogicalBlock));

                if (toRead == 0)
                {
                    numRead = blockSize;
                }
                else
                {
                    yield return new(physicalBlock, toRead);
                }

                numRead = toRead;
            }

            totalBlocksRemaining -= numRead;
            totalRead += numRead;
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
            int numRead;

            var extent = FindExtent(extents, logicalBlock);

            if (extent == null)
            {
                numRead = Math.Min(totalBytesRemaining, blockSize - blockOffset);

                Array.Clear(buffer, offset + totalRead, numRead);
            }
            else if (extent.Value.FirstLogicalBlock > logicalBlock)
            {
                numRead =
                    (int)
                    Math.Min(totalBytesRemaining,
                        (extent.Value.FirstLogicalBlock - logicalBlock) * blockSize - blockOffset);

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
            int numRead;

            var extent = FindExtent(extents, logicalBlock);

            if (extent == null)
            {
                numRead = Math.Min(totalBytesRemaining, blockSize - blockOffset);

                buffer.Span.Slice(totalRead, numRead).Clear();
            }
            else if (extent.Value.FirstLogicalBlock > logicalBlock)
            {
                numRead =
                    (int)
                    Math.Min(totalBytesRemaining,
                        (extent.Value.FirstLogicalBlock - logicalBlock) * blockSize - blockOffset);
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
            int numRead;

            var extent = FindExtent(extents, logicalBlock);

            if (extent == null)
            {
                numRead = Math.Min(totalBytesRemaining, blockSize - blockOffset);

                buffer.Slice(totalRead, numRead).Clear();
            }
            else if (extent.Value.FirstLogicalBlock > logicalBlock)
            {
                numRead =
                    (int)
                    Math.Min(totalBytesRemaining,
                        (extent.Value.FirstLogicalBlock - logicalBlock) * blockSize - blockOffset);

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