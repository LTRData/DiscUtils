//
// Copyright (c) 2016, Bianco Veigel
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


using DiscUtils.Streams;
using System;
using System.IO;

namespace DiscUtils.Xfs;

internal struct Extent : IByteArraySerializable
{
    /// <summary>
    /// Number of Blocks
    /// </summary>
    public uint BlockCount { get; private set; }

    public ulong StartBlock { get; private set; }

    public ulong StartOffset { get; private set; }

    public ExtentFlag Flag { get; private set; }

    public int Size => 16;

    public int ReadFrom(ReadOnlySpan<byte> buffer)
    {
        var lower = EndianUtilities.ToUInt64BigEndian(buffer[0x8..]);
        var middle = EndianUtilities.ToUInt64BigEndian(buffer[0x6..]);
        var upper = EndianUtilities.ToUInt64BigEndian(buffer);
        BlockCount = (uint)(lower & 0x001FFFFF);
        StartBlock = (middle >> 5) & 0x000FFFFFFFFFFFFF;
        StartOffset = (upper >> 9) & 0x003FFFFFFFFFFFFF;
        Flag = (ExtentFlag)(buffer[0] >> 7);
        return Size;
    }

    void IByteArraySerializable.WriteTo(Span<byte> buffer)
    {
        throw new NotImplementedException();
    }

    public long GetOffset(Context context) => GetOffset(context, StartBlock, BlockCount);

    public static long GetOffset(Context context, ulong block, uint count = 1)
    {
        var sb = context.SuperBlock;
        var bits = sb.AgBlocksLog2;
        if (bits > 32 || sb.AgBlocks == 0 || sb.AgBlocks > (1UL << bits) ||
            (bits > 0 && sb.AgBlocks <= (1UL << (bits - 1))) ||
            sb.BlocksizeLog2 is < 9 or > 16 || sb.Blocksize != (1U << sb.BlocksizeLog2))
        {
            throw new IOException("Invalid XFS block geometry");
        }

        // The encoded AG stride is a power of two, the on-disk stride need not be.
        var group = block >> bits;
        var index = block & ((1UL << bits) - 1);
        if (group >= sb.AgCount || count == 0 || index + count > sb.AgBlocks)
        {
            throw new IOException("Invalid XFS allocation group range");
        }

        var start = (group * sb.AgBlocks) + index;
        if (start + count > sb.DataBlocks || start + count > (ulong)context.RawStream.Length / sb.Blocksize)
        {
            throw new IOException("XFS allocation exceeds the data device");
        }

        return (long)(start * sb.Blocksize);
    }

    public byte[] GetData(Context context)
    {
        return GetData(context, 0, context.SuperBlock.Blocksize * BlockCount);
    }

    public byte[] GetData(Context context, long offset, uint count)
    {
        context.RawStream.Position = GetOffset(context) + offset;
        return context.RawStream.ReadExactly((int)count);
    }

    /// <inheritdoc />
    public override string ToString()
    {
        return $"[{StartOffset},{StartBlock},{BlockCount},{Flag}]";
    }
}
