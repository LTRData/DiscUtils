using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace CorpusTests;

/// <summary>Candidate runs can explain differences. Only a separate, approved command can replace a baseline.</summary>
internal static class BaselinePromotion
{
    internal const string CandidateFile = "candidate.tsv";

    // A conservative projection can retain a prior answer. It must still match every actual result.
    internal static bool Comparable(Baseline prior, IReadOnlyList<FixtureResult> results)
    {
        if (results.Count == 0 || results.Any(r => r.Incomplete || r.Cases.Any(c => c.Verdict is not (Verdict.Right or Verdict.Wrong))))
        {
            return false;
        }

        var projection = prior.With(results, prior.Fixtures.ToHashSet(StringComparer.Ordinal));
        return results.All(r => projection.Compare(r).Count == 0);
    }

    internal static string Stage(string folder, Baseline projection)
    {
        var path = Path.Combine(folder, CandidateFile);
        var bytes = projection.Serialize();
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
        }

        var hash = Hash(bytes);
        CheckList(path, hash);
        return hash;
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static Baseline CheckList(string path, string expected)
    {
        var list = Baseline.Load(path);
        if (list.Digest != expected || Hash(list.Serialize()) != expected)
        {
            throw new InvalidDataException($"Changed or noncanonical candidate {path}.");
        }

        return list;
    }

    internal static int Run(string[] args, Assembly adapter)
    {
        try
        {
            if (args is not [var action, var receipt, var inventory, var oldHash, var newHash, var approval]
                || action is not ("--check-baseline" or "--promote-baseline"))
            {
                throw new ArgumentException("Expected action, runner.json, inventory, prior SHA-256, candidate SHA-256 and approved runner SHA-256.");
            }

            var target = Baseline.FileOf(adapter) ?? throw new InvalidOperationException("Run the adapter below its solution.");
            var promote = action == "--promote-baseline";
            using var writer = promote ? Lock(target) : null;
            var bytes = Validate(adapter, target, Path.GetFullPath(receipt), Path.GetFullPath(inventory), oldHash, newHash, approval);
            if (promote)
            {
                Replace(target, oldHash, bytes, newHash);
            }
            else
            {
                Console.WriteLine("Validated evidence only. No baseline written.");
            }

            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return CorpusWorker.Failed;
        }
    }

    private static FileStream Lock(string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Baseline promotion requires Windows.");
        }

        var root = Path.GetPathRoot(target)!;
        if (root.Length != 3 || new DriveInfo(root) is not { DriveType: DriveType.Fixed, DriveFormat: "NTFS" })
        {
            throw new IOException("Promotion requires a local fixed NTFS volume.");
        }

