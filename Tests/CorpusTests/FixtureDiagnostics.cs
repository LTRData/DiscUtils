using System;
using System.Collections.Generic;
using System.Linq;

namespace CorpusTests;

/// <summary>Evidence for a single child or debugger pass. No references to the observed listing survive the pass.</summary>
internal sealed class AttemptDiagnostics
{
    public int? ExitCode { get; set; }
    public bool TimedOut { get; set; }
    public long Starts { get; set; }
    public int Rows { get; set; }
    public bool Done { get; set; }
    public string Stop { get; set; } = "interrupted";
    public string? LastMarker { get; private set; }
    public bool MarkerTruncated { get; private set; }
    // Each restart suppresses the terminating operation/path of every earlier attempt.
    public int SkipKeys { get; init; }
    public string? EndOperation { get; private set; }
    public string? EndPath { get; private set; }
    public bool EndTruncated { get; private set; }

    internal void End(ReadEvent end)
    {
        Stop = end.Kind;
        EndOperation = OperationDiagnostics.Clip(end.Operation, 24);
        EndPath = OperationDiagnostics.Clip(end.Path, 160);
        EndTruncated = end.Operation.Length > EndOperation.Length || end.Path.Length > EndPath.Length;
    }

    public Dictionary<string, int> Events { get; } = [];
    public string Summary { get; private set; } = "absent";
    public OperationDiagnostics? Totals { get; private set; }

    internal void TakeSummary(string line)
    {
        if (Summary != "absent" || Done || !line.StartsWith(OperationDiagnostics.Prefix, StringComparison.Ordinal))
        {
            Summary = "invalid";
            Totals = null;
            return;
        }

        Totals = OperationDiagnostics.Parse(line[OperationDiagnostics.Prefix.Length..]);
        Summary = Totals is null ? "invalid" : "received";
    }

    internal void Finish(string? marker, int remaining)
    {
        if (marker is not null)
        {
            LastMarker = OperationDiagnostics.Clip(marker, 256);
            MarkerTruncated = marker.Length > LastMarker.Length;
        }

        if (Totals is not { } totals)
        {
            return;
        }

        if (totals.Operations.Values.Sum(c => (decimal)c.Entered) != Starts || totals.Omitted > long.MaxValue - totals.Samples.Count)
        {
            Summary = "invalid";
            Totals = null;
            return;
        }

        if (totals.Samples.Count > remaining)
        {
            totals.Omitted += totals.Samples.Count - remaining;
            totals.Samples.RemoveRange(remaining, totals.Samples.Count - remaining);
        }
    }
}

/// <summary>Written by one fixture task. Only the report reads this after all tasks have stopped.</summary>
internal sealed class FixtureDiagnostics
{
    public string State { get; set; } = "queued";
    public string? FailureStage { get; private set; }
    public string? ExceptionType { get; private set; }
    public string? Message { get; private set; }
    public bool MessageTruncated { get; private set; }
    public ReaderLimits? Limits { get; set; }
    public string? StopReason { get; set; }
    public bool? Opened { get; set; }
    public bool? Complete { get; set; }
    public bool? EffectiveOpen { get; set; }
    public IReadOnlyList<Gap>? Gaps { get; set; }
    public int? HiddenPaths { get; set; }
    public int? UnseenCases { get; set; }
    public int? VisibleRows { get; set; }
    public int? ReferenceRows { get; set; }
    public int? ReferenceLimitRows { get; set; }
    public int? HiddenActualRows { get; set; }
    public int? BlockedPaths { get; set; }
    public int? DistinctPaths { get; set; }
    public int? UnreadPaths { get; set; }
    public int? EndedPaths { get; set; }
    public int? SuppressedDifferences { get; set; }
    internal List<AttemptDiagnostics> Attempts { get; } = [];
    internal Dictionary<string, CaseCoverage> Coverage { get; } = [];

    internal AttemptDiagnostics Begin(int skips)
    {
        var attempt = new AttemptDiagnostics { SkipKeys = skips };
        Attempts.Add(attempt);
        return attempt;
    }

    internal void Finish(AttemptDiagnostics attempt, string? marker) =>
        attempt.Finish(marker, OperationDiagnostics.SampleLimit - Attempts.Where(a => a != attempt).Sum(a => a.Totals?.Samples.Count ?? 0));

    internal void Fail(Exception error, bool cancelled)
    {
        FailureStage = State;
        State = cancelled ? "cancelled" : "faulted";
        ExceptionType = error.GetType().FullName;
        var message = error.Message;
        Message = OperationDiagnostics.Clip(message, 256);
        MessageTruncated = Message.Length != message.Length;
    }
}

internal sealed record CaseCoverage(bool Refusal, bool HiddenOnly, bool Unread, bool Blocked, bool Interrupted);
