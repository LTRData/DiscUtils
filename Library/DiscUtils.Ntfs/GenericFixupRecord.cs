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
using DiscUtils.Streams;

namespace DiscUtils.Ntfs;

internal sealed class GenericFixupRecord : FixupRecordBase
{
    public GenericFixupRecord(int bytesPerSector)
        : base(null, bytesPerSector)
    {
    }

    public byte[] Content { get; private set; }

    protected override void Read(ReadOnlySpan<byte> buffer)
    {
        // The protected stride is 512 bytes on every volume, also one with 4096-byte sectors.
        var newContent = buffer[..((UpdateSequenceCount - 1) * Sizes.Sector)].ToArray();
        Content = newContent;
    }

    protected override ushort Write(Span<byte> buffer)
    {
        throw new NotImplementedException();
    }

    protected override int CalcSize()
    {
        throw new NotImplementedException();
    }
}