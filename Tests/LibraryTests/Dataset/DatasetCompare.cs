using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DiscUtils;

namespace LibraryTests.Dataset;

/// <summary>Shared parts of comparing a file system with a Windows manifest (each provider's test compares its own extra fields).</summary>
internal static class DatasetCompare
{
    public const uint DirectoryAttribute = 0x10;
    public const uint NormalAttribute = 0x80;
    public const uint SparseAttribute = 0x200;
    public const uint ReparseAttribute = 0x400;
    public const uint CompressedAttribute = 0x800;
    public const uint EncryptedAttribute = 0x4000;
    public const uint NameSurrogateTag = 0x20000000;
    public const uint DedupTag = 0x80000013;

    private static string ComparisonKey(string path) => path.Replace('/', '\\').TrimStart('\\');

    /// <summary>
    ///     Every name the file system lists (path without a leading '\', is a directory), walked from the root without entering reparse points
    ///     and leaving out the root's System Volume Information (the manifests leave it out). A name listed twice is a failure.
    /// </summary>
    private static Dictionary<string, (string ListedPath, bool IsDirectory)> Walk(DiscFileSystem fs, string image, List<string> failures)
    {
        var found = new Dictionary<string, (string, bool)>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(string.Empty);

        while (pending.Count > 0)
        {
            var directory = pending.Pop();

            foreach (var listedPath in fs.GetFileSystemEntries(directory))
            {
                var path = ComparisonKey(listedPath);
                if (directory.Length == 0 && path == "System Volume Information")
                {
                    continue;
                }

                var attributes = fs.GetAttributes(listedPath);
                var isDirectory = (attributes & FileAttributes.Directory) != 0;

                if (!found.ContainsKey(path))
                {
                    found.Add(path, (listedPath, isDirectory));
                }
                else
                {
                    failures.Add($"{image}: '{path}' listed twice");
                    continue;
                }

                if (isDirectory && (attributes & FileAttributes.ReparsePoint) == 0)
                {
                    pending.Push(listedPath);
                }
            }
        }

        return found;
    }

    /// <summary>
    ///     The baseline comparison any provider can start from: every manifest entry is listed with its kind, nothing else is listed (unless
    ///     <paramref name="ignoreExtra" /> says so), and each file has the manifest's length and, with <paramref name="content" />, its SHA-256.
    ///     Reparse points are left to the provider (Windows lists a link's target, not its own content). NTFS and ReFS compare more fields in
    ///     their own tests.
    /// </summary>
    public static void Compare(string image, DiscFileSystem fs, List<Dictionary<string, object?>> entries, bool content, List<string> failures,
        Func<string, bool>? ignoreExtra = null)
    {
        var found = Walk(fs, image, failures);
        var expected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var key = ComparisonKey(DatasetManifest.Str(entry, "path")!);
            if (!expected.Add(key)) failures.Add($"{image}: '{key}' listed twice in the Windows manifest");
        }

        foreach (var extra in found.Keys.Where(p => !expected.Contains(p) && ignoreExtra?.Invoke(p) != true).Take(10))
        {
            failures.Add($"{image}: '{extra}' is not in the Windows manifest");
        }

        foreach (var entry in entries)
        {
            var path = ComparisonKey(DatasetManifest.Str(entry, "path")!);
            var directory = DatasetManifest.Bool(entry, "directory");

            if (!found.TryGetValue(path, out var listed))
            {
                failures.Add($"{image}: '{path}' is missing from the listing");
                continue;
            }

            if (listed.IsDirectory != directory)
            {
                failures.Add($"{image}: '{path}' is a {(listed.IsDirectory ? "directory" : "file")}, Windows says otherwise");
                continue;
            }

            if (directory || DatasetManifest.Reparse(entry) is not null)
            {
                continue;
            }

            try
            {
                var length = DatasetManifest.Num(entry, "length");

                var actualLength = fs.GetFileLength(listed.ListedPath);
                if (actualLength != length)
                {
                    failures.Add($"{image}: '{path}' length {actualLength}, Windows {length}");
                }

                if (content)
                {
                    using var stream = fs.OpenFile(listed.ListedPath, FileMode.Open, FileAccess.Read);

                    if (!DatasetManifest.Sha256Matches(stream, DatasetManifest.Str(entry, "sha256")))
                    {
                        failures.Add($"{image}: '{path}' content differs from Windows");
                    }
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{image}: '{path}': {ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}