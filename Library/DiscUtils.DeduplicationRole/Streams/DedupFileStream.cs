using DiscUtils.DeduplicationRole.ChunkStore;
using DiscUtils.Streams;

namespace DiscUtils.DeduplicationRole.Streams;

/// <summary>
///     The content of a file optimized by the Data Deduplication role, as Windows reads it through the dedup filter: the ranges recalled since the
///     optimization come from the file's own data stream; the rest of the ranges the reparse point names come from the chunk store; anything else (past
///     them, e.g. appended after the optimization) is the file's own stream (holes read as zeros). The recalled ranges are the reparse data's recall
///     bitmap when it has one, else the stub's <see cref="SparseStream.Extents" /> (a stub that is not a <see cref="SparseStream" /> holds nothing).
///     Not thread-safe.
/// </summary>
internal sealed class DedupFileStream : SparseStream.ReadOnlySparseStream
{
    private readonly DedupChunk[] _chunks;
    private readonly StreamExtent[] _own;
    private readonly DedupChunkStore _store;
    private readonly Stream _stub;
    private byte[]? _cached;
    private int _cachedIndex = -1;
    private bool _disposed;
    private long _position;
    private readonly long _length;

    /// <summary><paramref name="recalled" />: the recalled ranges from the recall bitmap, or null to take the stub's extents.</summary>
    public DedupFileStream(Stream stub, DedupChunkStore store, IReadOnlyList<DedupChunk> chunks, long length, IEnumerable<StreamExtent>? recalled = null)
    {
        _stub = stub;
        _store = store;
        _chunks = [.. chunks];
        var own = recalled ?? (stub is SparseStream sparse ? sparse.Extents : []);
        _own = [.. own.Where(e => e.Length > 0).OrderBy(e => e.Start)];
        _length = length;
    }

    public override bool CanRead => !_disposed && !_store.IsDisposed && _stub.CanRead;

    public override bool CanSeek => CanRead && _stub.CanSeek;

    public override long Length
    {
        get { CheckOpen(); return _length; }
    }

    public override long Position
    {
        get { CheckOpen(); return _position; }
        set
        {
            CheckOpen();
            _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
        }
    }

    public override IEnumerable<StreamExtent> Extents => Length == 0 ? [] : [new StreamExtent(0, Length)];

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        CheckOpen();
        var total = 0;

        while (total < buffer.Length && _position < _length)
        {
            var read = ReadAt(_position, buffer.Slice(total, (int)Math.Min(buffer.Length - total, _length - _position)));

            total += read;
            _position += read;
        }

        return total;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => Length + offset,
            _ => offset
        };

        return _position;
    }

    private int ReadAt(long position, Span<byte> destination)
    {
        // The stub's own data first: the ranges written since the optimization.
        var (owned, end) = OwnAt(position);
        var wanted = (int)Math.Min(destination.Length, end - position);
        var index = owned ? -1 : FindChunk(position);

        if (index < 0)
        {
            // Written since the optimization, or past the ranges (the ranges start at 0 and are contiguous): the file's own bytes.
            _stub.Position = position;
            _stub.ReadExactly(destination.Slice(0, wanted));

            return wanted;
        }

        var chunk = _chunks[index];

        if (_cachedIndex != index)
        {
            _cached = _store.ReadChunk(chunk);
            _cachedIndex = index;
        }

        var offset = (int)(position - (long)chunk.Start);
        var count = Math.Min(wanted, chunk.Length - offset);
        _cached.AsSpan(offset, count).CopyTo(destination);
        return count;
    }

    /// <summary>Whether <paramref name="position" /> lies in data the stub holds, and the byte where that changes.</summary>
    private (bool Owned, long End) OwnAt(long position)
    {
        int low = 0, high = _own.Length - 1;

        while (low <= high)
        {
            var middle = (low + high) / 2;
            var extent = _own[middle];

            if (extent.Start + extent.Length <= position)
            {
                low = middle + 1;
            }
            else if (extent.Start > position)
            {
                high = middle - 1;
            }
            else
            {
                return (true, extent.Start + extent.Length);
            }
        }

        return (false, low < _own.Length ? _own[low].Start : long.MaxValue);
    }

    private int FindChunk(long position)
    {
        var pos = (ulong)position;
        var low = 0;
        var high = _chunks.Length - 1;

        while (low <= high)
        {
            var middle = low + ((high - low) >> 1);

            if (_chunks[middle].End <= pos)
            {
                low = middle + 1;
            }
            else if (_chunks[middle].Start > pos)
            {
                high = middle - 1;
            }
            else
            {
                return middle;
            }
        }

        return -1;
    }

    private void CheckOpen()
    {
        if (_disposed || _store.IsDisposed)
            throw new ObjectDisposedException(nameof(DedupFileStream));
        if (!_stub.CanRead)
        {
            // Preserve a filesystem-specific fault, even on cached reads.
            _ = _stub.Length;
            throw new IOException("The stored file stream is no longer readable.");
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _cached = null;
            _stub.Dispose();
        }

        base.Dispose(disposing);
    }
}