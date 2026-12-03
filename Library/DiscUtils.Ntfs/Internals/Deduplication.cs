using System;
using System.IO;
using DiscUtils.DeduplicationRole;
using DiscUtils.Streams;

namespace DiscUtils.Ntfs.Internals;

/// <summary>
/// The reparse plugin for files optimized by the Windows Server Data Deduplication role (<c>IO_REPARSE_TAG_DEDUP</c>): the file's unnamed data
/// stream, opened for reading, is read from the volume's chunk store, with the ranges written since the optimization taken from the stub
/// (<see cref="DedupReader"/>). The logical stream is read-only. Named streams and explicit raw access use ordinary NTFS handling.
/// </summary>
internal static class Deduplication
{
    public const uint ReparsePointTagDedup = DedupReader.ReparseTag;

    internal static void RejectModification(File file)
    {
        if (file.Context.Options.ReadDeduplicatedFiles &&
            (file.StandardInformation.FileAttributes & NtfsFileAttributes.ReparsePoint) != 0 &&
            file.GetStream(AttributeType.ReparsePoint, null)?.GetContent<ReparsePointRecord>().Tag == ReparsePointTagDedup)
        {
            throw ReadOnlyError();
        }
    }

    private static NotSupportedException ReadOnlyError() =>
        new("Modifying an optimized file is not supported while transparent deduplication is enabled.");

    public static SparseStream OpenDedupReparsePoint(File file,
                                                     StandardInformation info,
                                                     NtfsAttribute attr,
                                                     FileAccess access,
                                                     NtfsStream ntfsStream,
                                                     ReparsePointRecord reparsePoint)
    {
        if (attr.PrimaryRecord.AttributeType != AttributeType.Data
            || !string.IsNullOrEmpty(attr.PrimaryRecord.Name)
            || !file.Context.Options.ReadDeduplicatedFiles)
        {
            return null;
        }

        if (access != FileAccess.Read)
            throw ReadOnlyError();

        var reader = file.Context.Deduplication ?? throw new ObjectDisposedException(nameof(NtfsFileSystem));
        var stub = attr.Open(FileAccess.Read);
        var content = reader.Open(reparsePoint.Content, stub);
        return content as SparseStream ?? SparseStream.FromStream(content, Ownership.Dispose);
    }
}
