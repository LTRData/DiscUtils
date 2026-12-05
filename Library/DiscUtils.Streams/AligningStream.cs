//
// Copyright (c) 2008-2012, Kenneth Bell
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
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace DiscUtils.Streams;

/// <summary>
/// Aligns I/O to a given block size.
/// </summary>
/// <remarks>Uses the read-modify-write pattern to align I/O.</remarks>
public sealed class AligningStream : WrappingMappedStream<SparseStream>
{
    private readonly byte[] _alignmentBuffer;
    private readonly int _blockSize;
    private readonly bool _allowUnalignedReadContinuation;
    private long _position;

    /// <summary>Aligns backing reads and writes to whole blocks.</summary>
    /// <param name="toWrap">The seekable backing stream.</param>
    /// <param name="ownership">Whether disposing this wrapper disposes the backing stream.</param>
    /// <param name="blockSize">The positive size of a backing block in bytes.</param>
    /// <remarks>A short backing read may return partial progress. If accessing or preserving the requested
    /// bytes would require a read within a block, the operation throws <see cref="IOException"/>.</remarks>
    public AligningStream(SparseStream toWrap, Ownership ownership, int blockSize)
        : this(toWrap, ownership, blockSize, false)
    {
    }

    /// <summary>Wraps a stream with the specified block size and short-read capability.</summary>
    /// <param name="toWrap">The seekable backing stream.</param>
    /// <param name="ownership">Whether disposing this wrapper disposes the backing stream.</param>
    /// <param name="blockSize">The positive size of a backing block in bytes.</param>
    /// <param name="allowUnalignedReadContinuation">Use <see langword="true"/> for a byte-addressable
    /// stream that can resume short reads at any byte and accept a partial final write. Use
    /// <see langword="false"/> for a device requiring block-aligned requests.</param>
    public AligningStream(SparseStream toWrap, Ownership ownership, int blockSize, bool allowUnalignedReadContinuation)
        : base(toWrap, ownership, extents: null)
    {
        if (blockSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(blockSize));
        }

