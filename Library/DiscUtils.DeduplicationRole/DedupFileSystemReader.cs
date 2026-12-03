namespace DiscUtils.DeduplicationRole;

/// <summary>
///     Opens logical file content on a volume with Windows Data Deduplication. Explicit reconstruction needs
///     <see cref="IWindowsFileSystem" /> reparse data, the stored stream and access to the volume's chunk-store files.
///     Without that interface, the reader returns the ordinary filesystem stream. When an <see cref="IDedupAwareFileSystem" /> already reconstructs
///     optimized files, <see cref="OpenRead" /> uses its stream. Use one reader per volume and serialize access.
///     This reader keeps the containers it opens until disposal.
/// </summary>
public sealed class DedupFileSystemReader : IDisposable
{
    private readonly DedupReader _reader;
    private bool _disposed;

    /// <param name="fileSystem">The volume's file system.</param>
    /// <param name="verify">Whether to check each chunk's SHA-512 hash and each record's CRC-64.</param>
    public DedupFileSystemReader(DiscFileSystem fileSystem, bool verify = true)
    {
        FileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _reader = new DedupReader(new DiscFileSystemDedupSource(fileSystem), verify);
    }

    /// <summary>The file system read from.</summary>
    public DiscFileSystem FileSystem { get; }

    public void Dispose()
    {
        _disposed = true;
        _reader.Dispose();
    }

    private void CheckOpen()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(DedupFileSystemReader));
    }

    /// <summary>Whether the file at <paramref name="path" /> is optimized by Data Deduplication.</summary>
    public bool IsDeduplicated(string path)
    {
        CheckOpen();
        return ReparseData(path) is not null;
    }

    /// <summary>
    ///     Opens the content of the file at <paramref name="path" />: a deduplicated file's content assembled from the chunk store and the ranges written
    ///     since its optimization, other streams as stored. The caller owns the returned stream. Keep the file system open throughout use and keep this reader open for streams it reconstructs.
    /// </summary>
    /// <exception cref="DedupFormatException">The reparse data, a stream map, a container or a chunk is damaged.</exception>
    /// <exception cref="NotSupportedException">The file uses a layout this reader does not handle (an unknown format, a recall bitmap block size out of range).</exception>
    /// <exception cref="FileNotFoundException">The file, or a container of the chunk store, does not exist.</exception>
    public Stream OpenRead(string path)
    {
        CheckOpen();
        var data = FileSystem is IDedupAwareFileSystem { ReadsDeduplicatedFiles: true } ? null : ReparseData(path);
        var stored = FileSystem.OpenFile(path, FileMode.Open, FileAccess.Read);
        return data is null ? stored : _reader.Open(data, stored);
    }

    /// <summary>The data of the file's Data Deduplication reparse point (after the 8-byte reparse header), or null when it has none.</summary>
    private byte[]? ReparseData(string path)
    {
        path = path.TrimEnd(Internal.Utilities.PathSeparators);
        var leaf = Internal.Utilities.GetFileName(path.AsSpan());
        int colon = leaf.IndexOf(':');
        if (colon >= 0)
        {
            // Only the unnamed $DATA attribute carries the file's logical deduplicated content.
            var suffix = leaf[colon..];
            if (suffix.Length != 1 && !suffix.Equals("::$DATA".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return null;
            path = path[..(path.Length - suffix.Length)];
        }

        if (FileSystem is IWindowsFileSystem windows && windows.GetReparsePoint(path) is { } reparse && unchecked((uint)reparse.Tag) == DedupReader.ReparseTag)
        {
            return reparse.Content;
        }

        return null;
    }
}