using System;
using System.Collections.Generic;
using System.Linq;

namespace CorpusTests;

/// <summary>Optional detail for one pass. The mandatory transcript alone decides completion and retry.</summary>
internal sealed class AttemptDiagnostics
{
    public long Starts { get; set; }
    public long ElapsedMilliseconds { get; set; }
    public string Summary { get; private set; } = "unavailable";
    public OperationDiagnostics? Totals { get; private set; }

    internal void Invalidate()
    {
        Summary = "invalid";
        Totals = null;
    }

    internal void Receive(string line, int rows)
    {
        // The first marker is always synthetic for direct adapters. TryOpen may be called zero or more times.
        if (Summary != "unavailable" || rows == 0 || line.Length > OperationDiagnostics.PayloadLimit + OperationDiagnostics.Prefix.Length + 1
            || OperationDiagnostics.Parse(line[OperationDiagnostics.Prefix.Length..^1]) is not { } totals
            || totals.Operations.Where(p => p.Key != Observation.Mount).Sum(p => (decimal)p.Value.Entered) != Starts - 1
            || totals.Samples.Any(sample => sample.Row >= rows))
        {
            Invalidate();
            return;
        }

        Totals = totals;
        Summary = "received";
    }

    internal void Finish(bool done, FixtureDiagnostics owner)
    {
        if (Summary == "unavailable" && done)
        {
            Summary = "missing";
        }

        if (Totals is { } totals)
        {
            var keep = Math.Min(owner.Remaining, totals.Samples.Count);
            var excess = totals.Samples.Count - keep;
            totals.Omitted += excess;
            totals.Samples.RemoveRange(keep, excess);
            owner.Remaining -= keep;
        }
    }
}

/// <summary>Written by one fixture task. The debugger pass has no worker exit or retry history.</summary>
internal sealed class FixtureDiagnostics
{
    internal int Remaining { get; set; } = OperationDiagnostics.SampleLimit;
    internal AttemptDiagnostics? DebugPass { get; set; }
    internal ReaderLimits? Limits { get; set; }
    internal Dictionary<string, CaseCoverage> Coverage { get; } = new(StringComparer.Ordinal);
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
}

internal sealed record CaseCoverage(bool Refusal, bool HiddenOnly, bool Unread, bool Blocked, bool Interrupted);
