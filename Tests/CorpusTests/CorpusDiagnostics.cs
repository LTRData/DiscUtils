using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace CorpusTests;

/// <summary>One opt-in companion per run. Fixture tasks never share a mutable accumulator.</summary>
internal sealed class CorpusDiagnostics
{
    internal const string FileName = "diagnostics.jsonl";

    private readonly CorpusSet _set;
    private readonly bool _here;
    private readonly string _path;
    private readonly Guid _run = Guid.NewGuid();
    private readonly Dictionary<string, FixtureDiagnostics> _fixtures;

    internal CorpusDiagnostics(string folder, CorpusSet set, bool here)
    {
        _set = set;
        _here = here;
        _path = Path.Combine(folder, FileName);
        Directory.CreateDirectory(folder);
        File.Delete(_path);
        _fixtures = set.Fixtures.ToDictionary(name => name, _ => new FixtureDiagnostics(), StringComparer.Ordinal);
    }

    internal FixtureDiagnostics this[string fixture] => _fixtures[fixture];

    // Publish only after reconciliation and close. A partial temporary file is never a completed report.
    internal void Write(IReadOnlyList<FixtureResult> results, Baseline baseline, bool legacyWritten)
    {
        var temporary = $"{_path}.{_run:N}.tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream))
            {
                WriteRows(writer, results, baseline, legacyWritten);
            }

            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private void WriteRows(TextWriter writer, IReadOnlyList<FixtureResult> results, Baseline baseline, bool legacyWritten)
    {
        var byName = results.ToDictionary(r => r.Fixture.Name, StringComparer.Ordinal);
        var missing = _set.Missing.ToLookup(item => item.Fixture, item => item.File, StringComparer.Ordinal);
        var names = _fixtures.Keys.Concat(missing.Select(group => group.Key)).Concat(_set.Scope.Selected)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var states = new Dictionary<string, int>();
        var attempts = 0;
        var cases = 0;
        var complete = 0;
        var unavailable = 0;

        writer.WriteLine(HalfPairs.ToJson(new
        {
            Kind = "run", Version = 1, Run = _run, _set.Format, Runtime = Environment.Version.ToString(),
            InProcess = _here, Narrowed = _set.Selection.Count != 0, Runnable = _fixtures.Count, _set.Scope.Problems
        }));

        foreach (var name in names)
        {
            _fixtures.TryGetValue(name, out var diagnostic);
            byName.TryGetValue(name, out var result);
            var state = diagnostic?.State switch
            {
                null => missing.Contains(name) ? "missing" : _set.Scope.Names.Contains(name) && _set.Scope.Errors.ContainsKey(name) ? "invalidInput" : "unmatched",
                "queued" => "cancelledBeforeStart",
                var value => value
            };
            states[state] = states.GetValueOrDefault(state) + 1;
            if (diagnostic?.Complete == true)
            {
                complete++;
            }

            writer.WriteLine(HalfPairs.ToJson(new
            {
                Kind = "fixture", Fixture = name, State = state, Missing = missing[name].ToArray(),
                Answer = diagnostic?.Opened is not null, ReferenceMount = result?.Fixture.Mount,
                ExpectedOpen = result?.Fixture.Open.ToString(), Evidence = diagnostic
            }));

            if (diagnostic is null)
            {
                continue;
            }

            for (var index = 0; index < diagnostic.Attempts.Count; index++)
            {
                var attempt = diagnostic.Attempts[index];
                attempts++;
                if (attempt.Totals is null)
                {
                    unavailable++;
                }

                writer.WriteLine(HalfPairs.ToJson(new
                {
                    Kind = "attempt", Fixture = name, Number = index + 1,
                    Final = index == diagnostic.Attempts.Count - 1, Evidence = attempt
                }));
            }

            if (result is null)
            {
                continue;
            }

            var changes = baseline.Compare(result).ToLookup(change => change.Case, StringComparer.Ordinal);
            foreach (var verdict in result.Cases)
            {
                cases++;
                var known = result.Fixture.Cases.FirstOrDefault(c => c.Id == verdict.Case);
                writer.WriteLine(HalfPairs.ToJson(new
                {
                    Kind = "case", Fixture = name, verdict.Case, Expected = known?.ResultText, Proven = known?.Proven,
                    Split = known?.HasLenient, verdict.Answer, verdict.VerdictText, verdict.Kinds,
                    Differences = verdict.Differences.Count, Coverage = diagnostic.Coverage.GetValueOrDefault(verdict.Case),
                    Known = baseline.Has(name, verdict.Case), Change = changes[verdict.Case].FirstOrDefault()
                }));
            }
        }

        writer.WriteLine(HalfPairs.ToJson(new
        {
            Kind = "end", Run = _run, Selected = states.Values.Sum(), States = states, Attempts = attempts, Cases = cases,
            Judged = results.Count, CompleteAnswers = complete, UnavailableSummaries = unavailable, LegacyWritten = legacyWritten
        }));
    }
}
