using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace CorpusTests;

/// <summary>What a reader gave of a fixture.</summary>
/// <param name="Opened">Whether the reader opened the volume.</param>
/// <param name="OpenError">Why it did not.</param>
/// <param name="Lines">The volume's line, then the objects.</param>
/// <param name="Events">What went wrong beside the errors of objects.</param>
/// <param name="IsComplete">False when the reading ended before the last object.</param>
/// <param name="Attempts">How many child processes it took.</param>
internal sealed record Answer(bool Opened, string? OpenError, IReadOnlyList<JsonObject> Lines, IReadOnlyList<ReadEvent> Events, bool IsComplete, int Attempts)
{
    internal FailureLog InProcessFailures { get; init; } = new();
    internal IReadOnlyList<WorkerAttempt> History { get; init; } = [];
}

internal enum WorkerStop
{
    Launch,
    StartTimeout,
    Idle,
    Budget,
    Cancelled,
    Protocol,
    WorkerFailure,
    Infrastructure,
    UnknownExit,
    Crash,
    Memory,
    Completed
}

/// <summary>One attempt's termination evidence, without retaining its listing on retry.</summary>
internal sealed class WorkerAttempt(int skipKeys)
{
    internal FailureLog Failures { get; set; } = new();
    internal FailureEvidence? Fault { get; set; }
    internal AttemptDiagnostics? Diagnostics { get; init; }
    internal int SkipKeys { get; } = skipKeys;
    internal bool Final { get; set; } = true;
    internal WorkerStop Stop { get; set; }
    internal int? ExitCode { get; set; }
    internal bool Deadline { get; set; }
    internal string? Operation { get; set; }
    internal string? Path { get; set; }
    internal int Rows { get; set; }
    internal bool Done { get; set; }
    internal bool Torn { get; set; }
    internal string Error { get; set; } = string.Empty;
}

/// <summary>The limits of a reader.</summary>
/// <param name="Idle">How long it may go without getting on. Reading content counts per MiB, and listing a folder per name.</param>
/// <param name="Budget">How long all attempts at a fixture may read. An attempt begins with the first line of its child.</param>
/// <param name="Start">How long a child may take to its first line, which it writes when it has read the listing.</param>
/// <param name="HeapBytes">The size of the managed heap.</param>
internal sealed record ReaderLimits(TimeSpan Idle, TimeSpan Budget, TimeSpan Start, long HeapBytes)
{
    /// <summary>A larger listing has more time: a second for this many bytes.</summary>
    private const double BytesPerSecond = 20_000_000;

    /// <summary>A larger listing has more heap, for the listing itself and for a reader's names of as many objects.</summary>
    private const int HeapPerListingByte = 4;

    public static readonly ReaderLimits Default = new(TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(1), 2L << 30);

    /// <summary>These limits for a fixture with a listing of this size.</summary>
    public ReaderLimits For(long listingBytes)
    {
        var more = TimeSpan.FromSeconds(listingBytes / BytesPerSecond);
        return this with { Budget = Budget + more, Start = Start + more, HeapBytes = HeapBytes + HeapPerListingByte * listingBytes };
    }
}

/// <summary>Has a fixture read by child processes (<see cref="CorpusWorker" />).</summary>
/// <remarks>
/// LibraryTests' ChildProcessRunner is not used: it gives the output when the child has ended. Here it is read as it comes, for the time
/// limit and because it can be very large, the child is told on its standard input what to leave out, and a run can be cancelled.
/// </remarks>
internal static class FixtureReader
{
    private const int MaxAttempts = 3;

    private const int ErrorTextKept = 4000;

