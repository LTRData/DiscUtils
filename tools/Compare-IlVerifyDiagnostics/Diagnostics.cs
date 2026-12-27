using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace CompareIlVerifyDiagnostics;

internal sealed record Identity(string Assembly, string Code, string Method, string Detail);

internal sealed record Finding(string Assembly, string Code, string Method, string Detail, string[] Offsets)
{
    internal Identity Key => new(Assembly, Code, Method, Detail);
}

internal sealed record Inventory(int SchemaVersion, string TargetFramework, string RuntimeIdentifier,
    string VerifierVersion, string SdkVersion, string SourceRevision, string[] Assemblies, Finding[] Diagnostics)
{
    internal void ValidateAgainst(Inventory current)
    {
        if (SchemaVersion != current.SchemaVersion || TargetFramework != current.TargetFramework ||
            RuntimeIdentifier != current.RuntimeIdentifier || VerifierVersion != current.VerifierVersion)
        {
            throw new InvalidDataException("Incompatible baseline schema, framework, RID or verifier version.");
        }

        if (string.IsNullOrWhiteSpace(SdkVersion) || !Regex.IsMatch(SourceRevision, "^[a-f0-9]{40}$") ||
            Assemblies.Length == 0 || Assemblies.Distinct().Count() != Assemblies.Length ||
            Assemblies.Except(current.Assemblies).Any())
        {
            throw new InvalidDataException("Invalid provenance or missing baseline assembly.");
        }

        var seen = new HashSet<Identity>();
        foreach (var item in Diagnostics)
        {
            if (!Assemblies.Contains(item.Assembly) || string.IsNullOrWhiteSpace(item.Method) ||
                string.IsNullOrWhiteSpace(item.Code) || string.IsNullOrWhiteSpace(item.Detail) ||
                item.Offsets.Length == 0 || item.Offsets.Any(offset => !Regex.IsMatch(offset, "^0x[0-9A-F]{8}$")) ||
                !seen.Add(item.Key))
            {
                throw new InvalidDataException($"Invalid or duplicate baseline entry for {item.Method}.");
            }
        }
    }
}

internal static class Diagnostics
{
    // Match the exact input path, including any spaces. Treat unknown output as a tool failure.
    private static readonly Regex Line = new(
        @"^\[IL\]: Error \[(?<code>\w+)\]: \[(?<path>.+?\.dll) : (?<method>.+)\]\[offset (?<offset>0x[0-9A-F]{8})\](?<detail>.+)$",
        RegexOptions.NonBacktracking);

    internal static Finding[] Read(string results, string managed, string[] assemblies)
    {
        var groups = new Dictionary<Identity, List<string>>();
        foreach (var name in assemblies)
        {
            var path = Path.Combine(managed, name + ".dll");
            var prefix = Path.Combine(results, "ilverify-" + name);
            var status = File.ReadAllText(prefix + ".exit").Trim();
            var lines = File.ReadAllLines(prefix + ".log");
            if (status == "0" && lines.Length == 1 && lines[0] == $"All Classes and Methods in {path} Verified.")
            {
                continue;
            }

            var count = lines.Length - 1;
            if (status != "2" || count < 1 || lines[count] != $"{count} Error(s) Verifying {path}")
            {
                throw new InvalidDataException($"Unexpected ILVerify exit ({status}), output or count for {name}.");
            }

            for (var index = 0; index < count; index++)
            {
                var match = Line.Match(lines[index]);
                if (!match.Success || match.Groups["path"].Value != path)
                {
                    throw new InvalidDataException($"Unrecognized output in {prefix}.log at line {index + 1}.");
                }

                var code = match.Groups["code"].Value;
                var detail = match.Groups["detail"].Value.Trim();
                if (code == "FileLoadErrorGeneric" || detail.StartsWith("Failed to load assembly", StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"Unresolved dependency in {name}: {detail}");
                }

                if (code == "BadTypeSpec")
                {
                    // Row numbers change with compilation. Retain the owning assembly.
                    detail = Regex.Replace(detail, @"(?<=\])0x[0-9A-Fa-f]{8}\)$", "<token>)");
                }

                var key = new Identity(name, code, match.Groups["method"].Value, detail);
                if (!groups.TryGetValue(key, out var offsets))
                {
                    offsets = [];
                    groups.Add(key, offsets);
                }

                offsets.Add(match.Groups["offset"].Value);
            }
        }

        return groups.OrderBy(pair => pair.Key.Assembly, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.Code, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.Method, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.Detail, StringComparer.Ordinal)
            .Select(pair => new Finding(pair.Key.Assembly, pair.Key.Code, pair.Key.Method,
                pair.Key.Detail, pair.Value.Order(StringComparer.Ordinal).ToArray())).ToArray();
    }
}

internal sealed record OffsetChange(Finding Previous, Finding Current);

internal sealed class Comparison
{
    internal List<Finding> Added { get; } = [];
    internal List<Finding> Resolved { get; } = [];
    internal List<OffsetChange> Moved { get; } = [];

    internal Comparison(Finding[] baseline, Finding[] current)
    {
        var remaining = baseline.ToDictionary(item => item.Key);
        foreach (var item in current)
        {
            if (!remaining.Remove(item.Key, out var previous))
            {
                Added.Add(item);
                continue;
            }

            // Cancel matching occurrences first, including repeated identical offsets.
            var oldOffsets = previous.Offsets.ToList();
            var newOffsets = item.Offsets.Where(offset => !oldOffsets.Remove(offset)).ToList();
            var moved = Math.Min(oldOffsets.Count, newOffsets.Count);
            if (moved > 0)
            {
                Moved.Add(new(previous with { Offsets = [.. oldOffsets.Take(moved)] },
                    item with { Offsets = [.. newOffsets.Take(moved)] }));
            }

            if (newOffsets.Count > moved)
            {
                Added.Add(item with { Offsets = [.. newOffsets.Skip(moved)] });
            }

            if (oldOffsets.Count > moved)
            {
                Resolved.Add(previous with { Offsets = [.. oldOffsets.Skip(moved)] });
            }
        }

        Resolved.AddRange(remaining.Values);
    }
}
