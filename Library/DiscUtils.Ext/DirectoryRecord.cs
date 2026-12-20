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
using System.Text;
using DiscUtils.CoreCompat;
using DiscUtils.Streams;

namespace DiscUtils.Ext;

internal struct DirectoryRecord : IByteArraySerializable
{
    private readonly Encoding _nameEncoding;

    public uint Inode;
    public string Name;

    public DirectoryRecord(Encoding nameEncoding) : this()
    {
        _nameEncoding = nameEncoding;
    }

    public int Size { get; private set; }

    // The caller supplies exactly the remainder of one directory block.
    public int ReadFrom(ReadOnlySpan<byte> buffer) => ReadFrom(buffer, false);

    internal int ReadFrom(ReadOnlySpan<byte> buffer, bool fullLinearBlock, bool raw = false)
    {
        if (buffer.Length < 12)
        {
            throw new IOException("Incomplete ext directory record");
        }

        Inode = EndianUtilities.ToUInt32LittleEndian(buffer);
        Size = RecordLength(buffer);
        // Linux also accepts both full-block encodings on smaller blocks. Restrict
        // this to live records at the start of complete checksum-free linear blocks.
        if (fullLinearBlock && Inode != 0 && Size is 0 or ushort.MaxValue)
        {
            Size = buffer.Length;
        }

        // Names are limited to 255 bytes. Converted volumes can retain a type
        // in byte 7 even after FILETYPE is cleared. Never use it to classify entries.
        var nameLen = buffer[6];
        if (Size < 12 || (Size % 4) != 0 || Size > buffer.Length || nameLen > Size - 8)
        {
            throw new IOException("Invalid ext directory record length");
        }

        if (Inode != 0)
        {
            var name = buffer.Slice(8, nameLen);
            if (name.IsEmpty || name.IndexOfAny((byte)0, (byte)'/') >= 0)
            {
                throw new IOException("Invalid ext directory entry name");
            }

            Name = raw
                ? EncodingUtilities.GetLatin1Encoding().GetString(name)
                : _nameEncoding.GetString(name).SanitizeFileName();
        }

        return Size;
    }

    // A full 64 KiB record has two encodings in the 16-bit rec_len field.
    internal static int RecordLength(ReadOnlySpan<byte> buffer)
    {
        var length = EndianUtilities.ToUInt16LittleEndian(buffer[4..]);
        return buffer.Length == 65536 && length is 0 or ushort.MaxValue ? 65536 : length;
    }

    void IByteArraySerializable.WriteTo(Span<byte> buffer)
    {
        throw new NotImplementedException();
    }
}