using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CorpusTests;

/// <summary>
/// Only explicit report-only comparison pays for asset verification. A reviewed inventory pins the raw manifests,
/// including expectations and publication hashes. The local digest alone cannot establish completeness.
/// </summary>
internal sealed class QualificationIdentity
{
    private sealed record Content(long Bytes, string Sha256)
    {
        internal static Content Expected(JsonNode node)
        {
            if ((long?)node["bytes"] is not >= 0 || (string?)node["sha256"] is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigit))
            {
                throw new InvalidDataException("A qualification asset needs a length and SHA-256.");
            }

            return new((long)node["bytes"]!, hash.ToUpperInvariant());
        }

        internal void Check(Stream stream, string file)
        {
            if (stream.Length != Bytes || Convert.ToHexString(SHA256.HashData(stream)) != Sha256)
            {
                throw new InvalidDataException($"Length or SHA-256 mismatch for {file}.");
            }
        }
    }

    private sealed record Asset(string Path, Content Stored, Content Logical);

    private readonly Dictionary<string, Asset> _verified = new(StringComparer.Ordinal);

    internal string InventoryHash { get; }
    internal string[] Lines { get; }
    internal string CorpusHash { get; }
    internal int AssetCount => _verified.Count;
    private readonly string _inventory;
    private readonly string _baseline;
    private readonly string _baselineHash;
    private readonly Guid _run = Guid.NewGuid();

    internal QualificationIdentity(CorpusSet set, string inventory, string expectedHash, string baseline)
    {
        var scope = set.Scope;
        _inventory = Path.GetFullPath(inventory);
        _baseline = Path.GetFullPath(baseline);
        _baselineHash = HashFile(_baseline);
        var bytes = File.ReadAllBytes(_inventory);
        InventoryHash = Convert.ToHexString(SHA256.HashData(bytes));
        if (!string.Equals(InventoryHash, expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Qualification inventory SHA-256 differs from the pinned digest.");
        }
        using var reader = new StringReader(new UTF8Encoding(false, true).GetString(bytes));
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
        {
            lines.Add(line);
        }

        Lines = [.. lines];
        if (scope.Problems.Count != 0 || Lines.Length == 0 || Lines.Length != scope.Selected.Count
            || !scope.Selected.SequenceEqual(scope.Runnable))
        {
            throw new InvalidDataException("Comparison needs a complete selected fixture set and matching inventory.");
        }

        // Check the entire roster before opening any payload. A case ID is local to one fixture.
        foreach (var (index, name) in scope.Selected.Index())
        {
            var row = JsonNode.Parse(Lines[index])!.AsObject();
            if ((string?)row["Format"] != set.Format || (string?)row["Name"] != name || (string?)row["Manifest"] != scope.Digests[name]
                || row["Cases"] is not JsonArray cases || !cases.Select(id => (string?)id).SequenceEqual(scope.Cases[name]))
            {
                throw new InvalidDataException($"Inventory differs at {set.Format}/{name}.");
            }
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var name in scope.Selected)
        {
            var manifest = set.ReadManifest(name, out var digest);
            if (scope.Digests[name] != digest || manifest["fixture"] is { } owner && (string?)owner != name)
            {
                throw new InvalidDataException($"Manifest changed or misnamed for {name}.");
            }

            var view = manifest["views"]![0]!;
            var images = manifest["images"]!.AsArray();
            // The manifest digest binds all fields, including exact cases, roles and expectations.
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                set.Format, Name = name, Manifest = digest, Cases = scope.Cases[name],
                View = (string)view["file"]!, Images = images.Select(image => new { Role = (string)image!["role"]!, File = (string)image["file"]! })
            }));
            Verify(set, view);
            foreach (var image in images)
            {
                Verify(set, image!);
            }
        }

        CorpusHash = Convert.ToHexString(hash.GetHashAndReset());
    }

    private static string Resolve(CorpusSet set, string file)
    {
        if (!CorpusSet.ValidKey(file) || file is "." or ".." || file.IndexOfAny(['/', '\\', ':']) >= 0 || file.EndsWith(".zst", StringComparison.Ordinal)
            || set.Candidates(file).Select(Path.GetFullPath).Distinct(StringComparer.Ordinal).Take(2).ToArray() is not [var path])
        {
            throw new InvalidDataException($"Invalid, missing or ambiguous asset {file}.");
        }

        return path;
    }

    private void Verify(CorpusSet set, JsonNode node)
    {
        var file = (string)node["file"]!;
        var path = Resolve(set, file);
        var packed = path.EndsWith(".zst", StringComparison.Ordinal);
        var logical = Content.Expected(node);
        var stored = packed ? Content.Expected(node["published"] ?? throw new InvalidDataException($"Unpinned archive {file}.")) : logical;
        var asset = new Asset(path, stored, logical);
        if (_verified.TryGetValue(file, out var previous))
        {
            if (previous != asset)
            {
                throw new InvalidDataException($"Conflicting identities for shared asset {file}.");
            }

            return;
        }

        using var stream = File.OpenRead(path);
        stored.Check(stream, path);
        if (packed)
        {
            stream.Position = 0;
            using var decoded = new SeekableZstdStream(stream, ownsInner: false);
            logical.Check(decoded, file);
        }

        _verified.Add(file, asset);
    }

    // Reuse the logical verification only for the identical stored bytes and the same resolution.
    internal void Recheck(CorpusSet set)
    {
        var current = new CorpusSet(set.Format, set.ManifestFolder, set.ImagesFolder, set.Selection).Scope;
        if (HashFile(_baseline) != _baselineHash || InventoryHash != HashFile(_inventory)
            || current.Problems.Count != 0 || !current.Selected.SequenceEqual(set.Scope.Selected)
            || current.Selected.Any(name => current.Digests[name] != set.Scope.Digests[name]))
        {
            throw new InvalidDataException("Baseline, inventory or manifest set changed during qualification.");
        }

        foreach (var (file, asset) in _verified)
        {
            if (Resolve(set, file) != asset.Path)
            {
                throw new InvalidDataException($"Asset resolution changed for {file}.");
            }

            using var stream = File.OpenRead(asset.Path);
            asset.Stored.Check(stream, asset.Path);
        }
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal void Record(string folder, CorpusSet set, Assembly adapter)
    {
        var bin = Path.GetDirectoryName(adapter.Location)!;
        Directory.CreateDirectory(folder);
        using var stream = new FileStream(Path.Combine(folder, "identity.json"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(stream, new
        {
            RunId = _run, set.Format, BaselineHash = _baselineHash, InventoryHash, CorpusHash, AssetCount,
            Scope = set.Selection.Count == 0 ? "full" : "subset", Fixtures = set.Scope.Selected,
            DatasetRevision = Environment.GetEnvironmentVariable("DISCUTILS_CORPUS_REVISION"),
            ReaderRevision = Environment.GetEnvironmentVariable("DISCUTILS_CORPUS_READER_REVISION"),
            ObserverRevision = Environment.GetEnvironmentVariable("DISCUTILS_CORPUS_OBSERVER_REVISION"),
            RuntimeInformation.OSDescription, RuntimeInformation.ProcessArchitecture, RuntimeInformation.FrameworkDescription,
            Parallelism = Room.Parallel, Limits = ReaderLimits.Default, Policy = "report-only", PublicationEnabled = false,
            Assemblies = Directory.EnumerateFiles(bin, "*.dll").Where(file =>
                Path.GetFileName(file).StartsWith("DiscUtils", StringComparison.Ordinal) ||
                Path.GetFileName(file).StartsWith("CorpusTests", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal).Select(file => new
                {
                    Name = Path.GetFileName(file), Assembly = AssemblyName.GetAssemblyName(file).FullName, Sha256 = HashFile(file)
                })
        });
    }

    internal void Complete(string folder, CorpusSet set, IReadOnlyList<FixtureResult> results)
    {
        Recheck(set);
        if (!results.Select(result => result.Fixture.Name).Order(StringComparer.Ordinal).SequenceEqual(set.Scope.Selected))
        {
            throw new InvalidDataException("Comparison did not finish every selected fixture.");
        }

        foreach (var result in results)
        {
            var ids = result.Cases.Select(verdict => verdict.Case).ToArray();
            if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length ||
                !ids.Where(id => id != Judge.NoCase).Order(StringComparer.Ordinal)
                    .SequenceEqual(set.Scope.Cases[result.Fixture.Name].Order(StringComparer.Ordinal)))
            {
                throw new InvalidDataException($"Comparison case inventory differs for {result.Fixture.Name}.");
            }
        }

        using var stream = new FileStream(Path.Combine(folder, "completion.json"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(stream, new
        {
            RunId = _run, InventoryHash, CorpusHash, BaselineHash = _baselineHash,
            Scope = set.Selection.Count == 0 ? "full" : "subset",
            Fixtures = results.Select(result => new { Name = result.Fixture.Name, Cases = result.Cases.Count }),
            VerdictCounts = results.SelectMany(result => result.Cases).GroupBy(c => c.VerdictText)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal),
            FullyObserved = results.All(result => result.Events.Count == 0 && result.Cases.All(c => c.Verdict != Verdict.NotTested)),
            ResultsHash = HashFile(Path.Combine(folder, "results.tsv")), PublicationEnabled = false
        });
    }
}
