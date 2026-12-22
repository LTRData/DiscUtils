using DiscUtils.Streams;
using System;
using System.Collections.Generic;

namespace DiscUtils.Ext;

/// <summary>Dense logical content stored in the inode, with no allocated file blocks.</summary>
internal sealed class ResidentFileBuffer(byte[] data) : DiscUtils.Streams.Buffer
{
    public override bool CanRead => true;

    public override bool CanWrite => false;

    public override long Capacity => data.Length;

    public override int Read(long pos, Span<byte> buffer)
    {
        if (pos < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pos));
        }

        if (pos >= data.Length)
        {
            return 0;
        }

        var count = Math.Min(buffer.Length, data.Length - (int)pos);
        data.AsSpan((int)pos, count).CopyTo(buffer);
        return count;
    }

    public override IEnumerable<StreamExtent> GetExtentsInRange(long start, long count)
    {
        var range = new LogicalFileRange(start, count, Capacity);
        if (range.End > range.Start)
        {
            yield return new StreamExtent(range.Start, range.End - range.Start);
        }
    }

    public override void SetCapacity(long value) => throw new NotSupportedException();

    public override void Write(long pos, ReadOnlySpan<byte> buffer) => throw new NotSupportedException();
}