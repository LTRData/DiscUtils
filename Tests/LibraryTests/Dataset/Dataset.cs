using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LibraryTests.Dataset;

/// <summary>
///     A lab dataset of Windows-built images with manifests, kept in the Test-Fixtures repository (https://github.com/LTRData/Test-Fixtures,
///     see its <c>dataset\README.md</c>); <see cref="ReFs.ReFsDataset.ReFs" /> is the ReFS one. Every dataset is a folder <c>&lt;driver&gt;</c>
///     (<c>ntfs</c>, <c>refs</c>) of one datasets folder: the directory named by <see cref="RootVariable" /> or its <c>dataset</c> child, else this repository's own <c>dataset</c> folder (for example unpacked from a dataset archive with
///     <c>lab-orchestrator archive-expand --dest dataset\&lt;driver&gt;</c>, Test-Fixtures' <c>tools\lab</c>). A dataset whose folder is not
///     there is skipped.
/// </summary>
/// <remarks>
///     <para>
///         The folder's <see cref="ListFileName" /> (written by <c>lab-orchestrator manifest</c>, Test-Fixtures' <c>tools\lab</c>) lists the files
///         of the dataset with their lengths, wherever they are in the folder. The tests only read listed files, found by file name, and a listed
///         file is required: a test of it fails when it is missing instead of being skipped. A test of an image the list does not name is skipped.
///     </para>
///     <para>
///         A dataset for another provider is one more instance here (its prefix and its driver folder), a <c>FixtureFact</c>
///         attribute that calls <see cref="SkipReason" />, and an opener built on <see cref="DatasetImage" />, which refuses a disk format it cannot open.
///     </para>
/// </remarks>
internal class Dataset
{
    /// <summary>
    ///     The directory containing the provider folders, or the Test-Fixtures checkout containing that directory.
    /// </summary>
    public const string RootVariable = "DISCUTILS_DATASET";

    /// <summary>The list of the dataset's files, in the dataset folder.</summary>
    public const string ListFileName = "manifest.json";

    private readonly HashSet<string> _excluded;
    private List<(string Path, long Length)>? _files;

    private readonly Lazy<string?> _root;

    internal Dataset(string prefix, string driver)
        : this(prefix, driver, Environment.GetEnvironmentVariable(RootVariable), AppContext.BaseDirectory,
            Environment.GetEnvironmentVariable(prefix + "_EXCLUDE_IMAGES")) { }

