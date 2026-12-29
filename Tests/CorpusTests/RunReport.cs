using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;

namespace CorpusTests;

/// <summary>What could be compared, independently of whether it matched. Do not retain the listing.</summary>
internal sealed class ObservationCoverage
{
    internal bool WorkerOpened { get; init; }
    internal bool Completed { get; init; }
    internal int Hidden { get; init; }
    internal int Blocked { get; set; }
    internal IReadOnlyList<Gap> Gaps { get; init; } = [];
    internal Dictionary<string, string> Reasons { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// A fresh directory belongs to just one run. A start without a final record is never completion evidence.
/// The external runner must also establish that xunit actually ran every row and both facts.
/// </summary>
internal sealed class RunReport
{
    private readonly CorpusSet _set;
    private readonly string? _folder;
    private readonly QualificationIdentity? _identity;

    internal RunReport(CorpusSet set, Baseline baseline, Assembly adapter, int parallel)
    {
        _set = set;
        if (set.Diagnostics && (set.Report is null || set.Candidate))
        {
            throw new InvalidOperationException("Diagnostics require a report destination and cannot accompany candidate generation.");
        }

        if (set.Candidate && set.Inventory is null)
        {
            throw new InvalidOperationException("Candidates require qualification.");
        }

        if (set.Report is { } root)
        {
            _folder = Path.Combine(root, set.Format, $"net{Environment.Version.ToString(2)}", set.RunId.ToString("N"));
            if (Directory.Exists(_folder))
            {
                throw new IOException($"Report directory already exists: {_folder}.");
            }

            Directory.CreateDirectory(_folder);
            using var start = new FileStream(Path.Combine(_folder, "started.json"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(start, new { set.RunId, set.Format, set.Requested, set.Subset, set.InProcess });
        }

        if (set.Inventory is not null)
        {
            if (_folder is null || set.Subset || set.InProcess)
            {
                throw new InvalidOperationException("Qualification needs an isolated, unfiltered run and a report directory.");
            }

            _identity = new(set, baseline);
        }

        if (_folder is not null)
        {
            QualificationIdentity.Record(_folder, set, baseline, adapter, parallel, _identity);
        }
    }

    internal static void PrintStatus(FixtureResult result)
    {
        var coverage = result.Coverage;
        if (result.Incomplete || !Observed(result))
        {
            Console.WriteLine($"{result.Fixture.Name} execution {(result.Incomplete ? "incomplete" : "completed")}, " +
                $"attempts {result.Attempts}, gaps {coverage.Gaps.Count}, hidden {coverage.Hidden}, blocked {coverage.Blocked}, " +
                $"exclusions {string.Join(", ", coverage.Reasons.Select(pair => $"{pair.Key}={pair.Value}"))}");
        }
    }

    internal void Finish(ICorpusFormat format, IReadOnlyDictionary<string, FixtureExecution> jobs, Baseline baseline)
    {
        var written = false;
        try
        {
            WriteReports(format, jobs, baseline, ref written);
        }
        catch (Exception primary) when (_set.Diagnostics)
        {
            try
            {
                CorpusDiagnostics.Write(_folder!, _set, jobs, baseline, _identity, written);
            }
            catch (Exception secondary)
            {
                primary.Data[nameof(CorpusDiagnostics)] = secondary;
                Console.Error.WriteLine(secondary);
            }

            throw;
        }

        if (_set.Diagnostics)
        {
            CorpusDiagnostics.Write(_folder!, _set, jobs, baseline, _identity, written);
        }
    }

    private void WriteReports(ICorpusFormat format, IReadOnlyDictionary<string, FixtureExecution> jobs, Baseline baseline, ref bool written)
    {
        var scope = _set.Scope;
        var results = scope.Runnable.Select(name => jobs.GetValueOrDefault(name)?.Result).OfType<FixtureResult>().ToList();
        var accounted = scope.Problems.Count == 0 && results.Count == scope.Selected.Count
            && results.All(r => jobs[r.Fixture.Name].Requested && Matches(scope.Cases[r.Fixture.Name], r.Cases));
        var executed = accounted && results.All(r => !r.Incomplete && (_set.InProcess || r.History is [{ Stop: WorkerStop.Completed, Done: true }]));
        var observed = executed && results.All(Observed);
        var stale = _set.Subset ? [] : baseline.Fixtures.Except(scope.Names).Order(StringComparer.Ordinal).ToArray();
        var invalid = results.Where(r => r.InvalidEvidence).Select(r => r.Fixture.Name).ToArray();
        var agreement = invalid.Length == 0 && stale.Length == 0 && results.Count != 0 && results.All(r => baseline.Compare(r).Count == 0);
        var inventory = results.Select(InventoryLine).ToArray();
        string? identityError = null;
        try
        {
            _identity?.Recheck(_set, baseline);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            identityError = $"{e.GetType().Name}: {e.Message}";
        }

        var verification = _identity is null ? "unverified"
            : identityError is null && accounted && inventory.SequenceEqual(_identity.Lines) ? "matched" : "different";
        var complete = executed && !_set.InProcess && verification == "matched";
        var eligible = complete && (_set.Candidate ? BaselinePromotion.Comparable(baseline, results) : agreement);
        var mode = _set.InProcess ? "debug" : _set.Subset ? "subset" : _identity is null ? "regression" : _set.Candidate ? "candidate" : "qualification";
        var status = $"{format.Name} {mode}, {results.Count}/{scope.Selected.Count} judged, scope accounted {accounted}, " +
            $"execution complete {executed}, fully observed {observed}, invalid evidence {invalid.Length}, inventory {verification}, baseline agrees on available rows {agreement}.";
        Console.WriteLine(status);

        if (_folder is not null)
        {
            var retainAll = !complete || _set.Candidate && !eligible;
            var proposal = baseline.Project(results, baseline.Fixtures.ToHashSet(StringComparer.Ordinal), retainAll);
            var retention = _set.Candidate && !eligible ? " Candidate blocked. All prior failures retained."
                : retainAll ? " All prior failures retained because execution or identity is unverified." : "";
            var warning = invalid.Length == 0 ? "" : $"\n\nDiagnostic verdicts only for invalid observations in {string.Join(", ", invalid)}.";
            CorpusReport.Write(_folder, format, results, baseline, proposal, $"\n{status} {Baseline.FileName} is a proposal only.{retention}{warning}", stale);
            File.WriteAllLines(Path.Combine(_folder, "coverage.jsonl"), inventory);
            var candidateHash = _set.Candidate && eligible ? BaselinePromotion.Stage(_folder, proposal) : null;
            var final = Path.Combine(_folder, "completion.json");
            using (var stream = new FileStream(final + ".partial", FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                HalfPairs.WriteJson(stream, new
                {
                    _set.RunId, _set.Format, Mode = mode, _set.Requested, Discovered = scope.Names, scope.Problems, Runnable = scope.Runnable,
                    IdentityError = identityError, _identity?.InventoryHash, _identity?.CorpusHash, BaselineHash = baseline.Digest,
                    ManifestRoot = _set.Candidate ? Path.GetFullPath(_set.ManifestFolder) : null,
                    AssetRoot = _set.Candidate ? Path.GetFullPath(_set.ImagesFolder) : null,
                    CandidateHash = candidateHash, Target = _set.Candidate ? baseline.SourceFile : null,
                    BaselineState = baseline.State, StaleKeys = baseline.StaleKeys(_set), RetainAllPrior = retainAll, PublicationEnabled = false,
                    InvalidEvidence = invalid, ScopeAccounted = accounted, ExecutionComplete = executed, FullyObserved = observed,
                    Inventory = verification, BaselineAgreement = agreement, Stale = stale, EligibleForRunnerCheck = eligible,
                    Fixtures = scope.Selected.Select(name => Evidence(name, jobs.GetValueOrDefault(name), baseline))
                });
            }

            File.Move(final + ".partial", final);
            written = true;
        }

        if (_identity is not null && !eligible || jobs.Values.Any(j => !j.Requested && j.State == "faulted"))
        {
            throw new InvalidDataException(status);
        }
    }

    private static bool Matches(string[] ids, IReadOnlyList<CaseVerdict> rows) =>
        rows.Count > 0 && rows.Count(c => c.Case == Judge.NoCase) <= 1
        && ids.SequenceEqual(rows.Where(c => c.Case != Judge.NoCase).Select(c => c.Case));

    private static bool Observed(FixtureResult result) => result.Opened && result.Coverage is { Hidden: 0, Blocked: 0, Gaps.Count: 0, Reasons.Count: 0 }
        && result.Cases.All(c => c.Verdict != Verdict.NotTested);

    // One entry per manifest, including zero-case fixtures. A conditional dash difference isn't an expected named case.
    private string InventoryLine(FixtureResult result) => JsonSerializer.Serialize(new
    {
        _set.Format, result.Fixture.Name, Manifest = _set.Scope.Digests[result.Fixture.Name],
        Cases = result.Fixture.Cases.Select(c => c.Id),
        result.Coverage.WorkerOpened, result.Opened, result.Coverage.Completed, result.Coverage.Gaps,
        result.Coverage.Hidden, result.Coverage.Blocked, result.Coverage.Reasons,
        NotTested = result.Cases.Where(c => c.Verdict == Verdict.NotTested).Select(c => c.Case)
    });

    private static object? Details(FailureLog? log) => log is null ? null : new
    {
        log.Counts, log.Invalid, log.Examples
    };

    private object Evidence(string name, FixtureExecution? job, Baseline baseline)
    {
        var result = job?.Result;
        var scope = _set.Scope;
        return new
        {
            Name = name, Expected = scope.Cases.GetValueOrDefault(name),
            State = job?.State ?? (scope.Errors.ContainsKey(name) ? "invalid" : "not-started"),
            Requested = job?.Requested ?? false, Error = job?.Error ?? scope.Errors.GetValueOrDefault(name),
            result?.InvalidEvidence, job?.Fault, InProcess = Details(job?.InProcessFailures),
            Attempts = job?.Attempts.Select(a => new
            {
                Stop = a.Stop.ToString(), a.Fault, Observations = Details(a.Failures), a.Final, a.SkipKeys,
                a.ExitCode, a.Deadline, a.Operation, a.Path, a.Rows, a.Done, a.Torn, a.Error
            }),
            ExpectedOpen = result?.Fixture.Open.ToString(), result?.Coverage.WorkerOpened, result?.Opened, result?.OpenError,
            result?.Coverage.Completed, result?.Incomplete,
            SkippedKeys = job?.Attempts.LastOrDefault()?.SkipKeys,
            result?.Events,
            Cases = result?.Cases.Select(c => new { c.Case, c.VerdictText, c.Kinds, c.Answer }),
            Changes = result is null ? null : baseline.Compare(result)
        };
    }
}
