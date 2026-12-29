using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace CorpusTests;

/// <summary>
/// The known failures of a format's reader: known-failures.tsv in its test project, with the fixture, case, verdict and kinds of each case that
/// is not right. A case that is not in it has to be right, or not tested. A missing file has none.
/// </summary>
public sealed class Baseline
{
    internal const string FileName = "known-failures.tsv";

    private const string Header = "# fixture\tcase\tverdict\tkinds";

    private readonly Dictionary<string, Dictionary<string, string>> _failures;

    private Baseline(Dictionary<string, Dictionary<string, string>> failures) => _failures = failures;

    /// <summary>A case that is not as the list says. A verdict is followed by its kinds in brackets.</summary>
    /// <param name="Case">The case's ID.</param>
    /// <param name="Before">What the list says.</param>
    /// <param name="Now">What the reader did.</param>
    public sealed record Change(string Case, string Before, string Now)
    {
        /// <summary>Whether a listed failure is gone.</summary>
        public bool IsFixed => Now == "right";
    }

    internal static Baseline Empty => new([]);

    /// <summary>The fixtures that the list names.</summary>
    public IEnumerable<string> Fixtures => _failures.Keys;

    /// <summary>The list in the test project of an assembly, or null when the assembly does not run below the repository.</summary>
    public static string? FileOf(Assembly tests)
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "DiscUtils.slnx")))
            {
                return Path.Combine(folder.FullName, "Tests", tests.GetName().Name!, FileName);
            }
        }

        return null;
    }

    /// <summary>
    /// Makes sure that the list can be written, and that no other run writes it until the result is disposed: <c>dotnet test</c> without
    /// a framework runs all at the same time.
    /// </summary>
    internal static FileStream LockForWriting(string? file)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new InvalidOperationException("The known failures are those on Windows, where names with a backslash read differently. They cannot be written here.");
        }

        if (file is null)
        {
            throw new InvalidOperationException("The known failures can only be written below the repository.");
        }

        try
        {
            return new(file + ".lock", FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"{file} is being written by another run. Give one framework with -f.", e);
        }
    }

    internal string? SourceFile { get; init; }
    internal string? Digest { get; private init; }
    internal string State => Digest is null ? "missing" : _failures.Count == 0 ? "empty" : "present";

    internal bool Unchanged() => SourceFile is not null && Digest == Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(SourceFile)));

    /// <summary>Reads a strict UTF-8 four-column failure list. A missing file compares as empty for development only.</summary>
    /// <exception cref="InvalidDataException">Malformed header, row or duplicate fixture/case pair.</exception>
    public static Baseline Load(string? file)
    {
        if (file is null)
        {
            return Empty;
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(file);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return Empty;
        }

        using var reader = new StringReader(new UTF8Encoding(false, true).GetString(bytes));
        if (reader.ReadLine() is not { } header || header != Header && header != "\uFEFF" + Header)
        {
            throw new InvalidDataException($"Invalid baseline header in {file}.");
        }

        var failures = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var number = 1;
        while (reader.ReadLine() is { } line)
        {
            number++;
            if (line.Split('\t') is not [var name, var id, var verdict, var kinds]
                || !CorpusSet.ValidKey(name) || name.StartsWith('#') || name.Contains(';') || !CorpusSet.ValidKey(id)
                || verdict is not ("wrong" or "hang" or "crash") || !ValidKinds(kinds)
                || !Cases(failures, name).TryAdd(id, Text(verdict, kinds)))
            {
                throw new InvalidDataException($"Invalid or duplicate baseline entry in {file} at line {number}.");
            }
        }

        return new(failures) { Digest = Convert.ToHexString(SHA256.HashData(bytes)), SourceFile = Path.GetFullPath(file) };
    }

    private static bool ValidKinds(string kinds)
    {
        var fields = kinds.Split(',');
        return fields.All(field => CorpusSet.ValidKey(field) && field == field.Trim() && !field.Contains(" [", StringComparison.Ordinal))
            && fields.Distinct(StringComparer.Ordinal).Count() == fields.Length;
    }

    internal IEnumerable<string> StaleKeys(CorpusSet set)
    {
        foreach (var (fixture, cases) in _failures)
        {
            if (set.Scope.Cases.TryGetValue(fixture, out var ids))
            {
                foreach (var id in cases.Keys.Except(ids, StringComparer.Ordinal).Where(id => id != Judge.NoCase))
                {
                    yield return $"{fixture}/{id}";
                }
            }
            else if (!set.Subset)
            {
                yield return fixture;
            }
        }
    }

    // A prior termination needs separate review. A gap in a previously failing field can hide a difference.
    private static bool Comparable(FixtureResult result, string id, string previous) =>
        result.CanClear(id) && previous.StartsWith("wrong [", StringComparison.Ordinal)
        && !previous[7..^1].Split(',').Any(field => result.Coverage.Gaps.Any(gap => gap.Field == field));

    /// <summary>This list with the results of a run in it. Invalid observations cannot replace existing lines. Fixtures that did not run keep their lines when they are in <paramref name="kept" />.</summary>
    public Baseline With(IEnumerable<FixtureResult> results, IReadOnlySet<string> kept) =>
        Project(results, kept, false);

    internal Baseline Project(IEnumerable<FixtureResult> results, IReadOnlySet<string> kept, bool retainAll)
    {
        var failures = _failures.Where(f => kept.Contains(f.Key)).ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
        foreach (var result in results)
        {
            var name = result.Fixture.Name;
            if (result.InvalidEvidence)
            {
                if (_failures.TryGetValue(name, out var saved))
                {
                    failures[name] = saved;
                }

                continue;
            }

            failures.Remove(name);
            // Missing, blocked and unobserved answers cannot retire a known failure in the proposal.
            if (_failures.TryGetValue(name, out var previous))
            {
                var current = result.Cases.ToDictionary(c => c.Case, StringComparer.Ordinal);
                foreach (var (id, value) in previous)
                {
                    if (retainAll || (current.TryGetValue(id, out var row)
                        ? row.Verdict == Verdict.NotTested || !Comparable(result, id, value)
                        : id != Judge.NoCase || !Comparable(result, id, value)))
                    {
                        Cases(failures, name).Add(id, value);
                    }
                }
            }

            foreach (var verdict in result.Cases.Where(c => !c.IsFine))
            {
                Cases(failures, name).TryAdd(verdict.Case, Text(verdict));
            }
        }

        return new(failures);
    }

    /// <summary>Writes the list, sorted.</summary>
    public void Write(string file) => File.WriteAllText(file, SortedText());

    internal byte[] Serialize() => new UTF8Encoding(false, true).GetBytes(SortedText());

    private string SortedText()
    {
        var lines = _failures.SelectMany(f => f.Value.Select(c => (Fixture: f.Key, Case: c.Key, Failure: c.Value)))
            .OrderBy(l => l.Fixture, StringComparer.Ordinal).ThenBy(l => l.Case, StringComparer.Ordinal)
            .Select(l => $"{l.Fixture}\t{l.Case}\t{l.Failure[..^1].Replace(" [", "\t")}");
        return string.Join('\n', lines.Prepend(Header)) + "\n";
    }

    /// <summary>The cases of a fixture that are not as the list says: worse, of another kind, or right now.</summary>
    public IReadOnlyList<Change> Compare(FixtureResult result)
    {
        var known = _failures.GetValueOrDefault(result.Fixture.Name) ?? [];
        var changes = new List<Change>();
        foreach (var verdict in result.Cases)
        {
            var before = known.GetValueOrDefault(verdict.Case);
            var now = before is not null && verdict.Verdict == Verdict.Right && !Comparable(result, verdict.Case, before)
                ? "not-tested" : verdict.IsFine ? verdict.VerdictText : Text(verdict);
            if (before is null ? !verdict.IsFine : before != now)
            {
                changes.Add(new(verdict.Case, before ?? "right", now));
            }
        }

        // The cases of the list that the result has no verdict for: objects without a case have one only when they differ.
        changes.AddRange(known.Where(k => result.Cases.All(c => c.Case != k.Key))
            .Select(k => new Change(k.Key, k.Value, k.Key != Judge.NoCase ? "no such case" : Comparable(result, k.Key, k.Value) ? "right" : "not-tested")));
        return changes;
    }

    /// <summary>Whether the list has this case of a fixture.</summary>
    public bool Has(string fixture, string id) => _failures.TryGetValue(fixture, out var cases) && cases.ContainsKey(id);

    private static Dictionary<string, string> Cases(Dictionary<string, Dictionary<string, string>> failures, string fixture)
    {
        if (!failures.TryGetValue(fixture, out var cases))
        {
            failures[fixture] = cases = new(StringComparer.Ordinal);
        }

        return cases;
    }

    private static string Text(CaseVerdict verdict) => Text(verdict.VerdictText, verdict.KindsText);

    private static string Text(string verdict, string kinds) => $"{verdict} [{kinds}]";
}