    /// <summary>
    /// Reads a fixture. When the child hangs or dies, another one leaves out the operation that did it, and reads the rest, while there is time.
    /// </summary>
    public static async Task<Answer> Read(ICorpusFormat format, CorpusSet set, string fixture, ReaderLimits limits, CancellationToken cancel, FixtureDiagnostics? diagnostics = null)
    {
        limits = limits.For(set.Load(fixture).ListingBytes);
        if (diagnostics is not null)
        {
            diagnostics.Limits = limits;
        }

        var ends = new List<ReadEvent>();
        var attempts = new List<WorkerAttempt>();
        var clock = new Stopwatch();
        for (var number = 1; ; number++)
        {
            var attempt = new WorkerAttempt(ends.DistinctBy(e => (e.Operation, e.Path)).Count())
            {
                Diagnostics = diagnostics is null ? null : new()
            };
            attempts.Add(attempt);
            var output = new WorkerOutput(attempt.Diagnostics);
            var start = diagnostics is null ? 0 : Stopwatch.GetTimestamp();
            try
            {
                var end = await RunChild(StartInfo(format, set, fixture, limits), output, attempt, ends, limits, clock, cancel).ConfigureAwait(false);
                if (end is null)
                {
                    return ToAnswer(output, ends, true, attempts);
                }

                ends.Add(end);
                if (end.Operation == Observation.Mount || end.Kind == Judge.Timeout || number == MaxAttempts)
                {
                    return ToAnswer(output, ends, false, attempts);
                }

                if (clock.Elapsed >= limits.Budget)
                {
                    ends.Add(new(Judge.Timeout, end.Operation, end.Path, "no reading budget left for a retry"));
                    return ToAnswer(output, ends, false, attempts);
                }

                attempt.Final = false;
            }
            catch (Exception e)
            {
                if (e is OperationCanceledException)
                {
                    attempt.Stop = WorkerStop.Cancelled;
                    e.Data[nameof(WorkerAttempt)] = attempts;
                    throw;
                }

                var failure = new InvalidOperationException($"{fixture}: worker {number} {attempt.Stop} (exit code {attempt.ExitCode}). {e.Message}\n{attempt.Error}", e);
                failure.Data[nameof(WorkerAttempt)] = attempts;

                throw failure;
            }
            finally
            {
                if (diagnostics is not null && attempt.Diagnostics is { } detail)
                {
                    detail.ElapsedMilliseconds = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    detail.Finish(output.Done, diagnostics);
                }
            }
        }
    }

    /// <summary>Reads a fixture in this process, for a debugger. A hang hangs, and a crash ends the test run.</summary>
    public static Answer ReadHere(ICorpusFormat format, CorpusSet set, string fixture, FixtureDiagnostics? diagnostics = null)
    {
        if (diagnostics is null)
        {
            return ReadDirect(format, set, fixture, new(), false);
        }

        var start = Stopwatch.GetTimestamp();
        var detail = diagnostics.DebugPass = new();
        var output = new WorkerOutput(detail);
        try
        {
            return ReadDirect(format, set, fixture, output, true);
        }
        finally
        {
            detail.ElapsedMilliseconds = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            detail.Finish(output.Done, diagnostics);
        }
    }

    private static Answer ReadDirect(ICorpusFormat format, CorpusSet set, string fixture, WorkerOutput output, bool diagnostics)
    {
        using var writer = new StringWriter();
        CorpusWorker.Read(format, set.Load(fixture), [], writer, diagnostics: diagnostics);
        using var reader = new StringReader(writer.ToString());
        while (reader.ReadLine() is { } line)
        {
            output.Take(line);
        }

        return ToAnswer(output, [], output.Done, []) with { InProcessFailures = output.Failures };
    }

    private static Answer ToAnswer(WorkerOutput output, IReadOnlyList<ReadEvent> ends, bool isComplete, IReadOnlyList<WorkerAttempt> attempts)
    {
        var events = ends.Concat(output.Events).ToList();
        var refusal = events.FirstOrDefault(e => e.Operation == Observation.Mount);
        return new(refusal is null, refusal?.What, output.Lines, [.. events.Where(e => e.Kind != "refused")], isComplete, Math.Max(1, attempts.Count))
        {
            History = attempts
        };
    }

