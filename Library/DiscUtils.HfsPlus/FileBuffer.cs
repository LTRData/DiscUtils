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

namespace DiscUtils.HfsPlus;

internal sealed class FileBuffer : Buffer
{
    private readonly ForkData _baseData;
    private readonly CatalogNodeId _cnid;
    private readonly Context _context;
    private readonly bool _resourceFork;

    public FileBuffer(Context context, ForkData baseData, CatalogNodeId catalogNodeId, bool resourceFork = false)
    {
        _context = context;
        _baseData = baseData;
        _cnid = catalogNodeId;
        _resourceFork = resourceFork;
    }

    public override bool CanRead => true;

    public override bool CanWrite => false;

    public override long Capacity => _baseData.LogicalSize <= long.MaxValue
        ? (long)_baseData.LogicalSize
        : throw new IOException("HFS+ fork exceeds the supported size");

    public IEnumerable<StreamExtent> EnumerateAllocationExtents() => GetRanges(0, Capacity);

    private IEnumerable<StreamExtent> GetRanges(long position, long count)
    {
        var blockSize = _context.VolumeHeader.BlockSize;
        if (blockSize < 512 || (blockSize & (blockSize - 1)) != 0 ||
            _baseData.LogicalSize > (ulong)_baseData.TotalBlocks * blockSize)
        {
            throw new IOException("Invalid HFS+ fork geometry");
        }

        if (position < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(position));
        }

        var remaining = Math.Min(count, Capacity - position);
        var blocksSeen = 0U;
        var descriptors = _baseData.Extents;
        while (remaining > 0)
        {
            foreach (var descriptor in descriptors)
            {
                var blocks = descriptor.BlockCount;
                if (blocks == 0 || blocks > _baseData.TotalBlocks - blocksSeen ||
                    (ulong)descriptor.StartBlock + blocks > _context.VolumeHeader.TotalBlocks)
                {
                    throw new IOException("Invalid HFS+ extent descriptor");
                }

                var physical = (ulong)descriptor.StartBlock * blockSize;
                var size = (ulong)blocks * blockSize;
                if (physical + size > (ulong)_context.RawStream.Length)
                {
                    throw new IOException("HFS+ extent exceeds the backing stream");
                }

                var offset = position - ((long)blocksSeen * blockSize);
                blocksSeen += blocks;
                if (offset >= (long)size)
                {
                    continue;
                }

                var length = Math.Min(remaining, (long)size - offset);
                yield return new StreamExtent((long)physical + offset, length);
                remaining -= length;
                position += length;
                if (remaining == 0)
                {
                    yield break;
                }
            }

            // Overflow keys count allocation blocks in this fork, including all previous records.
            var key = new ExtentKey(_cnid, blocksSeen, _resourceFork);
            if (_cnid == CatalogNodeId.ExtentsFileId || _context.ExtentsOverflow?.Find(key) is not { Length: 64 } record)
            {
                throw new IOException($"Missing or invalid HFS+ extent record: {key}");
            }

            descriptors = new ExtentDescriptor[8];
            for (var i = 0; i < descriptors.Length; i++)
            {
                descriptors[i] = EndianUtilities.ToStruct<ExtentDescriptor>(record, i * 8);
            }
        }
    }

    public override int Read(long pos, byte[] buffer, int offset, int count)
        => Read(pos, buffer.AsSpan(offset, count));

    public override int Read(long pos, Span<byte> buffer)
    {
        var total = 0;
        var stream = _context.RawStream;
        foreach (var range in GetRanges(pos, buffer.Length))
        {
            stream.Position = range.Start;
            stream.ReadExactly(buffer.Slice(total, (int)range.Length));
            total += (int)range.Length;
        }

        return total;
    }

    public override async ValueTask<int> ReadAsync(long pos, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        var stream = _context.RawStream;
        foreach (var range in GetRanges(pos, buffer.Length))
        {
            stream.Position = range.Start;
            await stream.ReadExactlyAsync(buffer.Slice(total, (int)range.Length), cancellationToken).ConfigureAwait(false);
            total += (int)range.Length;
        }

        return total;
    }

    public override void Write(long pos, byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException();
    }

    public override void Write(long pos, ReadOnlySpan<byte> buffer) =>
        throw new NotSupportedException();

    public override void SetCapacity(long value)
    {
        throw new NotSupportedException();
    }

    public override IEnumerable<StreamExtent> GetExtentsInRange(long start, long count)
        => SingleValueEnumerable.Get(new StreamExtent(start, Math.Min(start + count, Capacity) - start));
}
