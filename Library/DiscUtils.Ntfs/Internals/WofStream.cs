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

using DiscUtils.Streams.Compatibility;
using DiscUtils.Compression;
using DiscUtils.Streams;
using LTRData.Extensions.Buffers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Buffers;

namespace DiscUtils.Ntfs.Internals;

internal sealed class WofStream : SparseStream
{
    private readonly SparseStream _compressedData;
    private readonly IBlockDecompressor _decompressor;
    private readonly long[] _offsets;
    private readonly long _tableSize;
    private readonly int _chunkOrder;
    internal int ChunkSize => 1 << _chunkOrder;

    private WofStream(SparseStream compressed, long length, int order, long tableSize, long[] offsets)
    {
        _compressedData = compressed;
        Length = length;
        _chunkOrder = order;
        _tableSize = tableSize;
        _offsets = offsets;
        _decompressor = order == 15 ? new Lzx(windowBits: 15) : XpressHuffman.WindowsCompatible;
    }

    // Takes ownership of the named stream, including when its table cannot be read.
    internal static WofStream Open(SparseStream compressed, long length, Wof.CompressionFormat format)
    {
        try
        {
            int order = format switch
            {
                Wof.CompressionFormat.XPress4K => 12,
                Wof.CompressionFormat.XPress8K => 13,
                Wof.CompressionFormat.XPress16K => 14,
                Wof.CompressionFormat.LZX => 15,
                _ => throw new NotSupportedException($"Unsupported WOF compression format {format}")
            };
            if (length < 0) throw new InvalidDataException("Negative WOF logical length");
            long entries = length == 0 ? 0 : (length - 1) >> order;
            int width = length > uint.MaxValue ? sizeof(long) : sizeof(uint);
            long tableSize = entries * width;
            if (tableSize > compressed.Length) throw new InvalidDataException("Incomplete WOF chunk table");
            if (entries > int.MaxValue) throw new NotSupportedException("WOF chunk table exceeds the supported array size");

            var offsets = new long[(int)entries];
            if (entries != 0)
            {
                long payloadLength = compressed.Length - tableSize;
                long previous = 0;
                var page = ArrayPool<byte>.Shared.Rent((int)Math.Min(tableSize, 8192));
                try
                {
                    for (int i = 0; i < offsets.Length;)
                    {
                        int count = Math.Min(offsets.Length - i, page.Length / width);
                        compressed.ReadExactly(page, 0, count * width);
                        for (int j = 0; j < count; ++j)
                        {
                            var field = page.AsSpan(j * width, width);
                            long offset = width == sizeof(uint) ? EndianUtilities.ToUInt32LittleEndian(field)
                                : EndianUtilities.ToInt64LittleEndian(field);
                            if (offset < previous || offset > payloadLength)
                                throw new InvalidDataException("WOF chunk offset outside the payload or out of order");
                            offsets[i++] = previous = offset;
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(page);
                }
            }

            return new WofStream(compressed, length, order, tableSize, offsets);
        }
        catch
        {
            compressed.Dispose();
            throw;
        }
    }

    public bool IsDisposed { get; private set; }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            IsDisposed = true;
            if (_decompressor is IDisposable disposable) disposable.Dispose();
            _compressedData.Dispose();
        }
        base.Dispose(disposing);
    }

    private (int stored, int logical) PositionChunk(int available)
    {
        if (Position < 0 || (Position & (ChunkSize - 1)) != 0)
            throw new InvalidOperationException("Read not aligned to compression chunks");

        int logical = (int)Math.Min(Length - Position, ChunkSize);
        if (available < logical) throw new InvalidOperationException("Read buffer must hold the logical chunk");
        int index = (int)(Position >> _chunkOrder);
        long start = index == 0 ? 0 : _offsets[index - 1];
        long end = index == _offsets.Length ? _compressedData.Length - _tableSize : _offsets[index];
        long stored = end - start;
        if (stored < 0 || stored > ChunkSize) throw new InvalidDataException("Invalid WOF stored chunk size");
        if (stored == 0) throw new NotSupportedException("WOF chunks with no stored bytes are unsupported");
        _compressedData.Position = _tableSize + start;
        return ((int)stored, logical);
    }

    private void Decode(ReadOnlySpan<byte> encoded, Span<byte> logical)
    {
        if (!_decompressor.TryDecompress(encoded, logical, out int written) || written != logical.Length)
            throw new InvalidDataException($"WOF chunk at logical offset {Position} did not decode to {logical.Length} bytes");
    }

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length { get; }

    public override long Position { get; set; }

    public override IEnumerable<StreamExtent> Extents
        => SingleValueEnumerable.Get(new StreamExtent(0, Length));

    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length && Position < Length)
        {
            var (stored, logical) = PositionChunk(buffer.Length - total);
            var destination = buffer.Slice(total, logical);
            if (stored == logical)
            {
                _compressedData.ReadExactly(destination);
            }
            else
            {
                var encoded = ArrayPool<byte>.Shared.Rent(stored);
                try
                {
                    _compressedData.ReadExactly(encoded, 0, stored);
                    Decode(encoded.AsSpan(0, stored), destination);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(encoded);
                }
            }

            total += logical;
            Position += logical;
        }
        return total;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int total = 0;
        while (total < buffer.Length && Position < Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (stored, logical) = PositionChunk(buffer.Length - total);
            var destination = buffer.Slice(total, logical);
            if (stored == logical)
            {
                await _compressedData.ReadExactlyAsync(destination, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var encoded = ArrayPool<byte>.Shared.Rent(stored);
                try
                {
                    await _compressedData.ReadExactlyAsync(encoded.AsMemory(0, stored), cancellationToken).ConfigureAwait(false);
                    Decode(encoded.AsSpan(0, stored), destination.Span);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(encoded);
                }
            }

            total += logical;
            Position += logical;
        }
        return total;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        switch (origin)
        {
            case SeekOrigin.Begin:
                Position = offset;
                break;

            case SeekOrigin.Current:
                Position += offset;
                break;

            case SeekOrigin.End:
                Position = Length + offset;
                break;

            default:
                throw new ArgumentException($"Invalid origin {origin}", nameof(origin));
        }

        return Position;
    }

    public override void SetLength(long value) => throw new NotImplementedException();
    public override void Write(ReadOnlySpan<byte> buffer) => throw new NotImplementedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotImplementedException();
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => throw new NotImplementedException();
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public override void WriteByte(byte value) => throw new NotImplementedException();
    public override IAsyncResult BeginWrite(byte[] buffer, int offset, int count, AsyncCallback callback, object state) => throw new NotImplementedException();
    public override void EndWrite(IAsyncResult asyncResult) => throw new NotImplementedException();
}