    private static async Task<ReadEvent?> RunChild(ProcessStartInfo info, WorkerOutput output, WorkerAttempt attempt,
        IReadOnlyList<ReadEvent> skip, ReaderLimits limits, Stopwatch clock, CancellationToken cancel)
    {
        using var process = new Process { StartInfo = info };
        using var deadline = new CancellationTokenSource();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel, deadline.Token);
        using var drain = new CancellationTokenSource();
        cancel.ThrowIfCancellationRequested();
        if (limits.Start < TimeSpan.Zero || limits.Start.TotalMilliseconds > uint.MaxValue - 1)
        {
            throw new ArgumentOutOfRangeException(nameof(limits));
        }

        process.Start();
        attempt.Stop = WorkerStop.Infrastructure;

        // The first valid marker owns the transition. A marker drained after the start deadline cannot reclassify it.
        var started = false;
        deadline.CancelAfter(limits.Start);
        var reading = ReadOutput(process.StandardOutput, output, drain.Token, () =>
        {
            if (deadline.IsCancellationRequested)
            {
                return;
            }

            started = true;
            clock.Start();
            deadline.CancelAfter(Later(limits.Budget - clock.Elapsed));
        });
        var errors = ReadErrors(process.StandardError, attempt, drain.Token);
        var writing = WriteOrder(process, new(limits.Idle, limits.Budget + TimeSpan.FromSeconds(30), skip) { Diagnostics = attempt.Diagnostics is not null }, stop.Token);
        var exit = process.WaitForExitAsync();
        Task[] tasks = [reading, errors, writing, exit];
        try
        {
            // A parser failure can leave the child blocked writing to a full pipe. Never wait for exit first.
            await foreach (var finished in Task.WhenEach(tasks).WithCancellation(stop.Token).ConfigureAwait(false))
            {
                await finished.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Resolve the deadline and caller cancellation after reaping and draining.
        }
        finally
        {
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            attempt.Deadline = deadline.IsCancellationRequested;
            stop.Cancel();
            drain.CancelAfter(TimeSpan.FromSeconds(2));
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                    // The worker exited while cancellation was being delivered.
                }
            }