    internal Dataset(string prefix, string driver, string? configuredRoot, string baseDirectory, string? exclusions = null)
    {
        Prefix = prefix;
        // Defer configuration errors to the test body so xUnit can still discover the case.
        _root = new Lazy<string?>(() => ProviderFolder(driver, configuredRoot, baseDirectory));
        _excluded = new HashSet<string>(
            (exclusions ?? string.Empty).Split([';'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()),
            StringComparer.OrdinalIgnoreCase);
    }

    public string Prefix { get; }

    /// <summary>Image file names (no folder; separated by ';') the tests treat as unlisted, to measure what the others cover without them.</summary>
    public string ExcludeVariable => Prefix + "_EXCLUDE_IMAGES";

    /// <summary>The dataset folder (<c>&lt;datasets folder&gt;\&lt;driver&gt;</c>), or null when there is no datasets folder.</summary>
    public string? Root => _root.Value;

    public bool Available => Root is not null && Directory.Exists(Root);

    /// <summary>
    ///     The listed files (paths relative to the dataset folder, with '\', and lengths). Throws when the dataset folder has no
    ///     <see cref="ListFileName" />: a dataset without its list is broken, not absent.
    /// </summary>
    public IReadOnlyList<(string Path, long Length)> Files
    {
        get
        {
            if (_files is null)
            {
                var list = Full(ListFileName);

                if (!File.Exists(list))
                {
                    throw new FileNotFoundException($"The {Prefix} dataset at '{Root}' has no {ListFileName} (Test-Fixtures' lab-orchestrator manifest writes it).", list);
                }

                _files = DatasetManifest.Entries(DatasetManifest.Load(list), "files")
                                        .Select(f => (DatasetManifest.Str(f, "path")!, DatasetManifest.Num(f, "length")))
                                        .ToList();
            }

            return _files;
        }
    }

    /// <summary>
    ///     Why a test of the dataset (of one image, when <paramref name="image" /> names it without its extension) is skipped: there is no dataset,
    ///     or the list does not name the image. Null otherwise, also when the list itself is missing or broken (the test then fails on it).
    /// </summary>
    public string? SkipReason(string? image = null)
    {
        try
        {
            if (!Available)
            {
                return Root is null ? $"No {Prefix} dataset configured or found in the repository." : $"No {Prefix} dataset at {Root}.";
            }

            if (image is null || Image(image) is not null)
            {
                return null;
            }

            return _excluded.Any(p => string.Equals(System.IO.Path.GetFileNameWithoutExtension(p), image, StringComparison.OrdinalIgnoreCase))
                ? $"{image} is excluded by {ExcludeVariable}."
                : $"{image} is not listed in {Root}/{ListFileName}.";
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Whether <paramref name="path" />'s file name is listed in <see cref="ExcludeVariable" />.</summary>
    public bool IsExcluded(string path) => _excluded.Count > 0 && _excluded.Contains(System.IO.Path.GetFileName(path.Replace('\\', '/')));

    /// <summary>The full path of the listed file named <paramref name="fileName" />, or null when the list does not name it (or it is excluded).</summary>
    public string? TryPath(string fileName) => Find(f => System.IO.Path.GetFileName(f).Equals(fileName, StringComparison.OrdinalIgnoreCase), fileName);

    /// <summary>The full path of the listed file named <paramref name="fileName" />; throws when the list does not name it.</summary>
    public string Path(string fileName) =>
        TryPath(fileName) ?? throw new FileNotFoundException($"{fileName} is not listed in {Root}\\{ListFileName}.", fileName);

    /// <summary>
    ///     The full path of the listed image <paramref name="name" /> (a listed file of that name and any extension but <c>.json</c>, the
    ///     manifests' and side files'), or null when the list names none. Which disk format it is, is the opener's business.
    /// </summary>
    public string? Image(string name) =>
        Find(f => IsImage(f) && System.IO.Path.GetFileNameWithoutExtension(f).Equals(name, StringComparison.OrdinalIgnoreCase), name);

    /// <summary>The listed images (relative paths, with '\'), in ordinal order.</summary>
    public IEnumerable<string> Images() =>
        Files.Select(f => f.Path).Where(p => IsImage(p) && !IsExcluded(p)).OrderBy(p => p, StringComparer.Ordinal);

    /// <summary>
    ///     Whether an image a test walks to is there: false when it is not listed (<paramref name="imagePath" /> null, passed over) or listed but
    ///     missing (also a failure).
    /// </summary>
    public bool ImageExists(string name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? imagePath, List<string> failures)
    {
        if (imagePath is null)
        {
            return false;
        }

        if (File.Exists(imagePath))
        {
            return true;
        }

        failures.Add($"{name}: {imagePath} is listed in {ListFileName} but missing.");
        return false;
    }

    /// <summary>
    ///     The listed manifests whose file name matches <paramref name="pattern" /> (<c>*</c> and a suffix), in ordinal order, with their names
    ///     (without <c>.manifest.json</c>).
    /// </summary>
    public IEnumerable<(string Name, Dictionary<string, object?> Manifest)> Manifests(string pattern = "*.manifest.json")
    {
        var suffix = pattern.TrimStart('*');
        var names = Files.Select(f => System.IO.Path.GetFileName(f.Path.Replace('\\', System.IO.Path.DirectorySeparatorChar)))
                         .Where(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && n.EndsWith(".manifest.json", StringComparison.OrdinalIgnoreCase))
                         .OrderBy(n => n, StringComparer.Ordinal);

        foreach (var file in names)
        {
            yield return (file.Substring(0, file.Length - ".manifest.json".Length), DatasetManifest.Load(Path(file)));
        }
    }

    /// <summary>A path under the dataset folder, from a relative path written with '\' (as in the list).</summary>
    public string Full(string relativePath) => System.IO.Path.Combine(Root!, relativePath.Replace('\\', System.IO.Path.DirectorySeparatorChar));

    private static bool IsImage(string path) => !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

    private string? Find(Func<string, bool> match, string what)
    {
        var found = Files.Select(f => f.Path.Replace('\\', System.IO.Path.DirectorySeparatorChar)).Where(p => match(p) && !IsExcluded(p)).ToList();
        if (found.Count == 0) return null;
        if (found.Count > 1)
            throw new InvalidOperationException($"{what} is listed {found.Count} times in {Root}/{ListFileName}: {string.Join(", ", found)}.");

        var path = Full(found[0]);
        if (!File.Exists(path))
            throw new FileNotFoundException($"{found[0]} is listed in {Root}/{ListFileName} but missing.", path);
        return path;
    }

    private static string? ProviderFolder(string driver, string? configuredRoot, string baseDirectory)
    {
        if (!string.IsNullOrEmpty(configuredRoot))
        {
            var root = System.IO.Path.GetFullPath(configuredRoot);
            var nested = System.IO.Path.Combine(root, "dataset");
            bool HasProviders(string path) => Directory.Exists(System.IO.Path.Combine(path, driver)) ||
                (Directory.Exists(path) && Directory.EnumerateDirectories(path).Any(p => File.Exists(System.IO.Path.Combine(p, ListFileName))));

            var direct = HasProviders(root);
            var child = HasProviders(nested);
            if (direct && child)
                throw new InvalidDataException($"{RootVariable} '{root}' is ambiguous: both it and '{nested}' contain provider folders.");
            if (!direct && !child)
                throw new DirectoryNotFoundException($"{RootVariable} '{root}' contains no provider folders directly or under 'dataset'.");

            return System.IO.Path.Combine(direct ? root : nested, driver);
        }

        for (var directory = new DirectoryInfo(baseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(System.IO.Path.Combine(directory.FullName, "DiscUtils.slnx")))
            {
                var local = System.IO.Path.Combine(directory.FullName, "dataset", driver);
                return Directory.Exists(local) ? local : null;
            }
        }

        return null;
    }
}
