//
// Copyright (c) 2017, Bianco Veigel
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
using System.IO.Compression;
using DiscUtils.Compression;
using DiscUtils.Streams;
using lzo.net;
#if NET462_OR_GREATER || NETSTANDARD || NETCOREAPP
using ZstdSharp;
#endif

namespace DiscUtils.Btrfs.Base.Items;

/// <summary>
/// The contents of a file
/// </summary>
internal class ExtentData : BaseItem
{
    public ExtentData(Key key) : base(key) { }

    /// <summary>
    ///  generation 
    /// </summary>
    public ulong Generation { get; private set; }

    /// <summary>
    /// Upper bound on the decoded extent size (ram_bytes).
    /// </summary>
    public ulong DecodedSize { get; private set; }

    /// <summary>
    ///  compression (0=none, 1=zlib, 2=LZO) 
    /// </summary>
    public ExtentDataCompression Compression { get; private set; }

    /// <summary>
    ///  encryption (0=none) 
    /// </summary>
    public bool Encryption { get; private set; }

    /// <summary>
    ///  type (0=inline, 1=regular, 2=prealloc) 
    /// </summary>
    public ExtentDataType Type { get; private set; }

    /// <summary>
    /// If the extent is inline, the bytes are the data bytes (n bytes in case no compression/encryption/other encoding is used)
    /// </summary>
    public byte[] InlineData { get; private set; }

    /// <summary>
    ///  (ea) logical address of extent. If this is zero, the extent is sparse and consists of all zeroes. 
    /// </summary>
    public ulong ExtentAddress { get; private set; }

    /// <summary>
    ///  (es) size of extent 
    /// </summary>
    public ulong ExtentSize { get; private set; }

    /// <summary>
    ///  (o) offset within the extent 
    /// </summary>
    public ulong ExtentOffset { get; private set; }

    /// <summary>
    ///  (s) logical number of bytes in file 
    /// </summary>
    public ulong LogicalSize { get; private set; }

    private ushort OtherEncoding { get; set; }

    public override int Size => Type == ExtentDataType.Inline ? InlineData.Length + 0x15 : 0x35;

    public override int ReadFrom(ReadOnlySpan<byte> buffer)
    {
        Generation = EndianUtilities.ToUInt64LittleEndian(buffer);
        DecodedSize = EndianUtilities.ToUInt64LittleEndian(buffer[0x8..]);
        Compression = (ExtentDataCompression)buffer[0x10];
        Encryption = buffer[0x11] != 0;
        OtherEncoding = EndianUtilities.ToUInt16LittleEndian(buffer[0x12..]);
        Type = (ExtentDataType)buffer[0x14];

        if (Type == ExtentDataType.Inline)
        {
            InlineData = EndianUtilities.ToByteArray(buffer[0x15..]);
        }
        else
        {
            ExtentAddress = EndianUtilities.ToUInt64LittleEndian(buffer[0x15..]);
            ExtentSize = EndianUtilities.ToUInt64LittleEndian(buffer[0x1d..]);
            ExtentOffset = EndianUtilities.ToUInt64LittleEndian(buffer[0x25..]);
            LogicalSize = EndianUtilities.ToUInt64LittleEndian(buffer[0x2d..]);
        }

        return Size;
    }

