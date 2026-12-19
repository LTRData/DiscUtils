using DiscUtils.Streams;
using LTRData.Cabinet;
using LTRData.Extensions.Buffers;
using System;
using System.IO;

namespace DiscUtils.VirtualFileSystem;

/// <summary>
/// Read-only file system view of a Microsoft Cabinet (CAB) archive.
/// </summary>
/// <remarks>
/// <para>
/// Single cabinets with uncompressed, MSZIP or LZX data are supported. Quantum compression, cabinets that span several
/// files and InstallShield cabinets are not.
/// </para>
/// <para>
/// The contents of a file are decompressed into memory when the file is opened. Cabinets store file times without a time
/// zone; they are treated as local time. File attributes stored in the cabinet are not exposed.
/// </para>
/// </remarks>
public class CabFileSystem : VirtualFileSystem
{
    private readonly WeakReference<CabinetArchive>? _cab;

    /// <summary>
    /// Gets or sets the size, in bytes, of the memory buffers that hold the contents of large files. The default is 32 MiB.
    /// </summary>
    /// <remarks>
    /// A file of at least this size is decompressed into several buffers of this size, and a smaller file into a single buffer
    /// of its own size. A new value applies to files opened after it is set.
    /// </remarks>
    public int FileDatabufferChunkSize { get; set; } = 32 * 1024 * 1024;

    /// <summary>
    /// Detects if a stream contains a Microsoft Cabinet archive.
    /// </summary>
    /// <param name="archive">The stream to inspect. It must be readable and seekable. It is inspected from its beginning,
    /// regardless of its current position.</param>
    /// <returns><c>true</c> if the stream starts with the Microsoft Cabinet signature, otherwise <c>false</c>.</returns>
    /// <remarks>
    /// Only the signature is examined. A detected archive can still be damaged or use features that are not supported.
    /// </remarks>
    public static bool Detect(Stream archive)
    {
        archive.Position = 0;

        return CabinetFormatDetector.Detect(archive) == CabinetFormat.Microsoft;
    }

    /// <summary>
    /// Initializes a new instance of the CabFileSystem class with the name of the archive file as volume label.
    /// </summary>
    /// <param name="cab_stream">The archive file. It must remain open while the file system is in use.</param>
    /// <param name="ownsStream"><c>true</c> to close <paramref name="cab_stream"/> when the file system is disposed,
    /// <c>false</c> to leave it open.</param>
    /// <exception cref="CabinetFormatException">The data is malformed or is not a supported Microsoft Cabinet archive.</exception>
    public CabFileSystem(FileStream cab_stream, bool ownsStream)
        : this(cab_stream, Path.GetFileName(cab_stream.Name), ownsStream) { }

    /// <summary>
    /// Initializes a new instance of the CabFileSystem class.
    /// </summary>
    /// <param name="cab_stream">The archive data. A seekable stream is read from its beginning, regardless of its current
    /// position. The stream must remain open while the file system is in use.</param>
    /// <param name="label">The volume label of the file system.</param>
    /// <param name="ownsStream"><c>true</c> to close <paramref name="cab_stream"/> when the file system is disposed,
    /// <c>false</c> to leave it open.</param>
    /// <exception cref="CabinetFormatException">The data is malformed or is not a supported Microsoft Cabinet archive.</exception>
    public CabFileSystem(Stream cab_stream, string label, bool ownsStream)
        : base(new VirtualFileSystemOptions
        {
            VolumeLabel = label
        })
    {
        if (cab_stream.CanSeek)
        {
            cab_stream.Position = 0;
        }

        var cab = CabinetArchive.Open(cab_stream);

        if (ownsStream)
        {
            _cab = new(cab);
        }

        foreach (var file in cab.Files)
        {
            var path = file.Name;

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
                    file.LastWriteTime.GetValueOrDefault(), file.LastWriteTime.GetValueOrDefault(), file.LastWriteTime.GetValueOrDefault(), FileAttributes.Directory);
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
                            throw new EndOfStreamException("Unexpected end of cab stream");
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
                    file.LastWriteTime.GetValueOrDefault().ToUniversalTime();
            }
        }

        Freeze();
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing && _cab is not null && _cab.TryGetTarget(out var archive))
        {
            archive.Dispose();
        }

        base.Dispose(disposing);
    }
}
