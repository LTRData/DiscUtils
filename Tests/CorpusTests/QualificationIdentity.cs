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
/// Only explicit qualification pays for asset verification. A reviewed inventory pins the raw manifests,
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

    internal QualificationIdentity(CorpusSet set, Baseline baseline)
    {
        var scope = set.Scope;
        var bytes = File.ReadAllBytes(set.Inventory!);
        InventoryHash = Convert.ToHexString(SHA256.HashData(bytes));
        using var reader = new StringReader(new UTF8Encoding(false, true).GetString(bytes));
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
        {
            lines.Add(line);
        }

        Lines = [.. lines];
        if (set.InProcess || set.Subset || scope.Problems.Count != 0 || Lines.Length != scope.Names.Count
            || !baseline.Unchanged() || baseline.StaleKeys(set).Any())
        {
            throw new InvalidDataException("Qualification needs a complete isolated set, matching inventory and an existing baseline with current keys.");
        }

        // Check the entire roster before opening any payload. A case ID is local to one fixture.
        foreach (var (index, name) in scope.Names.Index())
        {
            var row = JsonNode.Parse(Lines[index])!.AsObject();
            if ((string?)row["Format"] != set.Format || (string?)row["Name"] != name || (string?)row["Manifest"] != scope.Digests[name]
                || row["Cases"] is not JsonArray cases || !cases.Select(id => (string?)id).SequenceEqual(scope.Cases[name]))
            {
                throw new InvalidDataException($"Inventory differs at {set.Format}/{name}.");
            }
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var name in scope.Names)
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
    internal void Recheck(CorpusSet set, Baseline baseline)
    {
        var current = new CorpusSet(set.Format, set.ManifestFolder, set.ImagesFolder).Scope;
        if (!baseline.Unchanged() || InventoryHash != Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(set.Inventory!)))
            || current.Problems.Count != 0 || !current.Names.SequenceEqual(set.Scope.Names)
            || current.Names.Any(name => current.Digests[name] != set.Scope.Digests[name]))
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

    internal static void Record(string folder, CorpusSet set, Baseline baseline, Assembly adapter, int parallel, QualificationIdentity? identity)
    {
        var assemblies = adapter.GetReferencedAssemblies().Where(a => a.Name?.StartsWith("DiscUtils.", StringComparison.Ordinal) == true)
            .Select(Assembly.Load).Append(adapter).Append(typeof(CorpusSet).Assembly).Distinct().OrderBy(a => a.FullName, StringComparer.Ordinal);
        using var stream = new FileStream(Path.Combine(folder, "identity.json"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(stream, new
        {
            set.RunId, set.Format, baseline.State, BaselineHash = baseline.Digest, identity?.InventoryHash, identity?.CorpusHash, identity?.AssetCount,
            DatasetRevision = Environment.GetEnvironmentVariable("DISCUTILS_CORPUS_REVISION"),
            RuntimeInformation.OSDescription, RuntimeInformation.ProcessArchitecture, RuntimeInformation.FrameworkDescription,
            Parallelism = parallel, Limits = ReaderLimits.Default, Policy = "report-only", PublicationEnabled = false,
            Assemblies = assemblies.Select(a => new
            {
                a.FullName, a.ManifestModule.ModuleVersionId,
                Version = a.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
                Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(a.Location)))
            })
        });
    }
}