        _blockSize = blockSize;
        _allowUnalignedReadContinuation = allowUnalignedReadContinuation;
        _alignmentBuffer = StreamUtilities.GetUninitializedArray<byte>(blockSize);
    }

    /// <inheritdoc/>
    public override long Position
    {
        get => _position;
        set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count)
    {
        StreamUtilities.AssertBufferParameters(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    private int ReadWindow(int count, out int skip, out int wanted)
    {
        skip = (int)(_position % _blockSize);
        wanted = (int)Math.Min(count, Math.Max(0, Length - _position));
        long size = MathUtilities.RoundUp((long)skip + wanted, _blockSize);
        if (size > int.MaxValue)
        {
            throw new IOException("Oversized read, after alignment");
        }

        return (int)size;
    }

    // The first request covers an aligned window. Only a byte-addressable source can continue
    // inside a block. Strict sources can still deliver a useful short result to a normal read.
    private async ValueTask<int> ReadWindowAsync(long start, Memory<byte> window, int required, int skip,
                                                  bool asyncIo, CancellationToken token)
    {
        var done = 0;
        while (done < required)
        {
            token.ThrowIfCancellationRequested();
            WrappedStream.Position = start + done;
            var rest = window[done..];
            var n = asyncIo
                ? await WrappedStream.ReadAsync(rest, token).ConfigureAwait(false)
                : WrappedStream.Read(rest.Span);
            done += n;
            if (done >= required)
            {
                break;
            }
            if (n == 0 || (!_allowUnalignedReadContinuation && done % _blockSize != 0))
            {
                if (done > skip)
                {
                    break;
                }
                throw new IOException("Backing stream could not supply the required bytes of an aligned block");
            }
        }
        return done;
    }

    /// <inheritdoc/>
    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty || _position >= Length)
        {
            return 0;
        }
        if (_position % _blockSize == 0 && buffer.Length % _blockSize == 0)
        {
            WrappedStream.Position = _position;
            var count = WrappedStream.Read(buffer);
            _position += count;
            return count;
        }

        var size = ReadWindow(buffer.Length, out var skip, out var wanted);
        var scratch = size == _blockSize ? _alignmentBuffer : ArrayPool<byte>.Shared.Rent(size);
        try
        {
            var n = ReadWindowAsync(_position - skip, scratch.AsMemory(0, size), skip + wanted, skip,
                                    false, default).GetAwaiter().GetResult();
            var count = Math.Min(wanted, n - skip);
            scratch.AsSpan(skip, count).CopyTo(buffer);
            _position += count;
            return count;
        }
        finally
        {
            if (scratch != _alignmentBuffer)
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }
    }

    /// <inheritdoc/>
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        StreamUtilities.AssertBufferParameters(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    /// <inheritdoc/>
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        StreamUtilities.AssertBufferParameters(buffer, offset, count);
        return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    /// <inheritdoc/>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty || _position >= Length)
        {
            return 0;
        }
        if (_position % _blockSize == 0 && buffer.Length % _blockSize == 0)
        {
            WrappedStream.Position = _position;
            var count = await WrappedStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            _position += count;
            return count;
        }

        var size = ReadWindow(buffer.Length, out var skip, out var wanted);
        var scratch = size == _blockSize ? _alignmentBuffer : ArrayPool<byte>.Shared.Rent(size);
        try
        {
            var n = await ReadWindowAsync(_position - skip, scratch.AsMemory(0, size), skip + wanted, skip,
                                          true, cancellationToken).ConfigureAwait(false);
            var count = Math.Min(wanted, n - skip);
            scratch.AsMemory(skip, count).CopyTo(buffer);
            _position += count;
            return count;
        }
        finally
        {
            if (scratch != _alignmentBuffer)
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }
    }

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin)
    {
        var effectiveOffset = offset;
        if (origin == SeekOrigin.Current)
        {
            effectiveOffset += _position;
        }
        else if (origin == SeekOrigin.End)
        {
            effectiveOffset += Length;
        }

        if (effectiveOffset < 0)
        {
            throw new IOException("Attempt to move before beginning of stream");
        }

        _position = effectiveOffset;
        return _position;
    }

    // Pre-read both partial boundary blocks before submitting any part of a write. The
    // aligned middle can go directly to the device (including sparse Clear operations).
    private readonly struct WriteLayout(long position, int count, int block, long length)
    {
        public readonly int Skip = (int)(position % block);
        public readonly int First = position % block == 0 ? 0 : Math.Min(count, block - (int)(position % block));
        public readonly int Last = (position % block) + count <= block && position % block != 0
            ? 0 : (int)(checked(position + count) % block);
        public readonly long Length = length;
    }

    private async ValueTask<int> PrepareEdgeAsync(byte[] scratch, long start, int skip, int count,
                                                   long length, bool asyncIo, CancellationToken token)
    {
        var existing = (int)Math.Min(_blockSize, Math.Max(0, length - start));
        var end = skip + count;
        var size = Math.Max(existing, end);
        if (!_allowUnalignedReadContinuation && size != _blockSize)
        {
            throw new IOException("The final write cannot satisfy the backing block alignment");
        }

        var required = existing > end ? existing : Math.Min(skip, existing);
        if (required != 0)
        {
            await ReadWindowAsync(start, scratch.AsMemory(0, _blockSize), required, required, asyncIo, token).ConfigureAwait(false);
        }
        if (existing < skip)
        {
            Array.Clear(scratch, existing, skip - existing);
        }
        return size;
    }

    /// <inheritdoc/>
    public override void Clear(int count)
    {
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }
        WriteCore(default, count, clear: true);
    }

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count)
    {
        StreamUtilities.AssertBufferParameters(buffer, offset, count);
        Write(buffer.AsSpan(offset, count));
    }

    /// <inheritdoc/>
    public override void Write(ReadOnlySpan<byte> buffer) => WriteCore(buffer, buffer.Length, clear: false);

    private void WriteCore(ReadOnlySpan<byte> buffer, int count, bool clear)
    {
        if (count == 0)
        {
            return;
        }
        var layout = new WriteLayout(_position, count, _blockSize, Length);
        var end = checked(_position + count);
        var middle = count - layout.First - layout.Last;
        var tail = layout.First != 0 && layout.Last != 0 ? ArrayPool<byte>.Shared.Rent(_blockSize) : _alignmentBuffer;
        try
        {
            var firstSize = layout.First == 0 ? 0 : PrepareEdgeAsync(_alignmentBuffer, _position - layout.Skip,
                layout.Skip, layout.First, layout.Length, false, default).GetAwaiter().GetResult();
            var lastSize = layout.Last == 0 ? 0 : PrepareEdgeAsync(tail, end - layout.Last,
                0, layout.Last, layout.Length, false, default).GetAwaiter().GetResult();

            if (layout.First != 0)
            {
                var target = _alignmentBuffer.AsSpan(layout.Skip, layout.First);
                if (clear)
                {
                    target.Clear();
                }
                else
                {
                    buffer[..layout.First].CopyTo(target);
                }
                WrappedStream.Position = _position - layout.Skip;
                WrappedStream.Write(_alignmentBuffer, 0, firstSize);
                _position += layout.First;
            }
            if (middle != 0)
            {
                WrappedStream.Position = _position;
                if (clear)
                {
                    WrappedStream.Clear(middle);
                }
                else
                {
                    WrappedStream.Write(buffer.Slice(layout.First, middle));
                }
                _position += middle;
            }
            if (layout.Last != 0)
            {
                var target = tail.AsSpan(0, layout.Last);
                if (clear)
                {
                    target.Clear();
                }
                else
                {
                    buffer[(count - layout.Last)..].CopyTo(target);
                }
                WrappedStream.Position = _position;
                WrappedStream.Write(tail, 0, lastSize);
                _position += layout.Last;
            }
        }
        finally
        {
            if (tail != _alignmentBuffer)
            {
                ArrayPool<byte>.Shared.Return(tail);
            }
        }
    }

    /// <inheritdoc/>
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty)
        {
            return;
        }
        var layout = new WriteLayout(_position, buffer.Length, _blockSize, Length);
        var end = checked(_position + buffer.Length);
        var middle = buffer.Length - layout.First - layout.Last;
        var tail = layout.First != 0 && layout.Last != 0 ? ArrayPool<byte>.Shared.Rent(_blockSize) : _alignmentBuffer;
        try
        {
            var firstSize = layout.First == 0 ? 0 : await PrepareEdgeAsync(_alignmentBuffer, _position - layout.Skip,
                layout.Skip, layout.First, layout.Length, true, cancellationToken).ConfigureAwait(false);
            var lastSize = layout.Last == 0 ? 0 : await PrepareEdgeAsync(tail, end - layout.Last,
                0, layout.Last, layout.Length, true, cancellationToken).ConfigureAwait(false);

            if (layout.First != 0)
            {
                buffer[..layout.First].CopyTo(_alignmentBuffer.AsMemory(layout.Skip));
                WrappedStream.Position = _position - layout.Skip;
                await WrappedStream.WriteAsync(_alignmentBuffer.AsMemory(0, firstSize), cancellationToken).ConfigureAwait(false);
                _position += layout.First;
            }
            if (middle != 0)
            {
                WrappedStream.Position = _position;
                await WrappedStream.WriteAsync(buffer.Slice(layout.First, middle), cancellationToken).ConfigureAwait(false);
                _position += middle;
            }
            if (layout.Last != 0)
            {
                buffer[(buffer.Length - layout.Last)..].CopyTo(tail);
                WrappedStream.Position = _position;
                await WrappedStream.WriteAsync(tail.AsMemory(0, lastSize), cancellationToken).ConfigureAwait(false);
                _position += layout.Last;
            }
        }
        finally
        {
            if (tail != _alignmentBuffer)
            {
                ArrayPool<byte>.Shared.Return(tail);
            }
        }
    }
}
