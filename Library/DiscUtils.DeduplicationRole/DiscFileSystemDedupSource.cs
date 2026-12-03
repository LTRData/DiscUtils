using DiscUtils.Internal;

namespace DiscUtils.DeduplicationRole;

/// <summary>The chunk store of a volume read through any <see cref="DiscFileSystem"/> (NTFS, ReFS, ...).</summary>
/// <param name="fileSystem">The file system that holds <c>System Volume Information\Dedup</c>.</param>
public sealed class DiscFileSystemDedupSource(DiscFileSystem fileSystem) : IDedupSource
{
    private readonly DiscFileSystem _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));

    /// <inheritdoc/>
    public IReadOnlyList<string>? ListFiles(string directory)
    {
        if (!_fileSystem.DirectoryExists(directory))
        {
            return null;
        }

        return _fileSystem.GetFiles(directory).Select(Utilities.GetFileFromPath).ToList();
    }

    /// <inheritdoc/>
    public Stream OpenFile(string path)
    {
        if (_fileSystem is IDedupAwareFileSystem { ReadsDeduplicatedFiles: true } &&
            _fileSystem is IWindowsFileSystem windows && windows.GetReparsePoint(path) is { } point &&
            unchecked((uint)point.Tag) == DedupReader.ReparseTag)
            throw new DedupFormatException($"Data Deduplication container '{path}' is itself marked as optimized.");

        return _fileSystem.OpenFile(path, FileMode.Open, FileAccess.Read);
    }
}
