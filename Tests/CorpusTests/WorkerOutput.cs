using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CorpusTests;

/// <summary>Validates one worker's records in arrival order. Only complete records contribute observations.</summary>
internal sealed class WorkerOutput(AttemptDiagnostics? diagnostics = null)
{
    internal FailureLog Failures { get; } = new();
    internal FailureEvidence? Fault { get; private set; }
    private bool _counted;
    private bool _refused;
    private string? _marker;
    private int _separator;
    private string? _decodedPath;

    internal List<JsonObject> Lines { get; } = [];
    internal List<ReadEvent> Events { get; } = [];
    internal bool Started => _marker is not null;
    internal string? Operation => _marker?[2.._separator];
    internal string? Path => _decodedPath ?? _marker?[(_separator + 2)..^2];
    internal bool Done { get; private set; }
    internal bool Torn { get; private set; }

    internal void Take(string line)
    {
        if (Done || Torn || Fault is not null || line.Length == 0)
        {
            throw new InvalidDataException("Unexpected output after the last worker record or an empty line.");
        }

        // Without the tab a dying worker may have written just a prefix. It cannot resume or claim success.
        if (!line.EndsWith('\t'))
        {
            Torn = true;
            return;
        }

        if (diagnostics is not null)
        {
            if (line.StartsWith(OperationDiagnostics.Prefix, StringComparison.Ordinal))
            {
                if (_counted)
                {
                    diagnostics.Invalidate();
                }
                else
                {
                    diagnostics.Receive(line, Lines.Count);
                }

                return;
            }

            if (diagnostics.Totals is not null && !line.StartsWith("# failures ", StringComparison.Ordinal)
                && line != Observation.Done + "\t" && !line.StartsWith("# fault ", StringComparison.Ordinal))
            {
                diagnostics.Invalidate();
            }
        }

        if (line.StartsWith("# fault ", StringComparison.Ordinal))
        {
            Fault = HalfPairs.FromJson<FailureEvidence>(line.AsSpan(8)) ?? throw new InvalidDataException("Missing worker fault.");
            FailureLog.Validate(Fault);
        }
        else if (_counted && line != Observation.Done + "\t")
        {
            throw new InvalidDataException("Unexpected record after failure counts.");
        }
        else if (!Started)
        {
            if (line != "@ mount \"volume\"\t")
            {
                throw new InvalidDataException("Expected the initial mount marker.");
            }

            if (diagnostics is not null)
            {
                diagnostics.Starts++;
            }

            _marker = line;
            _separator = 2 + Observation.Mount.Length;
        }
        else if (line == Observation.Done + "\t" && Lines.Count > 0)
        {
            if (!_counted && Failures.Examples.Count != 0)
            {
                throw new InvalidDataException("Missing failure counts.");
            }

            Done = true;
        }
        else if (!_refused && line.StartsWith("? ", StringComparison.Ordinal))
        {
            if (!Failures.Add(HalfPairs.FromJson<FailureEvidence>(line.AsSpan(2))))
            {
                throw new InvalidDataException("Too many failure examples.");
            }
        }
        else if (line.StartsWith("# failures ", StringComparison.Ordinal) && Lines.Count > 0)
        {
            Failures.Reconcile(HalfPairs.FromJson<Dictionary<FailureKind, int>>(line.AsSpan(11)));
            _counted = true;
        }
        else if (line[0] == '{' && (!_refused || Lines.Count == 0))
        {
            var row = JsonNode.Parse(line)!.AsObject();
            if (Lines.Count == 0 ? row.Count != 1 || row["volume"] is not JsonObject
                : row["path"]?.GetValueKind() != JsonValueKind.String || row.ContainsKey("volume"))
            {
                throw new InvalidDataException("Invalid volume or object record.");
            }

            Lines.Add(row);
        }
        else if (!_refused && line.StartsWith("@ ", StringComparison.Ordinal) && line.IndexOf(' ', 2) is > 2 and var space)
        {
            // Validate every marker, but materialize ordinary paths only when the operation is needed.
            var operation = line.AsSpan(2, space - 2);
            var path = line.AsSpan((space + 1)..^1);
            if (operation.SequenceEqual(Observation.Mount) || operation.IndexOfAnyInRange('\0', ' ') >= 0
                || path.Length < 2 || path[0] != '"' || path[^1] != '"')
            {
                throw new InvalidDataException("Invalid operation marker.");
            }

            var text = path[1..^1];
            // Escapes (including half pairs), interior quotes and control characters require the JSON parser.
            _decodedPath = text.IndexOfAny('"', '\\') >= 0 || text.IndexOfAnyInRange('\0', '\u001f') >= 0
                ? HalfPairs.FromJson<string>(path)
                : null;
            if (diagnostics is not null)
            {
                diagnostics.Starts++;
            }

            _marker = line;
            _separator = space;
        }
        else if (!_refused && line.StartsWith("! ", StringComparison.Ordinal))
        {
            var item = HalfPairs.FromJson<ReadEvent>(line.AsSpan(2));
            if (item is not { Kind: "refused" or "memory" or "loop", Operation.Length: > 0, Path: not null, What: not null }
                || item.Kind == "refused" && item.Operation != Observation.Mount
                || item.Kind == "loop" && item.Operation != "readdir"
                || item.Operation == Observation.Mount && (item.Kind == "loop" || Operation != Observation.Mount
                    || item.Path != Observation.VolumePath || Lines.Count != 0 || Events.Count != 0))
            {
                throw new InvalidDataException("Invalid worker event.");
            }

            _refused = item.Operation == Observation.Mount;
            Events.Add(item);
        }
        else
        {
            throw new InvalidDataException("Unexpected worker record.");
        }
    }
}
