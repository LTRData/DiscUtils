using DiscUtils.Streams;
using LTRData.Cabinet;
using LTRData.Extensions.Buffers;
using System;
using System.IO;

namespace DiscUtils.VirtualFileSystem;

public class CabFileSystem : VirtualFileSystem
{
    private readonly WeakReference<CabinetArchive>? _cab;

    public int FileDatabufferChunkSize { get; set; } = 32 * 1024 * 1024;

    public static bool Detect(Stream archive)
    {
        archive.Position = 0;

        return CabinetFormatDetector.Detect(archive) == CabinetFormat.Microsoft;
    }

    public CabFileSystem(FileStream cab_stream, bool ownsStream)
        : this(cab_stream, Path.GetFileName(cab_stream.Name), ownsStream) { }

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

    protected override void Dispose(bool disposing)
    {
        if (disposing && _cab is not null && _cab.TryGetTarget(out var archive))
        {
            archive.Dispose();
        }

        base.Dispose(disposing);
    }
}
