using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;

namespace CorpusTests;

/// <summary>Categories describe the available evidence. Even a data exception does not identify a particular integrity check.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FailureKind>))]
internal enum FailureKind
{
    Explicit = 1,
    Unattributed,
    Io,
    Data,
    Unsupported,
    Programming,
    Interrupted,
    Resource,
    Dependency,
    Backing,
    Infrastructure
}

/// <summary>One example. Keep the outer type as well as a more informative nested cause.</summary>
internal sealed record FailureEvidence(string Phase, string Operation, string Path, FailureKind Kind, string Type, string Cause, string Message)
{
    internal const int MessageLimit = 512;

    internal static string Bound(string text) => text.Length <= MessageLimit ? text : text[..MessageLimit];

    internal static FailureEvidence From(Exception error, string phase, string operation, string path)
    {
        // The enum orders causes by diagnostic priority. A wrapper must not turn a programming error into ordinary I/O. Bound even aggregate trees.
        var remaining = 32;
        var cause = error;
        var kind = Classify(error);
        Visit(error);
        if (remaining < 0 || phase == "projection" && kind < FailureKind.Programming)
        {
            kind = FailureKind.Infrastructure;
        }

        return new(phase, operation, path, kind, Name(error), Name(cause), Bound(cause.Message));

        void Visit(Exception current)
        {
            if (--remaining < 0)
            {
                return;
            }

            var category = Classify(current);
            if (category >= kind)
            {
                kind = category;
                cause = current;
            }

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    Visit(inner);
                    if (remaining < 0)
                    {
                        break;
                    }
                }
            }
            else if (current.InnerException is { } inner)
            {
                Visit(inner);
            }
        }
    }

    private static string Name(Exception error) => error.GetType().FullName ?? error.GetType().Name;

    private static FailureKind Classify(Exception error) => error switch
    {
        OutOfMemoryException or InsufficientExecutionStackException => FailureKind.Resource,
        OperationCanceledException => FailureKind.Interrupted,
        DllNotFoundException or TypeLoadException or MissingMemberException or FileLoadException
            or BadImageFormatException or EntryPointNotFoundException => FailureKind.Dependency,
        NullReferenceException or IndexOutOfRangeException or InvalidCastException or ObjectDisposedException
            or AccessViolationException or DivideByZeroException => FailureKind.Programming,
        NotSupportedException or NotImplementedException => FailureKind.Unsupported,
        InvalidDataException => FailureKind.Data,
        IOException => FailureKind.Io,
        _ => FailureKind.Unattributed
    };
}

/// <summary>Bound examples separately by category so that ordinary errors cannot crowd out invalid evidence.</summary>
internal sealed class FailureLog
{
    private const int Limit = 3;

    internal Dictionary<FailureKind, int> Counts { get; } = [];
    internal List<FailureEvidence> Examples { get; } = [];
    internal bool Invalid { get; private set; }

    internal static void Validate(FailureEvidence item)
    {
        if (item is not { Phase.Length: > 0, Operation.Length: > 0, Path: not null, Type: not null, Cause: not null, Message.Length: <= FailureEvidence.MessageLimit }
            || !Enum.IsDefined(item.Kind))
        {
            throw new InvalidDataException("Malformed failure evidence.");
        }
    }

    internal bool Add(FailureEvidence item)
    {
        Validate(item);
        Invalid |= item.Kind is FailureKind.Programming or FailureKind.Interrupted or FailureKind.Resource
            or FailureKind.Dependency or FailureKind.Backing or FailureKind.Infrastructure;
        var count = Counts.GetValueOrDefault(item.Kind);
        Counts[item.Kind] = checked(count + 1);
        if (count >= Limit)
        {
            return false;
        }

        Examples.Add(item);
        return true;
    }

    internal void Reconcile(Dictionary<FailureKind, int> counts)
    {
        if (counts is null || Counts.Count != counts.Count)
        {
            throw new InvalidDataException("Inconsistent failure categories.");
        }

        foreach (var (kind, total) in counts)
        {
            if (total <= 0 || Counts.GetValueOrDefault(kind) != Math.Min(total, Limit))
            {
                throw new InvalidDataException("Inconsistent failure count.");
            }

            Counts[kind] = total;
        }
    }
}
