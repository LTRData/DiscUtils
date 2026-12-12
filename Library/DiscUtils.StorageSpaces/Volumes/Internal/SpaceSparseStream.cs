using DiscUtils.Streams;
#if !NET8_0_OR_GREATER
using DiscUtils.StorageSpaces.Compat;
#endif

namespace DiscUtils.StorageSpaces.Volumes.Internal;

/// <summary>
///     A read-only view of a space with its own position. Reads go through the space's shared reader under the lock of the opened pool, so
///     views opened from one opened pool may be used from several threads; one view is not thread-safe. Two openings of a pool (a rescan, or
///     the facade and a volume manager over the same disks) have separate locks and are not serialised against each other, nor against
///     other users of the member disks' content streams. Disposing a view leaves the pool and other views
///     usable. Asynchronous reads complete synchronously (the <see cref="SparseStream" /> default, as other read-only DiscUtils streams over a
///     synchronous reader do); writes throw.
/// </summary>
internal sealed class SpaceSparseStream(OpenedSpace space) : SparseStream.ReadOnlySparseStream
{
    private bool _disposed;
    private long _position;

    public override bool CanRead => !_disposed;

    public override bool CanSeek => !_disposed;

    /// <summary>The allocated slabs of the space (thin holes read as zeros), or the whole space when an overlay may add data.</summary>
    public override IEnumerable<StreamExtent> Extents
    {
        get
        {
            ThrowIfDisposed();
            return space.Extents;
        }
    }

    public override long Length
    {
        get
        {
            ThrowIfDisposed();
            return space.Length;
        }
    }

    public override long Position
    {
        get
        {
            ThrowIfDisposed();
            return _position;
        }

        set
        {
            ThrowIfDisposed();
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);

        if (offset < 0 || count < 0 || offset > buffer.Length - count)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        ThrowIfDisposed();
        var total = 0;
        var length = space.Length;

        while (!buffer.IsEmpty && _position < length)
        {
            var wanted = (int)Math.Min(buffer.Length, length - _position);
            var read = space.ReadAt(_position, buffer[..wanted]);

            if (read <= 0)
            {
                break;
            }

            total += read;
            _position += read;
            buffer = buffer[read..];
        }

        return total;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ThrowIfDisposed();
        var position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(_position + offset),
            SeekOrigin.End => checked(space.Length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };

        if (position < 0)
        {
            throw new IOException("Attempt to move before the beginning of the stream.");
        }

        _position = position;
        return position;
    }

    protected override void Dispose(bool disposing)
    {
        _disposed = true;
        base.Dispose(disposing);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(SpaceSparseStream));
        }
    }
}