    public Stream GetStream(Context context)
    {
        var allocation = GetExtent(context);
        if (Type == ExtentDataType.PreAlloc || (Type == ExtentDataType.Regular && ExtentAddress == 0))
        {
            return new ZeroStream((long)LogicalSize);
        }

        Stream stream = Type == ExtentDataType.Inline
            ? new MemoryStream(InlineData, writable: false)
            : new SubStream(context.RawStream, Ownership.None, allocation.Start, allocation.Length);
        // ram_bytes can overestimate the decoded size after splitting. Only
        // decode through the end of the requested slice.
        var decodedLength = Type == ExtentDataType.Inline ? (long)DecodedSize : (long)(ExtentOffset + LogicalSize);
        var sliced = Type == ExtentDataType.Regular && (ExtentOffset != 0 || LogicalSize != DecodedSize);
        switch (Compression)
        {
            case ExtentDataCompression.None:
                break;

            case ExtentDataCompression.Zlib:
                {
                    if (sliced)
                    {
                        // A forward-only decoder cannot rewind after a seek. Buffer one
                        // decoded extent, bounded by BTRFS_MAX_UNCOMPRESSED (128 KiB).
                        using var input = stream;
#if NET6_0_OR_GREATER
                        using var decoder = new ZLibStream(input, CompressionMode.Decompress);
#else
                        using var decoder = new ZlibStream(new PaddedInput(input), CompressionMode.Decompress, leaveOpen: false);
#endif
                        var decoded = decoder.ReadExactly((int)decodedLength);
                        return new MemoryStream(decoded, (int)ExtentOffset, (int)LogicalSize, writable: false);
                    }

                    var zlib = new ZlibStream(stream, CompressionMode.Decompress, leaveOpen: false);
                    var sparse = SparseStream.FromStream(zlib, Ownership.Dispose);
                    var length = new LengthWrappingStream(sparse, decodedLength, Ownership.Dispose);
                    stream = new PositionWrappingStream(length, currentPosition: 0, Ownership.Dispose);
                    break;
                }

            case ExtentDataCompression.Lzo:
                {
                    Span<byte> buffer = stackalloc byte[sizeof(uint)];
                    stream.ReadExactly(buffer);
                    var totalLength = EndianUtilities.ToUInt32LittleEndian(buffer);
                    if (totalLength < sizeof(uint) || totalLength > stream.Length)
                    {
                        throw new IOException("Invalid Btrfs LZO extent length");
                    }

                    long processed = sizeof(uint);
                    var parts = new List<SparseStream>();
                    var remaining = (long)Math.Min(DecodedSize, 128UL * Sizes.OneKiB);
                    while (processed < totalLength)
                    {
                        stream.Position = processed;
                        stream.ReadExactly(buffer);
                        var partLength = EndianUtilities.ToUInt32LittleEndian(buffer);
                        processed += sizeof(uint);
                        if (partLength == 0 || partLength > totalLength - processed || remaining <= 0)
                        {
                            throw new IOException("Invalid Btrfs LZO segment");
                        }

                        var part = new SubStream(stream, Ownership.Dispose, processed, partLength);
                        var uncompressed = new SeekableLzoStream(part, CompressionMode.Decompress, leaveOpen: false);
                        uncompressed.SetLength(Math.Min(Sizes.OneKiB * 4, remaining));
                        remaining -= uncompressed.Length;
                        parts.Add(SparseStream.FromStream(uncompressed, Ownership.Dispose));
                        processed += partLength;
                    }

                    stream = new ConcatStream(Ownership.Dispose, parts);
                    break;
                }

#if NET462_OR_GREATER || NETSTANDARD || NETCOREAPP
            case ExtentDataCompression.Zstd:
                {
                    using var decoder = new DecompressionStream(stream, leaveOpen: false);
                    stream = new MemoryStream(decoder.ReadExactly(checked((int)decodedLength)), writable: false);
                    break;
                }
#endif

            default:
                throw new IOException($"Unsupported extent compression ({Compression})");
        }

        return Type == ExtentDataType.Regular && Compression != ExtentDataCompression.None
            ? new SubStream(stream, Ownership.Dispose, (long)ExtentOffset, (long)LogicalSize)
            : stream;
    }

#if !NET6_0_OR_GREATER
    // Sector padding means the final four allocation bytes are not the zlib footer.
    // Use the shared decoder's sequential input mode for these allocations.
    private sealed class PaddedInput(Stream input) : SubStream(input, 0, input.Length)
    {
        public override bool CanSeek => false;
    }
#endif

    public StreamExtent GetExtent(Context context)
    {
        if (OtherEncoding != 0)
        {
            throw new IOException("Unsupported Btrfs extent encoding");
        }

        if (Encryption)
        {
            throw new IOException("Extent encryption is not supported");
        }

        switch (Type)
        {
            case ExtentDataType.Inline:
                if (DecodedSize > 128 * Sizes.OneKiB)
                {
                    throw new IOException("Invalid Btrfs inline size");
                }

                if (PhysicalPostiiton > 0)
                {
                    return new((long)PhysicalPostiiton + 0x15, InlineData.Length);
                }

                break;

            case ExtentDataType.Regular:
            case ExtentDataType.PreAlloc:
                if (LogicalSize == 0 || LogicalSize > long.MaxValue || Key.Offset > (ulong)long.MaxValue - LogicalSize)
                {
                    throw new IOException("Invalid Btrfs logical file range");
                }

                if (ExtentAddress == 0)
                {
                    if (Type != ExtentDataType.Regular || Compression != ExtentDataCompression.None)
                    {
                        throw new IOException("Invalid Btrfs hole");
                    }

                    return StreamExtent.Empty;
                }

                var compressed = Compression != ExtentDataCompression.None;
                var available = compressed ? Math.Min(DecodedSize, 128UL * Sizes.OneKiB) : ExtentSize;
                if (ExtentSize == 0 || ExtentSize > ulong.MaxValue - ExtentAddress ||
                    ExtentOffset > available || LogicalSize > available - ExtentOffset ||
                    (compressed && (Type == ExtentDataType.PreAlloc || Compression > ExtentDataCompression.Zstd ||
                        ExtentSize > 128 * Sizes.OneKiB)))
                {
                    throw new IOException("Invalid Btrfs file extent");
                }

                var physical = context.MapToPhysical(ExtentAddress, ExtentSize);
                var length = (ulong)context.RawStream.Length;
                if (physical > length || ExtentSize > length - physical)
                {
                    throw new IOException("Btrfs extent exceeds the backing stream");
                }

                // A compressed slice depends on the entire encoded allocation.
                return compressed
                    ? new StreamExtent((long)physical, (long)ExtentSize)
                    : new StreamExtent((long)(physical + ExtentOffset), (long)LogicalSize);

            default:
                throw new IOException("invalid extent type");
        }

        return StreamExtent.Empty;
    }
}
