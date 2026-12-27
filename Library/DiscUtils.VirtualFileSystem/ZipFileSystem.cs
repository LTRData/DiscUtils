using DiscUtils.Streams;
using LTRData.Extensions.Buffers;
using System;
using System.IO;
using System.IO.Compression;

namespace DiscUtils.VirtualFileSystem;

/// <summary>
/// Read-only file system view of a ZIP archive.
/// </summary>
/// <remarks>
/// <para>
/// The archive is read through <see cref="ZipArchive"/>, which determines the supported ZIP features.
/// </para>
/// <para>
/// The contents of a file are decompressed into memory when the file is opened. File attributes stored in the archive are
/// not exposed.
/// </para>
/// </remarks>
public class ZipFileSystem : VirtualFileSystem
{
    private readonly WeakReference<ZipArchive>? _zip;

    /// <summary>
    /// Gets or sets the size, in bytes, of the memory buffers that hold the contents of large files. The default is 32 MiB.
    /// </summary>
    /// <remarks>
    /// A file of at least this size is decompressed into several buffers of this size, and a smaller file into a single buffer
    /// of its own size. A new value applies to files opened after it is set.
    /// </remarks>
    public int FileDatabufferChunkSize { get; set; } = 32 * 1024 * 1024;

    /// <summary>
    /// Detects if a stream contains a ZIP archive.
    /// </summary>
    /// <param name="archive">The stream to inspect. It must be seekable. It is inspected from its beginning, regardless of its
    /// current position, and its position is changed.</param>
    /// <returns><c>true</c> if the stream is at least 512 bytes long and starts with the signature of a ZIP local file header,
    /// otherwise <c>false</c>. Failures to read the stream also give <c>false</c>.</returns>
    /// <remarks>
    /// Only the signature is examined, so a detected archive can still be damaged or use features that are not supported. ZIP
    /// archives that are shorter, empty or preceded by other data, such as self-extracting archives, are not detected. Short
    /// and empty archives can still be opened with a constructor.
    /// </remarks>
    public static bool Detect(Stream archive)
    {
        archive.Position = 0;

        try
        {
            Span<byte> buffer = stackalloc byte[512];

            if (archive.ReadMaximum(buffer) < 512)
            {
                return false;
            }

            return EndianUtilities.ToUInt32LittleEndian(buffer) == 0x04034B50U;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Initializes a new instance of the ZipFileSystem class with the name of the archive file as volume label.
    /// </summary>
    /// <param name="zip_stream">The archive file. It must remain open while the file system is in use.</param>
    /// <param name="ownsStream"><c>true</c> to close <paramref name="zip_stream"/> when the file system is disposed,
    /// <c>false</c> to leave it open.</param>
    /// <exception cref="InvalidDataException">The data could not be interpreted as a ZIP archive.</exception>
    public ZipFileSystem(FileStream zip_stream, bool ownsStream)
        : this(zip_stream, Path.GetFileName(zip_stream.Name), ownsStream) { }

    /// <summary>
    /// Initializes a new instance of the ZipFileSystem class.
    /// </summary>
    /// <param name="zip_stream">The archive data. The current position of a seekable stream is ignored. The stream must remain
    /// open while the file system is in use.</param>
    /// <param name="label">The volume label of the file system.</param>
    /// <param name="ownsStream"><c>true</c> to close <paramref name="zip_stream"/> when the file system is disposed,
    /// <c>false</c> to leave it open.</param>
    /// <exception cref="InvalidDataException">The data could not be interpreted as a ZIP archive.</exception>
    public ZipFileSystem(Stream zip_stream, string label, bool ownsStream)
        : base(new VirtualFileSystemOptions
        {
            VolumeLabel = label
        })
    {
        if (zip_stream.CanSeek)
        {
            zip_stream.Position = 0;
        }

        var zip = new ZipArchive(zip_stream, ZipArchiveMode.Read, leaveOpen: false);

        if (ownsStream)
        {
            _zip = new(zip);
        }

        foreach (var file in zip.Entries)
        {
            var path = file.FullName;

            if (path.StartsWith(@"./", StringComparison.Ordinal) ||
                path.StartsWith(@".\", StringComparison.Ordinal))
            {
                path = path[2..];
            }

            path = path.Replace('/', '\\');

            if (path.EndsWith('\\'))
            {
                path = path.TrimEnd('\\');

                AddDirectory(path,
                    file.LastWriteTime.DateTime, file.LastWriteTime.DateTime, file.LastWriteTime.DateTime, FileAttributes.Directory);
            }
            else
            {
                var entry = AddFile(path, (mode, access) =>
                {
                    if (file.Length >= FileDatabufferChunkSize)
                    {
                        var data = new SparseMemoryBuffer(FileDatabufferChunkSize);

                        if (data.WriteFromStream(0, file.Open(), file.Length) < file.Length)
                        {
                            throw new EndOfStreamException("Unexpected end of zip stream");
                        }

                        return new SparseMemoryStream(data, FileAccess.Read);
                    }
                    else
                    {
                        var data = StreamUtilities.GetUninitializedArray<byte>(checked((int)file.Length));

                        file.Open().ReadExactly(data, 0, data.Length);

                        return new MemoryStream(data, writable: false);
                    }
                });

                entry.Length = file.Length;

                entry.LastAccessTimeUtc =
                    entry.CreationTimeUtc =
                    entry.LastWriteTimeUtc =
                    file.LastWriteTime.UtcDateTime;
            }
        }

        Freeze();
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing && _zip is not null && _zip.TryGetTarget(out var archive))
        {
            archive.Dispose();
        }

        base.Dispose(disposing);
    }
}
