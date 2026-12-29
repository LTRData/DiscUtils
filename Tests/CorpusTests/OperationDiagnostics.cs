using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace CorpusTests;

/// <summary>One attempt's counters. A returned call need not have supplied correct or complete data.</summary>
internal sealed class OperationCounts
{
    public long Entered { get; set; }
    public long Returned { get; set; }
    public long Threw { get; set; }
    public long Skipped { get; set; }
    public long ManualFailures { get; set; }

    internal bool Valid => Returned >= 0 && Threw >= 0 && Threw <= Entered && Entered - Threw == Returned
        && Skipped >= 0 && ManualFailures >= 0;
}

/// <summary>Only these bounded details cross the worker boundary. The ordinal is the object's occurrence in the stream.</summary>
internal sealed record OperationSample(long Row, string Operation, string Path, string Reason, string? ExceptionType, string Message, bool Truncated);

internal sealed class OperationDiagnostics
{
    internal const int PayloadLimit = 32768;
    internal const int SampleLimit = 8;
    internal const string Prefix = "%2 ";

    public Dictionary<string, OperationCounts> Operations { get; init; } = [];
    public Dictionary<string, long> Decisions { get; init; } = [];
    public List<OperationSample> Samples { get; init; } = [];
    public long Omitted { get; set; }

    private static string Key(string operation) =>
        operation is "mount" or "lstat" or "open" or "read" or "readdir" or "readlink" or "seek"
            or "getxattr" or "listxattr" ? operation : "other";

    internal OperationCounts For(string operation)
    {
        var key = Key(operation);
        if (!Operations.TryGetValue(key, out var counts))
        {
            Operations.Add(key, counts = new());
        }

        return counts;
    }

    // Only fixed names at instrumentation sites, never a path or a reader-provided key.
    internal void Count(string decision) => Decisions[decision] = checked(Decisions.GetValueOrDefault(decision) + 1);

    internal void Sample(long row, string operation, string path, string reason, string message, Exception? error = null)
    {
        if (Samples.Count >= SampleLimit)
        {
            Omitted++;
            return;
        }

        // Even if every UTF-16 unit requires six JSON bytes, each example fits in 2 KiB.
        var type = error?.GetType().FullName;
        Samples.Add(new(row, Clip(operation, 24), Clip(path, 112), reason, type is null ? null : Clip(type, 64),
            Clip(message, 96), operation.Length > 24 || path.Length > 112 || type?.Length > 64 || message.Length > 96));
    }

    internal static string Clip(string value, int limit) => value.Length <= limit ? value : value[..limit];

    // The order and schema of this private protocol are fixed for a worker and its own parent.
    internal static OperationDiagnostics? Parse(string payload)
    {
        if (payload.Length > PayloadLimit)
        {
            return null;
        }

        try
        {
            var data = HalfPairs.FromJson<OperationDiagnostics>(payload);
            return data is { Operations.Count: <= 10, Decisions.Count: <= 32, Samples.Count: <= SampleLimit, Omitted: >= 0 }
                && data.Operations.All(p => Key(p.Key) == p.Key && p.Value is { Valid: true })
                && data.Decisions.All(p => p.Value >= 0 && p.Key is
                    "expectedLink" or "alreadyEntered" or "partialDirectory" or "refused" or "loop" or "memory"
                    or "unknownCapped" or "unknown" or "alternateHoles" or "exactPath" or "folderSizeSearch"
                    or "earlyEof" or "holesProbed" or "clippedHole" or "nonzeroHole" or "shortHole" or "zeroSample")
                && data.Samples.All(s => s is { Row: >= 0, Path.Length: <= 112, Operation.Length: <= 24, Reason: "skip" or "manual" or "exception", Message.Length: <= 96 }
                    && s.ExceptionType?.Length is null or <= 64)
                && data.Omitted <= long.MaxValue - data.Samples.Count
                && HalfPairs.ToJson(data) == payload ? data : null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
