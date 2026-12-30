//
// Copyright (c) 2008-2024, Kenneth Bell, Olof Lagerkvist and contributors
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

namespace DiscUtils.Ntfs.Internals;

/// <summary>
/// Implementation of WOF compressed files, by Olof Lagerkvist 2024
/// Registers as a reparse plugin to NtfsFileSystem class
/// 
/// More about WofCompressedData: https://devblogs.microsoft.com/oldnewthing/20190618-00/?p=102597
/// </summary>
internal static class Wof
{
    public const uint ReparsePointTagWofCompressed = 0x80000017u;

    public enum CompressionFormat
    {
        XPress4K,
        LZX,
        XPress8K,
        XPress16K,
    }

    public readonly struct WofExternalInfo
    {
        public WofExternalInfo(ReadOnlySpan<byte> buffer)
        {
            version = EndianUtilities.ToInt32LittleEndian(buffer);
            provider = EndianUtilities.ToInt32LittleEndian(buffer[4..]);
            versionV1 = EndianUtilities.ToInt32LittleEndian(buffer[8..]);
            compressionFormat = (CompressionFormat)EndianUtilities.ToInt32LittleEndian(buffer[12..]);
        }

        public readonly int version;
        public readonly int provider;
        public readonly int versionV1;
        public readonly CompressionFormat compressionFormat;
    }

    public static SparseStream OpenWofReparsePoint(File file,
                                                   StandardInformation info,
                                                   NtfsAttribute attr,
                                                   FileAccess access,
                                                   NtfsStream ntfsStream,
                                                   ReparsePointRecord reparsePoint)
    {
        if (attr.PrimaryRecord.AttributeType != AttributeType.Data
            || !string.IsNullOrWhiteSpace(attr.PrimaryRecord.Name)
            || !info.FileAttributes.HasFlag(NtfsFileAttributes.SparseFile)
            || file.GetStream(AttributeType.Data, "WofCompressedData") is not { } compressedStream)
        {
            return null;
        }

        var materialize = access.HasFlag(FileAccess.Write);
        if (materialize)
        {
            // Materialization removes the payload. Check before opening the
            // decompressor or changing the unnamed data stream.
            file.State.CheckCanRemoveAttribute(file.MftReference, compressedStream.Attribute);
        }

        var metadata = new WofExternalInfo(reparsePoint.Content);
        // A logical reader needs the payload until its decoder is closed.
        // The temporary reader used by materialization owns no lease.
        var payload = materialize
            ? compressedStream.Open(FileAccess.Read)
            : File.FileStream.OpenPublic(file, compressedStream.Attribute, FileAccess.Read);
        var decompressed = WofStream.Open(payload, attr.Length, metadata.compressionFormat);
        AligningStream aligningStream;
        try
        {
            aligningStream = new AligningStream(decompressed, Ownership.Dispose, decompressed.ChunkSize);
        }
        catch
        {
            decompressed.Dispose();
            throw;
        }

        if (!materialize)
        {
            return aligningStream;
        }

        SparseStream stream = null;
        try
        {
            using (aligningStream)
            {
                stream = attr.Open(access);
                aligningStream.CopyTo(stream);
                if (stream.Position != attr.Length)
                    throw new EndOfStreamException("Incomplete WOF materialization");
            }
            stream.Position = 0;
            file.RemoveStream(compressedStream);
            return stream;
        }
        catch
        {
            stream?.Dispose();
            throw;
        }
    }
}