            await Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            clock.Stop();
            attempt.ExitCode = process.HasExited ? process.ExitCode : null;
            attempt.Operation = output.Operation;
            attempt.Path = output.Path;
            attempt.Failures = output.Failures;
            attempt.Fault = output.Fault;
            attempt.Rows = output.Lines.Count;
            attempt.Done = output.Done;
            attempt.Torn = output.Torn;
            attempt.Stop = (cancel.IsCancellationRequested, reading.IsFaulted, attempt.Deadline, started) switch
            {
                (true, _, _, _) => WorkerStop.Cancelled,
                (_, true, _, _) => WorkerStop.Protocol,
                (_, _, true, false) => WorkerStop.StartTimeout,
                (_, _, true, true) => WorkerStop.Budget,
                _ => WorkerStop.Infrastructure
            };
        }

        cancel.ThrowIfCancellationRequested();
        if (reading.IsFaulted)
        {
            await reading.ConfigureAwait(false);
        }

        var code = process.ExitCode;
        if (attempt.Stop == WorkerStop.StartTimeout)
        {
            throw new InvalidOperationException("The child did not reach its first marker.");
        }

        if (!attempt.Deadline)
        {
            if (code == CorpusWorker.Failed)
            {
                attempt.Stop = WorkerStop.WorkerFailure;
                throw new InvalidOperationException("The worker reported a failure.");
            }

            if (output.Fault is not null)
            {
                attempt.Stop = WorkerStop.Protocol;
                throw new InvalidOperationException("Worker fault without failure exit.");
            }

            if (output.Done && code == 0)
            {
                attempt.Stop = output.Events.Any(e => e.Kind == "memory") ? WorkerStop.Memory : WorkerStop.Completed;
                return null;
            }

            if (output.Done || code == 0 || output.Operation is null)
            {
                attempt.Stop = code != 0 && output.Operation is null ? WorkerStop.UnknownExit : WorkerStop.Protocol;
                throw new InvalidOperationException("Inconsistent worker exit and completion records.");
            }
        }

        var (reason, kind, what) = attempt.Deadline || code == CorpusWorker.TimedOut
            ? (WorkerStop.Budget, Judge.Timeout, string.Create(CultureInfo.InvariantCulture, $"still reading after {limits.Budget.TotalSeconds:0} s"))
            : code == CorpusWorker.Hung
            ? (WorkerStop.Idle, "hang", string.Create(CultureInfo.InvariantCulture, $"did not get on for {limits.Idle.TotalSeconds:0} s"))
            : (WorkerStop.Crash, "crash", $"the process died with exit code 0x{code:X8}. {attempt.Error.Split('\n')[0].Trim()}");
        attempt.Stop = reason;
        if (output.Operation is null || output.Path is null)
        {
            throw new InvalidOperationException("No operation to attribute the termination to.");
        }

        return new(kind, output.Operation, output.Path, what);
    }

    private static TimeSpan Later(TimeSpan time) => time > TimeSpan.Zero ? time : TimeSpan.Zero;

    private static async Task WriteOrder(Process process, WorkerOrder order, CancellationToken cancel)
    {
        var input = process.StandardInput.BaseStream;
        await input.WriteAsync(Encoding.UTF8.GetBytes(HalfPairs.ToJson(order)), cancel).ConfigureAwait(false);
        input.Close();
    }

    private static async Task ReadOutput(StreamReader reader, WorkerOutput output, CancellationToken cancel, Action started)
    {
        while (await reader.ReadLineAsync(cancel).ConfigureAwait(false) is { } line)
        {
            var first = !output.Started;
            output.Take(line);
            if (first && output.Started)
            {
                started();
            }
        }
    }

    // Drain even a stack trace without line breaks without retaining the whole line.
    private static async Task ReadErrors(StreamReader reader, WorkerAttempt attempt, CancellationToken cancel)
    {
        var buffer = new char[ErrorTextKept];
        while (await reader.ReadAsync(buffer.AsMemory(), cancel).ConfigureAwait(false) is > 0 and var count)
        {
            if (attempt.Error.Length < ErrorTextKept)
            {
                attempt.Error += new string(buffer, 0, Math.Min(ErrorTextKept - attempt.Error.Length, count));
            }
        }
    }

    private static ProcessStartInfo StartInfo(ICorpusFormat format, CorpusSet set, string fixture, ReaderLimits limits)
    {
        var info = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false, true),
        };

        // The host is found as LibraryTests' ChildProcessRunner finds it.
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (string.IsNullOrEmpty(host) || !File.Exists(host))
        {
            host = Path.GetFileNameWithoutExtension(Environment.ProcessPath) is { } name && name.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                ? Environment.ProcessPath!
                : "dotnet";
        }

        if (OperatingSystem.IsWindows())
        {
            info.FileName = host;
        }
        else
        {
            // The shell turns core files off, and becomes the host.
            info.FileName = "/bin/sh";
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("ulimit -c 0 && exec \"$0\" \"$@\"");
            info.ArgumentList.Add(host);
        }

        foreach (var argument in new[] { "exec", format.GetType().Assembly.Location, CorpusWorker.Switch, format.Name, fixture })
        {
            info.ArgumentList.Add(argument);
        }

        info.Environment["DOTNET_DbgEnableMiniDump"] = "0";
        info.Environment["DOTNET_GCHeapHardLimit"] = $"0x{limits.HeapBytes:X}";
        info.Environment.Remove("DOTNET_STARTUP_HOOKS");
        info.Environment[CorpusSet.Variable(format.Name)] = set.ManifestFolder;
        info.Environment[CorpusSet.Variable(format.Name) + "_IMAGES"] = set.ImagesFolder;
        return info;
    }
}
