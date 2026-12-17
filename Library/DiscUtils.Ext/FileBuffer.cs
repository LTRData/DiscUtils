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
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Streams;
using DiscUtils.Streams.Compatibility;
using LTRData.Extensions.Buffers;
using Buffer = DiscUtils.Streams.Buffer;

namespace DiscUtils.Ext;

internal class FileBuffer : Buffer, IFileBuffer
{
    private readonly Context _context;
    private readonly Inode _inode;

    public FileBuffer(Context context, Inode inode)
    {
        _context = context;
        _inode = inode;
    }

    public override bool CanRead => true;

    public override bool CanWrite => false;

    public override long Capacity => _inode.FileSize;

    // Legacy maps store 32-bit filesystem block numbers. A zero at any level
    // represents a hole. Validate every other pointer before seeking or publishing it.
    private long BlockOffset(uint block)
    {
        if (block == 0)
        {
            return 0;
        }

        var sb = _context.SuperBlock;
        if (block <= sb.FirstDataBlock || block >= sb.TotalBlocks)
        {
            throw new IOException("Invalid ext block pointer");
        }

        return (long)block * sb.BlockSize;
    }

    private (uint Block, int? Outer, int? Inner) GetBlockPath(long logical)
    {
        if (logical < _inode.DirectBlocks.Length)
        {
            return (_inode.DirectBlocks[logical], null, null);
        }

        logical -= _inode.DirectBlocks.Length;
        var entries = _context.SuperBlock.BlockSize / sizeof(uint);
        if (logical < entries)
        {
            return (_inode.IndirectBlock, null, (int)logical);
        }

        logical -= entries;
        if (logical < (long)entries * entries)
        {
            return (_inode.DoubleIndirectBlock, (int)(logical / entries), (int)(logical % entries));
        }

        throw new NotSupportedException("Triple indirection");
    }

    private long ResolveBlock(long logical)
    {
        var path = GetBlockPath(logical);
        var offset = BlockOffset(path.Block);
        if (offset != 0 && path.Outer.HasValue)
        {
            _context.RawStream.Position = offset + (path.Outer.Value * sizeof(uint));
            offset = BlockOffset(EndianUtilities.ReadUInt32LittleEndian(_context.RawStream));
        }

        if (offset != 0 && path.Inner.HasValue)
        {
            _context.RawStream.Position = offset + (path.Inner.Value * sizeof(uint));
            offset = BlockOffset(EndianUtilities.ReadUInt32LittleEndian(_context.RawStream));
        }

        return offset;
    }

    private async ValueTask<long> ResolveBlockAsync(long logical, CancellationToken cancellationToken)
    {
        var path = GetBlockPath(logical);
        var offset = BlockOffset(path.Block);
        if (offset != 0 && path.Outer.HasValue)
        {
            _context.RawStream.Position = offset + (path.Outer.Value * sizeof(uint));
            offset = BlockOffset(await EndianUtilities.ReadUInt32LittleEndianAsync(_context.RawStream, cancellationToken).ConfigureAwait(false));
        }

        if (offset != 0 && path.Inner.HasValue)
        {
            _context.RawStream.Position = offset + (path.Inner.Value * sizeof(uint));
            offset = BlockOffset(await EndianUtilities.ReadUInt32LittleEndianAsync(_context.RawStream, cancellationToken).ConfigureAwait(false));
        }

        return offset;
    }

    public IEnumerable<StreamExtent> EnumerateAllocationExtents()
    {
        // i_blocks counts sectors including metadata. Only i_size bounds logical lookups.
        var blockSize = _context.SuperBlock.BlockSize;
        var blocks = MathUtilities.Ceil(CheckedLength(), blockSize);
        for (var logical = 0L; logical < blocks; logical++)
        {
            var offset = ResolveBlock(logical);
            if (offset != 0)
            {
                yield return new(offset, Math.Min(blockSize, _inode.FileSize - (logical * blockSize)));
            }
        }
    }

    public IEnumerable<Range<long, long>> EnumerateAllocationClusters()
    {
        foreach (var extent in EnumerateAllocationExtents())
        {
            yield return new(extent.Start / _context.SuperBlock.BlockSize, 1);
        }
    }

    private long CheckedLength()
        => _inode.FileSize >= 0 ? _inode.FileSize : throw new IOException("Invalid ext file size");

    private int ReadCount(long pos, int count)
    {
        if (pos < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pos));
        }

        var length = CheckedLength();
        return pos >= length ? 0 : (int)Math.Min(count, length - pos);
    }

    public override int Read(long pos, byte[] buffer, int offset, int count)
        => Read(pos, buffer.AsSpan(offset, count));

    public override int Read(long pos, Span<byte> buffer)
    {
        var count = ReadCount(pos, buffer.Length);
        var blockSize = (int)_context.SuperBlock.BlockSize;
        var total = 0;
        while (total < count)
        {
            var offset = ResolveBlock(pos / blockSize);
            var within = (int)(pos % blockSize);
            var size = Math.Min(count - total, blockSize - within);
            var destination = buffer.Slice(total, size);
            if (offset == 0)
            {
                destination.Clear();
            }
            else
            {
                _context.RawStream.Position = offset + within;
                _context.RawStream.ReadExactly(destination);
            }

            pos += size;
            total += size;
        }

        return total;
    }

    public override async ValueTask<int> ReadAsync(long pos, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var count = ReadCount(pos, buffer.Length);
        var blockSize = (int)_context.SuperBlock.BlockSize;
        var total = 0;
        while (total < count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var offset = await ResolveBlockAsync(pos / blockSize, cancellationToken).ConfigureAwait(false);
            var within = (int)(pos % blockSize);
            var size = Math.Min(count - total, blockSize - within);
            var destination = buffer.Slice(total, size);
            if (offset == 0)
            {
                destination.Span.Clear();
            }
            else
            {
                _context.RawStream.Position = offset + within;
                await _context.RawStream.ReadExactlyAsync(destination, cancellationToken).ConfigureAwait(false);
            }

            pos += size;
            total += size;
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

    public override IEnumerable<Streams.StreamExtent> GetExtentsInRange(long start, long count)
    {
        return StreamExtent.Intersect(
            SingleValueEnumerable.Get(new Streams.StreamExtent(0, Capacity)),
            new Streams.StreamExtent(start, count));
    }
}