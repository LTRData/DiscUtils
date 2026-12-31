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
using DiscUtils.Streams;

namespace DiscUtils.Ext;

internal struct Extent : IByteArraySerializable
{
    public uint FirstLogicalBlock;
    public ushort FirstPhysicalBlockHi;
    public uint FirstPhysicalBlockLow;
    // ext4 reserves 0x8000 itself for the longest initialized extent.
    private const ushort MaxInitializedLength = 0x8000;
    private ushort _encodedLength;

    public bool IsUnwritten => _encodedLength > MaxInitializedLength;

    public int NumBlocks => IsUnwritten ? _encodedLength - MaxInitializedLength : _encodedLength;

    /// <summary>Exclusive logical end, widened before addition so an invalid run cannot wrap.</summary>
    public long LogicalEnd => (long)FirstLogicalBlock + NumBlocks;

    public ulong FirstPhysicalBlock => FirstPhysicalBlockLow | ((ulong)FirstPhysicalBlockHi << 32);

    public int Size => 12;

    public int ReadFrom(ReadOnlySpan<byte> buffer)
    {
        FirstLogicalBlock = EndianUtilities.ToUInt32LittleEndian(buffer);
        _encodedLength = EndianUtilities.ToUInt16LittleEndian(buffer[4..]);
        if (_encodedLength == 0)
        {
            throw new IOException("Invalid zero-length extent");
        }

        FirstPhysicalBlockHi = EndianUtilities.ToUInt16LittleEndian(buffer[6..]);
        FirstPhysicalBlockLow = EndianUtilities.ToUInt32LittleEndian(buffer[8..]);
        return 12;
    }

    void IByteArraySerializable.WriteTo(Span<byte> buffer)
    {
        throw new NotImplementedException();
    }
}