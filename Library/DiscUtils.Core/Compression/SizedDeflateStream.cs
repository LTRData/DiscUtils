//
// Copyright (c) 2014, Quamotion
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
using DiscUtils.Streams.Compatibility;
using System;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;

namespace DiscUtils.Compression;

/// <summary>
/// A DEFLATE stream with a fixed advertised length that tracks the number of bytes it has delivered.
/// </summary>
/// <remarks>
/// <para>The advertised <see cref="Length"/> lets callers concatenate independently compressed members
/// (for example HFS+ compressed resource fork blocks). The final member can produce fewer bytes than
/// its advertised length. <see cref="Position"/> is the number of decompressed bytes delivered so far.</para>
/// <para>This type wraps, rather than derives from, <see cref="DeflateStream"/>. <see cref="DeflateStream"/>
/// routes span, memory and asynchronous reads on derived types through the base <see cref="Stream"/>
/// adapters, which call back into the derived array and Begin/End overloads. Overriding those overloads
/// therefore either re-entered the same operation indefinitely or counted delivered bytes more than once.
/// The wrapped instance is exactly a <see cref="DeflateStream"/>, so its overloads never re-enter this type.</para>
/// </remarks>
internal sealed class SizedDeflateStream : NonSparseStream
{
    private readonly DeflateStream _deflateStream;
    private readonly int _length;
    private long _position;

    /// <summary>
    /// Initializes a new instance of the <see cref="SizedDeflateStream"/> class.
    /// </summary>
    /// <param name="stream">The stream containing the raw DEFLATE data.</param>
    /// <param name="mode">Whether to compress or decompress.</param>
    /// <param name="leaveOpen"><c>true</c> to leave <paramref name="stream"/> open when this instance is disposed.</param>
    /// <param name="length">The advertised length of the decompressed data.</param>
    public SizedDeflateStream(Stream stream, CompressionMode mode, bool leaveOpen, int length)
    {
        _deflateStream = new DeflateStream(stream, mode, leaveOpen);
        _length = length;
    }

    /// <inheritdoc/>
    public override bool CanRead => _deflateStream.CanRead;

    /// <inheritdoc/>
    public override bool CanSeek => false;

    /// <inheritdoc/>
    public override bool CanWrite => _deflateStream.CanWrite;

    /// <summary>
    /// Gets the advertised length, which can exceed the number of bytes the member produces.
    /// </summary>
    public override long Length => _length;

    /// <summary>
    /// Gets the number of decompressed bytes delivered so far.
    /// </summary>
    /// <remarks>Only assignment of the current position is supported.</remarks>
    public override long Position
    {
        get => _position;
        set
        {
            if (value != _position)
            {
                throw new NotImplementedException();
            }
        }
    }

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = _deflateStream.Read(buffer, offset, count);
        _position += read;
        return read;
    }

    /// <inheritdoc/>
    public override int Read(Span<byte> buffer)
    {
        var read = _deflateStream.Read(buffer);
        _position += read;
        return read;
    }

    /// <inheritdoc/>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var read = await _deflateStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        _position += read;
        return read;
    }

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count)
        => _deflateStream.Write(buffer, offset, count);

    /// <inheritdoc/>
    public override void Write(ReadOnlySpan<byte> buffer)
        => _deflateStream.Write(buffer);

    /// <inheritdoc/>
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        => _deflateStream.WriteAsync(buffer, cancellationToken);

    /// <inheritdoc/>
    public override void Flush()
        => _deflateStream.Flush();

    /// <inheritdoc/>
    public override Task FlushAsync(CancellationToken cancellationToken)
        => _deflateStream.FlushAsync(cancellationToken);

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin)
        => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void SetLength(long value)
        => throw new NotSupportedException();

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        try
        {
            if (disposing)
            {
                _deflateStream.Dispose();
            }
        }
        finally
        {
            base.Dispose(disposing);
        }
    }
}
