using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace CorpusTests;

/// <summary>Projects settled jobs without replaying the reader, Guide, or the baseline comparison.</summary>
internal static class CorpusDiagnostics
{
    internal const string FileName = "diagnostics.jsonl";

    internal static void Write(string folder, CorpusSet set, IReadOnlyDictionary<string, FixtureExecution> jobs,
        Baseline baseline, QualificationIdentity? identity, bool reportsWritten)
    {
        var path = Path.Combine(folder, FileName);
        int invalid;
        using (var stream = new FileStream(path + ".partial", FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream))
        {
            invalid = WriteRows(writer, set, jobs, baseline, identity, reportsWritten);
        }

        File.Move(path + ".partial", path);
        if (invalid != 0)
        {
            throw new InvalidDataException($"{invalid} missing or invalid operation summaries. See {path}.");
        }
    }

    private static int WriteRows(TextWriter writer, CorpusSet set, IReadOnlyDictionary<string, FixtureExecution> jobs,
        Baseline baseline, QualificationIdentity? identity, bool reportsWritten)
    {
        var scope = set.Scope;
        var missing = set.Missing.ToLookup(item => item.Fixture, item => item.File, StringComparer.Ordinal);
        var states = new Dictionary<string, int>();
        var attempts = 0;
        var cases = 0;
        var unavailable = 0;
        var invalid = 0;
        var judged = 0;

        writer.WriteLine(HalfPairs.ToJson(new
        {
            Kind = "run", Version = 2, set.RunId, set.Format, Runtime = Environment.Version.ToString(),
            set.InProcess, set.Subset, set.Requested, Runnable = scope.Runnable.Count, scope.Problems,
            identity?.InventoryHash, identity?.CorpusHash, BaselineHash = baseline.Digest
        }));

        foreach (var name in scope.Selected.Order(StringComparer.Ordinal))
        {
            var job = jobs.GetValueOrDefault(name);
            var result = job?.Result;
            var detail = job?.Diagnostics;
            var state = job?.State ?? (scope.Errors.ContainsKey(name) ? "invalid" : "not-started");
            states[state] = states.GetValueOrDefault(state) + 1;
            writer.WriteLine(HalfPairs.ToJson(new
            {
                Kind = "fixture", Fixture = name, State = state, Manifest = scope.Digests.GetValueOrDefault(name),
                Missing = missing[name], Expected = scope.Cases.GetValueOrDefault(name), job?.Requested,
                Error = job?.Error ?? scope.Errors.GetValueOrDefault(name), job?.Fault, detail?.Limits,
                ReferenceMount = result?.Fixture.Mount, ExpectedOpen = result?.Fixture.Open.ToString(),
                result?.Coverage.WorkerOpened, result?.Opened, result?.Coverage.Completed, result?.Incomplete,
                result?.InvalidEvidence, result?.Coverage.Gaps, result?.Coverage.Hidden, Evidence = detail
            }));

            var number = 0;
            void Attempt(WorkerAttempt? worker, AttemptDiagnostics? evidence)
            {
                attempts++;
                if (evidence?.Summary == "unavailable")
                {
                    unavailable++;
                }
                else if (evidence?.Summary != "received")
                {
                    invalid++;
                }

                writer.WriteLine(HalfPairs.ToJson(new
                {
                    Kind = "attempt", Fixture = name, Number = ++number, Final = worker?.Final ?? true,
                    Stop = worker?.Stop.ToString() ?? "debug", worker?.SkipKeys, worker?.ExitCode, worker?.Deadline,
                    worker?.Rows, worker?.Done, worker?.Torn, worker?.Operation, worker?.Path, Evidence = evidence
                }));
            }

            foreach (var worker in job?.Attempts ?? [])
            {
                Attempt(worker, worker.Diagnostics);
            }

            if (detail?.DebugPass is { } pass)
            {
                Attempt(null, pass);
            }

            if (result is null)
            {
                continue;
            }

            judged++;
            var ordinal = 0;
            foreach (var verdict in result.Cases)
            {
                cases++;
                var known = verdict.Case == Judge.NoCase ? null : result.Fixture.Cases[ordinal];
                writer.WriteLine(HalfPairs.ToJson(new
                {
                    Kind = "case", Fixture = name, Ordinal = ++ordinal, verdict.Case, Expected = known?.ResultText,
                    known?.Proven, Split = known?.HasLenient, verdict.Answer, verdict.VerdictText, verdict.Kinds,
                    Differences = verdict.Differences.Count, Coverage = detail?.Coverage.GetValueOrDefault(verdict.Case),
                    Reason = result.Coverage.Reasons.GetValueOrDefault(verdict.Case), Known = baseline.Has(name, verdict.Case)
                }));
            }
        }

        writer.WriteLine(HalfPairs.ToJson(new
        {
            Kind = "end", set.RunId, Selected = scope.Selected.Count, States = states, Attempts = attempts, Cases = cases,
            Judged = judged, UnavailableSummaries = unavailable, InvalidSummaries = invalid, ReportsWritten = reportsWritten
        }));
        return invalid;
    }
}
