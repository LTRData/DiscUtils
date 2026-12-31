using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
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

    private readonly Lazy<Discovery> _fixtures;

    internal sealed class Discovery
    {
        internal List<string> Names { get; } = [];
        internal List<string> Selected { get; } = [];
        internal List<string> Runnable { get; } = [];
        internal List<(string, string)> Missing { get; } = [];
        internal List<string> Problems { get; } = [];
        internal Dictionary<string, string> Errors { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, string> Digests { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, string[]> Cases { get; } = new(StringComparer.Ordinal);
    }

    internal Discovery Scope => _fixtures.Value;

    internal CorpusSet(string format, string manifestFolder, string? imagesFolder = null, IReadOnlyCollection<string>? only = null)
    {
        Format = format;
        ManifestFolder = manifestFolder;
        ImagesFolder = imagesFolder ?? manifestFolder;
        Selection = Array.AsReadOnly(only?.ToArray() ?? []);
        _fixtures = new(FindFixtures);
    }

    /// <summary>The name of the format.</summary>
    public string Format { get; }

    internal IReadOnlyCollection<string> Selection { get; }

    /// <summary>Holds &lt;fixture&gt;.manifest.json.</summary>
    public string ManifestFolder { get; }

    /// <summary>Holds the listings and images that are not beside the manifests.</summary>
    public string ImagesFolder { get; }

    /// <summary>The fixtures with all their files, in ordinal order, narrowed by <c>DISCUTILS_CORPUS_ONLY</c>.</summary>
    public IReadOnlyList<string> Fixtures => Scope.Runnable.AsReadOnly();

    /// <summary>The files that a manifest names and that are not there.</summary>
    public IReadOnlyList<(string Fixture, string File)> Missing => Scope.Missing.AsReadOnly();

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
    public Fixture Load(string fixture)
    {
        var loaded = Read(fixture, out var digest);
        if (_fixtures.IsValueCreated && Scope.Digests.TryGetValue(fixture, out var previous) && previous != digest)
        {
            throw new InvalidDataException($"{fixture} changed after discovery.");
        }

        return loaded;
    }

    private Fixture Read(string name, out string digest) => new(this, name, ReadManifest(name, out digest));

    internal JsonObject ReadManifest(string name, out string digest)
    {
        var bytes = File.ReadAllBytes(Path.Combine(ManifestFolder, name + ManifestSuffix));
        digest = Convert.ToHexString(SHA256.HashData(bytes));
        return JsonNode.Parse(bytes)!.AsObject();
    }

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
            || Environment.GetEnvironmentVariable(prefix + "_ONLY") is not null
            || Environment.GetEnvironmentVariable(prefix + "_INVENTORY") is not null;
    }

    private static string[] Only(string? format = null)
    {
        var selection = (format is null ? null : Environment.GetEnvironmentVariable(Variable(format) + "_ONLY"))
            ?? Environment.GetEnvironmentVariable("DISCUTILS_CORPUS_ONLY");
        return selection?.Split(';', StringSplitOptions.TrimEntries) ?? [];
    }

    internal IEnumerable<string> Candidates(string file) =>
        new[] { ManifestFolder, ImagesFolder }
            .SelectMany(folder => new[] { Path.Combine(folder, file), Path.Combine(folder, file + ".zst") })
            .Where(File.Exists);

    private string? Find(string file) => Candidates(file).FirstOrDefault();

    private Discovery FindFixtures()
    {
        var scope = new Discovery();
        var requested = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in Selection)
        {
            if (string.IsNullOrWhiteSpace(token) || !requested.Add(token))
            {
                scope.Problems.Add($"Blank or duplicate fixture selection '{token}'.");
            }
        }

        try
        {
            scope.Names.AddRange(Directory.EnumerateFiles(ManifestFolder, "*" + ManifestSuffix)
                .Select(path => Path.GetFileName(path)[..^ManifestSuffix.Length]).Order(StringComparer.Ordinal));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            scope.Problems.Add($"Cannot discover {Format} in '{ManifestFolder}': {e.Message}");
        }

        if (ImagesFolder != ManifestFolder && !Directory.Exists(ImagesFolder))
        {
            scope.Problems.Add($"Missing image folder '{ImagesFolder}'.");
        }

        scope.Selected.AddRange(Selection.Count != 0 ? requested.Order(StringComparer.Ordinal) : scope.Names);
        var discovered = scope.Names.ToHashSet(StringComparer.Ordinal);
        foreach (var name in scope.Selected)
        {
            try
            {
                if (!discovered.Contains(name))
                {
                    throw new InvalidDataException("No matching manifest.");
                }

                if (!ValidKey(name) || name.StartsWith('#') || name.Contains(';'))
                {
                    throw new InvalidDataException("Invalid fixture name.");
                }

                var fixture = Read(name, out var digest);
                scope.Digests.Add(name, digest);
                var ids = fixture.Cases.Select(c => c.Id).ToArray();
                scope.Cases.Add(name, ids);
                if (ids.Any(id => !ValidKey(id) || id == Judge.NoCase) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
                {
                    throw new InvalidDataException("Invalid or duplicate case ID.");
                }

                var files = fixture.Images.Select(image => image.File).Prepend(fixture.ListingFile);
                var absent = files.Where(file => string.IsNullOrWhiteSpace(file) || Find(file) is null).ToList();
                if (absent.Count != 0)
                {
                    scope.Missing.AddRange(absent.Select(file => (name, file)));
                    throw new InvalidDataException($"Missing {string.Join(", ", absent)}.");
                }

                scope.Runnable.Add(name);
            }
            catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
            {
                var error = $"{e.GetType().Name}: {e.Message}";
                scope.Errors.Add(name, error);
                scope.Problems.Add($"{name}: {error}");
            }
        }

        if (scope.Runnable.Count == 0)
        {
            scope.Problems.Add($"No runnable {Format} fixtures.");
        }

        return scope;
    }

    internal static bool ValidKey(string key) => !string.IsNullOrWhiteSpace(key) && !key.Any(char.IsControl);
}
