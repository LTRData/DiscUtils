using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CorpusTests;

/// <summary>
/// One run of a format's reader. The first theory row starts a bounded pool for the selected fixtures.
/// Disposal settles even the queued tasks and reports every selected name.
/// </summary>
/// <typeparam name="TFormat">The format.</typeparam>
public sealed class CorpusRun<TFormat> : IDisposable
    where TFormat : ICorpusFormat, new()
{
    private static readonly TFormat Format = new();

    private static Lazy<CorpusSet?> _located = Locate();

    private readonly object _gate = new();
    private readonly CorpusSet? _set;
    private readonly CancellationTokenSource _cancel;
    private readonly Dictionary<string, FixtureExecution> _jobs = new(StringComparer.Ordinal);
    private readonly RunReport? _report;
    private readonly int _parallel;
    private Task? _reading;
    private bool _disposed;

    /// <summary>Made by xunit for the class of a format's tests.</summary>
    public CorpusRun()
        : this(_located.Value, Baseline.Load(Baseline.FileOf(typeof(TFormat).Assembly)), Room.Parallel)
    {
    }

    internal CorpusRun(CorpusSet? set, Baseline baseline, int parallel, CancellationToken cancel = default)
    {
        if (Environment.GetEnvironmentVariable("DISCUTILS_CORPUS_BASELINE") == "write")
        {
            throw new InvalidOperationException("Baseline publication disabled. Use DISCUTILS_CORPUS_REPORT for a proposal.");
        }

        _set = set;
        Baseline = baseline;
        _parallel = parallel;
        _report = set is null ? null : new(set, baseline, typeof(TFormat).Assembly, parallel);
        _cancel = CancellationTokenSource.CreateLinkedTokenSource(cancel);
    }

    private static Lazy<CorpusSet?> Locate() => new(() => CorpusSet.Locate(Format.Name));

    internal static CorpusSet Set => _located.Value ?? throw new InvalidOperationException(CorpusSet.SkipReason(Format.Name));

    /// <summary>One row per runnable fixture and an additional failing row for invalid selections, even with theory-only filters.</summary>
    public static IEnumerable<object[]> Fixtures
    {
        get
        {
            if (_located.Value is { } set)
            {
                foreach (var name in set.Fixtures)
                {
                    yield return [name];
                }

                if (set.Scope.Problems.Count != 0)
                {
                    yield return [string.Empty];
                }
            }
        }
    }

    internal bool Candidate => _set?.Candidate == true;

    internal Baseline Baseline { get; }

    /// <summary>Waits for what the reader did with a fixture. The first call starts the reading of all.</summary>
    public Task<FixtureResult> Result(string fixture)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var set = _set ?? throw new InvalidOperationException("No configured corpus.");
            _reading ??= Start(set);
            if (fixture.Length == 0)
            {
                return Task.FromException<FixtureResult>(new InvalidDataException(string.Join(Environment.NewLine, set.Scope.Problems.Take(20))));
            }

            var job = _jobs[fixture];
            job.Requested = true;
            return job.Source.Task;
        }
    }

    /// <summary>Stops outstanding work and publishes the run evidence. No baseline is promoted here.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        try
        {
            _cancel.Cancel();
            _reading?.GetAwaiter().GetResult();
            if (_report is not null)
            {
                _report.Finish(Format, _jobs, Baseline);
            }
        }
        finally
        {
            _cancel.Dispose();
            var located = _located;
            if (located.IsValueCreated && ReferenceEquals(located.Value, _set))
            {
                Interlocked.CompareExchange(ref _located, Locate(), located);
            }
        }
    }

    private async Task Start(CorpusSet set)
    {
        var waiting = new Queue<FixtureExecution>();
        foreach (var name in set.Fixtures)
        {
            var job = new FixtureExecution(name) { Diagnostics = set.Diagnostics ? new() : null };
            _jobs.Add(name, job);
            waiting.Enqueue(job);
        }

        async Task ReadOnes()
        {
            while (true)
            {
                FixtureExecution? job;
                lock (waiting)
                {
                    if (_cancel.IsCancellationRequested || !waiting.TryDequeue(out job))
                    {
                        return;
                    }
                }

                job.State = "running";
                var phase = "parent-setup";
                try
                {
                    var loaded = set.Load(job.Name);
                    using var room = await Room.For(loaded, _cancel.Token).ConfigureAwait(false);
                    phase = "worker";
                    var answer = set.InProcess
                        ? FixtureReader.ReadHere(Format, set, job.Name, job.Diagnostics)
                        : await FixtureReader.Read(Format, set, job.Name, ReaderLimits.Default, _cancel.Token, job.Diagnostics).ConfigureAwait(false);
                    job.Attempts = answer.History;
                    job.InProcessFailures = answer.InProcessFailures;
                    phase = "judge";
                    var result = Judge.Evaluate(Format, loaded, answer, job.Diagnostics);
                    job.State = "judged";
                    job.Source.SetResult(result);
                }
                catch (Exception e)
                {
                    job.Error = FailureEvidence.Bound(e.ToString());
                    job.Fault = e.Data[nameof(FailureEvidence)] as FailureEvidence ?? FailureEvidence.From(e, phase, "fixture", job.Name);
                    if (e.Data[nameof(FailureLog)] is FailureLog failures)
                    {
                        job.InProcessFailures = failures;
                    }

                    if (e.Data[nameof(WorkerAttempt)] is IReadOnlyList<WorkerAttempt> history)
                    {
                        job.Attempts = history;
                    }

                    if (e is OperationCanceledException && _cancel.IsCancellationRequested)
                    {
                        job.State = "cancelled";
                        job.Source.SetCanceled(_cancel.Token);
                    }
                    else
                    {
                        job.State = "faulted";
                        job.Source.SetException(e);
                    }
                }
            }
        }

        try
        {
            var count = set.InProcess ? 1 : Math.Min(_parallel, waiting.Count);
            await Task.WhenAll(Enumerable.Range(0, count).Select(_ => Task.Run(ReadOnes))).ConfigureAwait(false);
        }
        finally
        {
            foreach (var job in waiting)
            {
                job.State = "cancelled-before-start";
                job.Source.SetCanceled(_cancel.Token);
            }
        }
    }
}

internal sealed class FixtureExecution(string name)
{
    internal string Name { get; } = name;
    internal TaskCompletionSource<FixtureResult> Source { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool Requested { get; set; }
    internal string State { get; set; } = "scheduled";
    internal FixtureDiagnostics? Diagnostics { get; init; }
    internal string? Error { get; set; }
    internal FailureEvidence? Fault { get; set; }
    internal FailureLog? InProcessFailures { get; set; }
    internal IReadOnlyList<WorkerAttempt> Attempts { get; set; } = [];
    internal FixtureResult? Result => Source.Task.IsCompletedSuccessfully ? Source.Task.Result : null;
}
