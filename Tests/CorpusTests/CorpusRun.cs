using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CorpusTests;

/// <summary>
/// One run of a format's reader over its set. xunit runs the rows of a theory one after the other, so the first row starts the reading of
/// all fixtures, a few at a time, and each row waits for its own. At the end it writes the report, and the known failures when asked.
/// </summary>
/// <typeparam name="TFormat">The format.</typeparam>
public sealed class CorpusRun<TFormat> : IDisposable
    where TFormat : ICorpusFormat, new()
{
    private static readonly TFormat Format = new();

    private static readonly Lazy<CorpusSet?> LocatedSet = new(() => CorpusSet.Locate(Format.Name));

    private readonly Lazy<Dictionary<string, TaskCompletionSource<FixtureResult>>> _results;
    private readonly CancellationTokenSource _cancel = new();
    private readonly string? _baselineFile = CorpusTests.Baseline.FileOf(typeof(TFormat).Assembly);
    private readonly FileStream? _baselineLock;
    private CorpusDiagnostics? _diagnostics;
    private readonly QualificationIdentity? _identity;
    private Exception? _diagnosticError;
    private Task _reading = Task.CompletedTask;

    /// <summary>Made by xunit for the class of a format's tests.</summary>
    public CorpusRun()
    {
        if (WritesBaseline && (ComparisonOnly || Environment.GetEnvironmentVariable(CorpusSet.Variable(Format.Name) + "_REQUIRED") == "1"))
        {
            throw new InvalidOperationException("Required corpus qualification cannot write the known-failure baseline.");
        }

        _baselineLock = WritesBaseline ? Baseline.LockForWriting(_baselineFile) : null;
        Baseline = Baseline.Load(_baselineFile);
        if (ComparisonOnly)
        {
            var prefix = CorpusSet.Variable(Format.Name);
            if (Environment.GetEnvironmentVariable(prefix + "_REQUIRED") != "1" || WritesBaseline ||
                Environment.GetEnvironmentVariable("DISCUTILS_CORPUS_INPROCESS") == "1" ||
                ReportFolder is not { } folder || _baselineFile is not { } baseline ||
                Environment.GetEnvironmentVariable(prefix + "_INVENTORY") is not { Length: > 0 } inventory ||
                Environment.GetEnvironmentVariable(prefix + "_INVENTORY_SHA256") is not { Length: 64 } hash)
            {
                throw new InvalidOperationException("Report-only comparison requires an isolated, required format, a report folder, a baseline and a pinned inventory.");
            }

            if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
            {
                throw new IOException($"Comparison report folder must be fresh: {folder}");
            }

            _identity = new QualificationIdentity(Set, inventory, hash, baseline);
            _identity.Record(folder, Set, typeof(TFormat).Assembly);
        }

        _results = new(Start);
    }

    /// <summary>The set of the format. The tests are skipped where there is none.</summary>
    internal static CorpusSet Set => LocatedSet.Value ?? throw new InvalidOperationException(CorpusSet.SkipReason(Format.Name));

    /// <summary>The names of the fixtures as theory data. Empty when there is no set.</summary>
    public static IEnumerable<object[]> Fixtures => LocatedSet.Value?.Fixtures.Select(fixture => new object[] { fixture }) ?? [];

    internal Baseline Baseline { get; }

    /// <summary>Whether the known failures are written from this run, and not compared with it.</summary>
    internal static bool WritesBaseline => Environment.GetEnvironmentVariable("DISCUTILS_CORPUS_BASELINE") == "write";

    /// <summary>Collects comparison verdicts without accepting them as known failures.</summary>
    internal static bool ComparisonOnly => Environment.GetEnvironmentVariable("DISCUTILS_CORPUS_COMPARISON") == "1";

    /// <summary>Waits for what the reader did with a fixture. The first call starts the reading of all.</summary>
    public Task<FixtureResult> Result(string fixture) => _results.Value[fixture].Task;

    /// <summary>Stops the reading, and writes the report and the known failures.</summary>
    public void Dispose()
    {
        using var locked = _baselineLock;
        _cancel.Cancel();
        _reading.Wait();
        _cancel.Dispose();
        var results = _results.IsValueCreated
            ? Set.Fixtures.Select(f => _results.Value[f].Task).Where(t => t.IsCompletedSuccessfully).Select(t => t.Result).ToList()
            : [];
        bool written;
        try
        {
            written = Report(results);
        }
        catch (Exception primary)
        {
            try
            {
                WriteDiagnostics(results, false);
            }
            catch (Exception secondary)
            {
                throw new AggregateException(primary, secondary);
            }

            throw;
        }

        WriteDiagnostics(results, written);
        _identity?.Complete(ReportFolder!, Set, results);
    }

    private void WriteDiagnostics(List<FixtureResult> results, bool written)
    {
        if (_diagnosticError is not null)
        {
            throw new IOException("Could not start corpus diagnostics.", _diagnosticError);
        }

        _diagnostics?.Write(results, Baseline, written);
    }

    private static string? ReportFolder => Environment.GetEnvironmentVariable("DISCUTILS_CORPUS_REPORT") is { Length: > 0 } folder
        ? Path.Combine(folder, Format.Name, $"net{Environment.Version.ToString(2)}") : null;

    private bool Report(List<FixtureResult> results)
    {
        if (results.Count == 0)
        {
            return false;
        }

        // A narrowed run says nothing about the other fixtures; a full one drops those that are gone.
        var kept = Set.Selection.Count != 0 ? Baseline.Fixtures : Set.Fixtures;
        var after = Baseline.With(results, kept.ToHashSet(StringComparer.Ordinal));
        var folder = ReportFolder;
        if (folder is not null)
        {
            // Two frameworks can run at the same time.
            CorpusReport.Write(folder, Format, results, Baseline, after,
                fullDifferences: ComparisonOnly, narrowed: Set.Selection.Count != 0);
        }

        if (WritesBaseline)
        {
            after.Write(_baselineFile!);
        }

        return folder is not null;
    }

    private Dictionary<string, TaskCompletionSource<FixtureResult>> Start()
    {
        var results = Set.Fixtures.ToDictionary(f => f, _ => new TaskCompletionSource<FixtureResult>(TaskCreationOptions.RunContinuationsAsynchronously));
        var here = Environment.GetEnvironmentVariable("DISCUTILS_CORPUS_INPROCESS") == "1";
        var waiting = new Queue<string>(Set.Fixtures);
        if (Environment.GetEnvironmentVariable("DISCUTILS_CORPUS_DIAGNOSTICS") == "1" && ReportFolder is { } folder)
        {
            try
            {
                _diagnostics = new(folder, Set, here);
            }
            catch (Exception e)
            {
                // Preserve reader results and surface the independent report failure during cleanup.
                _diagnosticError = e;
            }
        }

        async Task ReadOnes()
        {
            while (true)
            {
                string? fixture;
                lock (waiting)
                {
                    if (_cancel.IsCancellationRequested || !waiting.TryDequeue(out fixture))
                    {
                        return;
                    }
                }

                var trace = _diagnostics?[fixture];
                try
                {
                    trace?.State = "load";
                    var loaded = Set.Load(fixture);
                    trace?.State = "waiting";
                    using var room = await Room.For(loaded, _cancel.Token).ConfigureAwait(false);
                    trace?.State = "read";
                    var answer = here
                        ? FixtureReader.ReadInProcess(Format, Set, fixture, trace)
                        : await FixtureReader.ReadAsync(Format, Set, fixture, ReaderLimits.Default, _cancel.Token, trace).ConfigureAwait(false);
                    if (trace is not null)
                    {
                        trace.Opened = answer.Opened;
                        trace.Complete = answer.IsComplete;
                        trace.State = "judge";
                    }

                    var result = Judge.Evaluate(Format, loaded, answer, trace);
                    trace?.State = "judged";
                    results[fixture].SetResult(result);
                }
                catch (Exception e)
                {
                    trace?.Fail(e, e is OperationCanceledException && _cancel.IsCancellationRequested);
                    results[fixture].SetException(e);
                }
            }
        }

        _reading = Task.WhenAll(Enumerable.Range(0, here ? 1 : Room.Parallel).Select(_ => Task.Run(ReadOnes)));
        return results;
    }
}