        CheckPath(target);
        return Baseline.LockForWriting(target);
    }

    private static void CheckPath(string file)
    {
        for (FileSystemInfo? item = new FileInfo(file); item is not null; item = item is FileInfo f ? f.Directory : ((DirectoryInfo)item).Parent)
        {
            if (!item.Exists || item.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new IOException($"Missing or redirected evidence or baseline path: {item.FullName}.");
            }
        }
    }

    private static byte[] Verified(string path, string expected)
    {
        CheckPath(path);
        var bytes = File.ReadAllBytes(path);
        if (Hash(bytes) != expected)
        {
            throw new InvalidDataException($"SHA-256 mismatch for {path}.");
        }

        return bytes;
    }

    // Approval covers the trusted runner's receipt, including TRX, completion ledger and exact binary identities.
    // It is not a signature. The reviewer must obtain the hashes independently of the promotion command.
    private static byte[] Validate(Assembly adapter, string target, string receipt, string inventory,
        string oldHash, string newHash, string approval)
    {
        CheckPath(target);
        var prior = Baseline.Load(target);
        if (prior.Digest != oldHash || Path.GetFileName(receipt) != "runner.json")
        {
            throw new InvalidDataException("Stale baseline or invalid receipt path.");
        }

        var folder = Path.GetDirectoryName(receipt)!;
        var root = new DirectoryInfo(folder).Parent?.Parent?.Parent ?? throw new InvalidDataException("Invalid report hierarchy.");
        var run = JsonNode.Parse(Verified(receipt, approval))!.AsObject();
        var completion = JsonNode.Parse(Verified(Path.Combine(folder, "completion.json"), (string)run["CompletionHash"]!))!.AsObject();
        var identity = JsonNode.Parse(Verified(Path.Combine(folder, "identity.json"), (string)run["IdentityHash"]!))!.AsObject();
        var id = Guid.Parse((string)completion["RunId"]!);
        var format = (string)completion["Format"]!;
        if ((string?)run["Status"] != "reconciled" || (string?)run["RunId"] != id.ToString("N")
            || root.Name != id.ToString("N") || Path.GetFileName(folder) != root.Name
            || (string?)completion["Mode"] != "candidate" || (bool?)completion["EligibleForRunnerCheck"] != true
            || (bool?)completion["ScopeAccounted"] != true || (bool?)completion["ExecutionComplete"] != true
            || (string?)completion["Inventory"] != "matched" || (bool?)completion["RetainAllPrior"] != false
            || (string?)completion["Target"] != target || (string?)completion["BaselineHash"] != oldHash
            || (string?)completion["CandidateHash"] != newHash || (string?)identity["Format"] != format
            || (string?)identity["RunId"] != id.ToString() || (string?)identity["BaselineHash"] != oldHash
            || (string?)identity["OSDescription"] != System.Runtime.InteropServices.RuntimeInformation.OSDescription
            || (string?)identity["FrameworkDescription"] != System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription)
        {
            throw new InvalidDataException("Evidence does not describe this completed candidate run.");
        }

        var binaries = identity["Assemblies"]!.AsArray();
        foreach (var assembly in new[] { adapter, typeof(CorpusSet).Assembly }.Concat(adapter.GetReferencedAssemblies()
            .Where(a => a.Name?.StartsWith("DiscUtils.", StringComparison.Ordinal) == true).Select(Assembly.Load)))
        {
            var binary = binaries.Single(a => (string?)a!["FullName"] == assembly.FullName)!;
            Verified(assembly.Location, (string)binary["Sha256"]!);
        }

        var located = CorpusSet.Locate(format) ?? throw new InvalidDataException("Missing dataset.");
        if (located.InProcess || located.Subset || located.Candidate
            || (string?)completion["ManifestRoot"] != Path.GetFullPath(located.ManifestFolder)
            || (string?)completion["AssetRoot"] != Path.GetFullPath(located.ImagesFolder))
        {
            throw new InvalidDataException("Use the original unfiltered dataset roots.");
        }

        var set = new CorpusSet(format, located.ManifestFolder, located.ImagesFolder) { Inventory = inventory };
        var current = new QualificationIdentity(set, prior);
        if (current.InventoryHash != (string?)completion["InventoryHash"] || current.CorpusHash != (string?)completion["CorpusHash"]
            || current.InventoryHash != (string?)identity["InventoryHash"] || current.CorpusHash != (string?)identity["CorpusHash"]
            || (int?)run["Passed"] != current.Lines.Length + 2 || completion["Fixtures"]!.AsArray().Count != current.Lines.Length)
        {
            throw new InvalidDataException("Qualification scope or assets changed.");
        }

        // Hold the old file exclusively while opening every report input, including hard link aliases on Windows.
        using var guard = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.None);
        if (Convert.ToHexString(SHA256.HashData(guard)) != oldHash)
        {
            throw new InvalidDataException("Baseline changed during validation.");
        }

        Verified(receipt, approval);
        Verified(Path.Combine(folder, "completion.json"), (string)run["CompletionHash"]!);
        Verified(Path.Combine(folder, "identity.json"), (string)run["IdentityHash"]!);
        Verified(Path.Combine(root.FullName, "run.trx"), (string)run["TrxHash"]!);
        Verified(inventory, current.InventoryHash);
        var candidate = Path.Combine(folder, CandidateFile);
        var bytes = Verified(candidate, newHash);
        if (CheckList(candidate, newHash).StaleKeys(set).Any() || oldHash == newHash)
        {
            throw new InvalidDataException("Stale or unchanged candidate.");
        }

        return bytes;
    }

    // No fallback to overwrite, delete or copy. Once replacement starts, preserve everything for inspection.
    internal static void Replace(string target, string oldHash, byte[] bytes, string newHash,
        Action<FileStream, byte[]>? write = null, Action<string, string, string>? replace = null)
    {
        var prefix = target + "." + Guid.NewGuid().ToString("N");
        var sibling = prefix + ".new";
        var backup = prefix + ".bak";
        using (var file = new FileStream(sibling, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            if (write is null)
            {
                file.Write(bytes);
            }
            else
            {
                write(file, bytes);
            }

            file.Flush(flushToDisk: true);
        }

        CheckList(sibling, newHash);
        Verified(target, oldHash);
        try
        {
            (replace ?? File.Replace)(sibling, target, backup);
            Verified(target, newHash);
            Verified(backup, oldHash);
        }
        catch (Exception e)
        {
            throw new IOException($"Replacement attempted. Inspect {target}, {backup} and {sibling} before recovery. No rollback attempted.", e);
        }

        try
        {
            Console.WriteLine($"Replacement verified at {target}. Previous baseline retained at {backup}.");
        }
        catch (IOException e)
        {
            throw new IOException($"Replacement verified, reporting failed. Backup: {backup}.", e);
        }
    }
}
