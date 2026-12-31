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
using Buffer = DiscUtils.Streams.Buffer;

namespace DiscUtils.Ext;

internal class FileBuffer : Buffer, IFileBuffer
{
    private readonly Context _context;
    private readonly Inode _inode;

    private readonly Action<long> _validateBlock;

    public FileBuffer(Context context, Inode inode, Action<long> validateBlock = null)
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
        var offset = ResolveBlock(0, out _);
        return offset == 0 ? null : offset / _context.SuperBlock.BlockSize;
    }

    // Legacy maps and external attribute pointers both reserve zero for absence.
    internal static bool IsValidBlock(SuperBlock sb, ulong block)
        => (block == 0) || ((block > sb.FirstDataBlock) && (block < sb.TotalBlocks));

    internal static void ValidateBlock(SuperBlock sb, uint block)
    {
        if (!IsValidBlock(sb, block))
        {
            throw new IOException("Invalid ext block pointer");
        }
    }

    private long BlockOffset(uint block, bool direct = false)
    {
        ValidateBlock(_context.SuperBlock, block);
        if (block != 0)
        {
            // Namespace direct slots were checked together at inode construction.
            // Internal readers still need their own per-transfer checks.
            if (!direct)
            {
                _inode.ValidateMapping?.Invoke(block, 1);
            }

            _validateBlock?.Invoke(block);
        }

        return (long)block * _context.SuperBlock.BlockSize;
    }

    private (uint Block, int? Top, int? Outer, int? Inner) GetBlockPath(long logical)
    {
        if (logical < _inode.DirectBlocks.Length)
        {
            return (_inode.DirectBlocks[logical], null, null, null);
        }

        logical -= _inode.DirectBlocks.Length;
        var entries = _context.SuperBlock.BlockSize / sizeof(uint);
        if (logical < entries)
        {
            return (_inode.IndirectBlock, null, null, (int)logical);
        }

        logical -= entries;
        if (logical < (long)entries * entries)
        {
            return (_inode.DoubleIndirectBlock, null, (int)(logical / entries), (int)(logical % entries));
        }

        logical -= (long)entries * entries;
        var branchSize = (long)entries * entries;
        if (logical < branchSize * entries)
        {
            return (_inode.TripleIndirectBlock, (int)(logical / branchSize),
                (int)((logical / entries) % entries), (int)(logical % entries));
        }

        throw new IOException("Ext logical block exceeds the legacy block map");
    }

    public IEnumerable<(LogicalBlockState State, long Count, long? PhysicalBlock)> ReadLogicalBlocks(long first, Memory<byte> destination,
        bool includePartial = false)
    {
        var size = _context.SuperBlock.BlockSize;
        var length = CheckedLength();
        var blocks = includePartial ? MathUtilities.Ceil(length, size) : length / size;
        if (first < 0 || first > blocks)
        {
            throw new ArgumentOutOfRangeException(nameof(first));
        }

        if (destination.Length != size)
        {
            throw new ArgumentException("Expected one filesystem block", nameof(destination));
        }

        var logical = first;
        while (logical < blocks)
        {
            var offset = ResolveBlock(logical, out var count);
            if (offset == 0)
            {
                count = Math.Min(count, blocks - logical);
                yield return (LogicalBlockState.Unmapped, count, null);
            }
            else
            {
                _context.RawStream.Position = offset;
                _context.RawStream.ReadExactly(destination.Span);
                yield return (LogicalBlockState.Initialized, 1, offset / size);
            }

            logical += count;
        }
    }

    private long ResolveBlock(long logical, out long count)
    {
        // A missing indirect pointer covers the rest of that subtree. Count from
        // the requested slot, without following pointers in the next subtree.
        var entries = (long)_context.SuperBlock.BlockSize / sizeof(uint);
        count = 1;
        var path = GetBlockPath(logical);
        var offset = BlockOffset(path.Block, direct: !path.Inner.HasValue);
        if (path.Top.HasValue)
        {
            if (offset == 0)
            {
                count = ((entries - path.Top.Value) * entries - path.Outer.Value) * entries - path.Inner.Value;
                return 0;
            }

            _context.RawStream.Position = offset + (path.Top.Value * sizeof(uint));
            offset = BlockOffset(EndianUtilities.ReadUInt32LittleEndian(_context.RawStream));
        }

        if (path.Outer.HasValue)
        {
            if (offset == 0)
            {
                count = (entries - path.Outer.Value) * entries - path.Inner.Value;
                return 0;
            }

            _context.RawStream.Position = offset + (path.Outer.Value * sizeof(uint));
            offset = BlockOffset(EndianUtilities.ReadUInt32LittleEndian(_context.RawStream));
        }

        if (path.Inner.HasValue)
        {
            if (offset == 0)
            {
                count = entries - path.Inner.Value;
                return 0;
            }

            _context.RawStream.Position = offset + (path.Inner.Value * sizeof(uint));
            offset = BlockOffset(EndianUtilities.ReadUInt32LittleEndian(_context.RawStream));
        }

        return offset;
    }

    private async ValueTask<long> ResolveBlockAsync(long logical, CancellationToken cancellationToken)
    {
        var path = GetBlockPath(logical);
        var offset = BlockOffset(path.Block, direct: !path.Inner.HasValue);
        if (offset != 0 && path.Top.HasValue)
        {
            _context.RawStream.Position = offset + (path.Top.Value * sizeof(uint));
            offset = BlockOffset(await EndianUtilities.ReadUInt32LittleEndianAsync(_context.RawStream, cancellationToken).ConfigureAwait(false));
        }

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
        foreach (var block in EnumerateBlocks(0, MathUtilities.Ceil(CheckedLength(), blockSize)))
        {
            yield return new StreamExtent(block.Offset, Math.Min(blockSize, Capacity - (block.Logical * blockSize)));
        }
    }

    private IEnumerable<(long Logical, long Offset)> EnumerateBlocks(long first, long blocks)
    {
        var blockSize = _context.SuperBlock.BlockSize;
        var entries = blockSize / sizeof(uint);
        var doubleSize = (long)entries * entries;
        if (blocks > _inode.DirectBlocks.Length + entries + doubleSize + doubleSize * entries)
        {
            throw new IOException("Ext file size exceeds the legacy block map");
        }

        var logical = 0L;
        for (; logical < _inode.DirectBlocks.Length; logical++)
        {
            if (logical >= blocks)
            {
                yield break;
            }

            var pointer = _inode.DirectBlocks[logical];
            if (logical >= first && pointer != 0)
            {
                yield return (logical, BlockOffset(pointer, direct: true));
            }
        }

        foreach (var extent in EnumerateBranch(_inode.IndirectBlock, logical, 1, entries, first, blocks))
        {
            yield return extent;
        }

        logical += entries;
        foreach (var extent in EnumerateBranch(_inode.DoubleIndirectBlock, logical, 2, doubleSize, first, blocks))
        {
            yield return extent;
        }

        logical += doubleSize;
        foreach (var extent in EnumerateBranch(_inode.TripleIndirectBlock, logical, 3, doubleSize * entries, first, blocks))
        {
            yield return extent;
        }
    }

    // Depth is determined by the inode slot and decreases at each level.
    // Missing pointers skip their entire logical subtree.
    private IEnumerable<(long Logical, long Offset)> EnumerateBranch(uint pointer, long logical, int depth,
        long capacity, long first, long blocks)
    {
        if (pointer == 0 || logical >= blocks || logical + capacity <= first)
        {
            yield break;
        }

        var offset = BlockOffset(pointer);
        var entries = _context.SuperBlock.BlockSize / sizeof(uint);
        var childCapacity = capacity / entries;
        var firstIndex = Math.Max(0, first - logical) / childCapacity;
        logical += firstIndex * childCapacity;
        for (var index = firstIndex; index < entries && logical < blocks; index++, logical += childCapacity)
        {
            _context.RawStream.Position = offset + index * sizeof(uint);
            var child = EndianUtilities.ReadUInt32LittleEndian(_context.RawStream);
            if (child == 0)
            {
                continue;
            }

            // Only indirect blocks need their own iterator. Validate each data
            // pointer at its yield point without reading the next word ahead.
            if (depth == 1)
            {
                yield return (logical, BlockOffset(child));
                continue;
            }

            foreach (var extent in EnumerateBranch(child, logical, depth - 1, childCapacity, first, blocks))
            {
                yield return extent;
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
            var offset = ResolveBlock(pos / blockSize, out _);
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

    public override IEnumerable<StreamExtent> GetExtentsInRange(long start, long count)
    {
        var range = new LogicalFileRange(start, count, CheckedLength());
        if (range.End <= range.Start)
        {
            yield break;
        }

        var blockSize = _context.SuperBlock.BlockSize;
        foreach (var block in EnumerateBlocks(range.Start / blockSize, MathUtilities.Ceil(range.End, blockSize)))
        {
            yield return range.Clip(block.Logical * blockSize, blockSize);
        }
    }
}