using DiscUtils.DeduplicationRole.ChunkStore;
using DiscUtils.DeduplicationRole.Reparse;
using DiscUtils.DeduplicationRole.Streams;
using DiscUtils.Streams;

namespace DiscUtils.DeduplicationRole;

/// <summary>
///     Reads files optimized by the Windows Data Deduplication role as Windows reads them through the dedup filter: the content comes from the volume's
///     chunk store, except for the clusters the file has written since its optimization. Independent of the file system: <see cref="IDedupSource" /> gives
///     the chunk store's files. Keeps each chunk store's container files open until disposed. Not thread-safe.
/// </summary>
/// <param name="source">The file system that holds the chunk store.</param>
/// <param name="verify">Whether to check each chunk's SHA-512 and each record's CRC-64.</param>
public sealed class DedupReader(IDedupSource source, bool verify = true) : IDisposable
{
    /// <summary>The reparse tag of a deduplicated file (IO_REPARSE_TAG_DEDUP).</summary>
    public const uint ReparseTag = DedupReparseData.Tag;

    private readonly IDedupSource _source = source ?? throw new ArgumentNullException(nameof(source));
    private readonly Dictionary<Guid, DedupChunkStore> _stores = [];
    private bool _disposed;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            DedupResources.DisposeAll(_stores.Values);
        }
        finally
        {
            _stores.Clear();
        }
    }

    /// <summary>
    ///     Opens the content of a deduplicated file. <paramref name="stored" /> is the file's default stream as stored (its sparse stub). The ranges
    ///     recalled since the optimization are read from the stub: those the reparse data's recall bitmap marks, or, without a bitmap, the stub's
    ///     <see cref="SparseStream.Extents" /> when it is a <see cref="SparseStream" />; the rest of the ranges the reparse data names come from the
    ///     chunk store, and bytes past them from the stub. The returned stream owns <paramref name="stored" /> (also when this throws) and is valid
    ///     until this reader is disposed.
    /// </summary>
    /// <param name="reparseData">The data of the file's reparse point (tag <see cref="ReparseTag" />).</param>
    /// <param name="stored">The file's default stream as stored.</param>
    /// <exception cref="DedupFormatException">The reparse data, its recall bitmap, a stream map or a container is malformed.</exception>
    /// <exception cref="NotSupportedException">The reparse data uses a layout this reader does not handle (an unknown format, a recall bitmap block size out of range).</exception>
    public Stream Open(ReadOnlyMemory<byte> reparseData, Stream stored)
    {
        if (stored is null)
        {
            throw new ArgumentNullException(nameof(stored));
        }

        DedupChunkStore? opening = null;
        try
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(DedupReader));
            }

            var data = new DedupReparseData(reparseData);

            if (!_stores.TryGetValue(data.StoreId, out var store))
            {
                opening = store = new DedupChunkStore(data.StoreId, _source, verify);
            }

            List<DedupChunk> chunks = [.. data.Ranges.SelectMany(store.ReadStreamMap)];
            long length = stored.Length;
            var stream = new DedupFileStream(stored, store, chunks, length, data.RecallBitmap?.Recalled(length));
            if (opening is not null)
                _stores.Add(data.StoreId, opening);
            return stream;
        }
        catch (Exception error)
        {
            DedupResources.DisposeAll([stored, opening], error);
            throw;
        }
    }
}