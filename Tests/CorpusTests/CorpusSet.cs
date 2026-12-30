using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace CorpusTests;

/// <summary>
/// The fixtures of one format on this machine: a folder with the manifests, and the listings and images beside them or in a second folder.
/// </summary>
public sealed class CorpusSet
{
    /// <summary>The root of a Test-Fixtures dataset, the same variable as LibraryTests' <c>Dataset.RootVariable</c>.</summary>
    private const string DatasetVariable = "DISCUTILS_DATASET";

    private const string ManifestSuffix = ".manifest.json";

    private readonly Lazy<(List<string> Fixtures, List<(string, string)> Missing)> _fixtures;

    internal CorpusSet(string format, string manifestFolder, string? imagesFolder = null, IReadOnlyCollection<string>? only = null)
    {
        Format = format;
        ManifestFolder = manifestFolder;
        ImagesFolder = imagesFolder ?? manifestFolder;
        Selection = only ?? [];
        _fixtures = new(() => FindFixtures(Selection));
    }

    /// <summary>The name of the format.</summary>
    public string Format { get; }

    internal IReadOnlyCollection<string> Selection { get; }

    /// <summary>Holds &lt;fixture&gt;.manifest.json.</summary>
    public string ManifestFolder { get; }

    /// <summary>Holds the listings and images that are not beside the manifests.</summary>
    public string ImagesFolder { get; }

    /// <summary>The fixtures with all their files, in ordinal order, narrowed by <c>DISCUTILS_CORPUS_ONLY</c>.</summary>
    public IReadOnlyList<string> Fixtures => _fixtures.Value.Fixtures;

    /// <summary>The files that a manifest names and that are not there.</summary>
    public IReadOnlyList<(string Fixture, string File)> Missing => _fixtures.Value.Missing;

    /// <summary>Whether <c>DISCUTILS_CORPUS_ONLY</c> narrows the fixtures.</summary>
    public static bool IsNarrowed => Only().Length != 0;

    /// <summary>The variable that names the folder of a format's set.</summary>
    internal static string Variable(string format) => "DISCUTILS_CORPUS_" + format.ToUpperInvariant();

    /// <summary>The set of a format, or null when none is configured and the format is optional.</summary>
    /// <exception cref="InvalidOperationException">A required dataset has no configured folder.</exception>
    public static CorpusSet? Locate(string format)
    {
        var folder = Folder(format);
        if (string.IsNullOrWhiteSpace(folder))
        {
            if (IsRequired(format))
            {
                throw new InvalidOperationException($"Required {format} dataset is not configured. Set {Variable(format)} or DISCUTILS_DATASET.");
            }

            return null;
        }

        return new(format, folder, Setting(Variable(format) + "_IMAGES"), Only(format));
    }

    /// <summary>Why the tests of a format are skipped, or null when it has a set.</summary>
    public static string? SkipReason(string format) => !IsRequired(format) && Folder(format) is null
        ? $"No {format} fixtures: set {Variable(format)}, DISCUTILS_CORPUS or {DatasetVariable} (see \"Corpus sets\" in BUILD.md)."
        : null;

    /// <summary>Reads the manifest of a fixture.</summary>
    public Fixture Load(string fixture) =>
        new(this, fixture, JsonNode.Parse(File.ReadAllBytes(Path.Combine(ManifestFolder, fixture + ManifestSuffix)))!.AsObject());

    /// <summary>Opens a listing or an image: the file itself, or its published form &lt;file&gt;.zst.</summary>
    public Stream OpenFile(string file)
    {
        var path = Find(file) ?? throw new FileNotFoundException($"{file} is neither in {ManifestFolder} nor in {ImagesFolder}.", file);
        return path.EndsWith(".zst", StringComparison.Ordinal)
            ? new SeekableZstdStream(path)
            : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    private static string? Folder(string format)
    {
        // A folder that is named for the format is taken as it is, so that a mistake in it fails instead of skipping.
        if (Environment.GetEnvironmentVariable(Variable(format)) is { } folder)
        {
            return folder;
        }

        if (Setting("DISCUTILS_CORPUS") is { } corpus && Path.Combine(corpus, format) is var child && Directory.Exists(child))
        {
            return child;
        }

        return Setting(DatasetVariable) is { } root && Path.Combine(root, "images", format) is var images
            && Directory.Exists(images) && Directory.EnumerateFiles(images, "*" + ManifestSuffix).Any()
                ? images
                : null;
    }

    private static string? Setting(string variable) => Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value ? value : null;

    internal static bool IsRequired(string format)
    {
        var prefix = Variable(format);
        return Setting(prefix + "_REQUIRED") == "1"
            || Environment.GetEnvironmentVariable(prefix) is not null
            || Environment.GetEnvironmentVariable(prefix + "_IMAGES") is not null
            || Environment.GetEnvironmentVariable(prefix + "_ONLY") is not null;
    }

    private static string[] Only(string? format = null)
    {
        var selection = (format is null ? null : Environment.GetEnvironmentVariable(Variable(format) + "_ONLY"))
            ?? Environment.GetEnvironmentVariable("DISCUTILS_CORPUS_ONLY");
        return selection?.Split(';', StringSplitOptions.TrimEntries) ?? [];
    }

    private string? Find(string file) =>
        new[] { ManifestFolder, ImagesFolder }
            .SelectMany(folder => new[] { Path.Combine(folder, file), Path.Combine(folder, file + ".zst") })
            .FirstOrDefault(File.Exists);

    private (List<string> Fixtures, List<(string Fixture, string File)> Missing) FindFixtures(IReadOnlyCollection<string> only)
    {
        var requested = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in only)
        {
            if (string.IsNullOrWhiteSpace(name) || !requested.Add(name))
            {
                throw new InvalidDataException($"Blank or duplicate fixture selection '{name}'.");
            }
        }

        var names = Directory.EnumerateFiles(ManifestFolder, "*" + ManifestSuffix)
            .Select(path => Path.GetFileName(path)[..^ManifestSuffix.Length])
            .Order(StringComparer.Ordinal)
            .ToList();
        var unknown = requested.Except(names, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (unknown.Count != 0)
        {
            throw new InvalidDataException($"Requested fixtures not found: {string.Join(", ", unknown)}.");
        }
        var fixtures = new List<string>();
        var missing = new List<(string, string)>();
        foreach (var name in names.Where(name => requested.Count == 0 || requested.Contains(name)))
        {
            var fixture = Load(name);
            var absent = fixture.Images.Select(image => image.File).Prepend(fixture.ListingFile).Where(file => Find(file) is null).ToList();
            missing.AddRange(absent.Select(file => (name, file)));
            if (absent.Count == 0)
            {
                fixtures.Add(name);
            }
        }

        return (fixtures, missing);
    }
}
