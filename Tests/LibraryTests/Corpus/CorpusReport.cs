using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LibraryTests.Corpus;

/// <summary>
/// Streams evidence as the comparison progresses. Only the comparison thread writes here.
/// A final result row distinguishes a completed comparison from an interrupted one.
/// </summary>
internal sealed class CorpusReport(TextWriter output)
{
    internal sealed class Coverage
    {
        internal int Available;
        internal int Attempted;
        internal int Compared;
        internal int Matched;
    }

    private readonly Dictionary<string, Coverage> _fields = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _differences = new(StringComparer.Ordinal);
    private readonly List<string> _examples = [];
    private readonly List<string> _verified = [];
    private readonly HashSet<string> _unsupported = new(StringComparer.Ordinal);

    internal int Count { get; private set; }
    internal int Entries { get; set; }
    internal int Blocked { get; set; }

    internal Coverage Field(string name)
    {
        if (!_fields.TryGetValue(name, out var field))
        {
            _fields.Add(name, field = new Coverage());
        }

        return field;
    }

    internal void Unsupported(string name)
    {
        if (_unsupported.Add(name))
        {
            Note("unsupported", "/", name);
        }
    }

    internal void Note(string kind, string path, string detail, string status = "observation")
    {
        static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\0", "\\0").Replace("\t", "\\t").Replace("\n", "\\n").Replace("\r", "\\r");

        output.WriteLine($"{kind}\t{Escape(path)}\t{Escape(detail)}\t{status}");
    }

    internal void Fail(string kind, string path, string detail)
    {
        Count++;
        _differences.TryGetValue(kind, out var previous);
        _differences[kind] = previous + 1;
        if (previous < 5)
        {
            _examples.Add($"{kind} {path} {detail}");
        }

        Note(kind, path, detail, "failure");
    }

    internal bool CompareAttempt(string name, string path, bool equal, string detail, string? kind = null)
    {
        Field(name).Attempted++;
        return Compare(name, path, equal, detail, kind);
    }

    internal bool Compare(string name, string path, bool equal, string detail, string? kind = null)
    {
        var field = Field(name);
        field.Compared++;
        if (equal)
        {
            field.Matched++;
            // Reference error keys can contain literal commas. Keep them out of the token list.
            if (name.IndexOf(',') >= 0)
            {
                Note("verified-field", path, name);
            }
            else
            {
                _verified.Add(name);
            }
        }
        else
        {
            Fail(kind ?? name, path, detail);
        }

        return equal;
    }

    internal void FinishEntry(string path)
    {
        if (_verified.Count > 0)
        {
            Note("verified", path, string.Join(",", _verified));
            _verified.Clear();
        }
    }

    internal void Finish()
    {
        foreach (var item in _fields.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var c = item.Value;
            Note("coverage", "/", $"{item.Key} available={c.Available} attempted={c.Attempted} compared={c.Compared} matched={c.Matched}");
        }

        Note("compared", "/", string.Join(",", _fields.Where(p => p.Value.Compared > 0).Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal)));
        Note("result", "/", $"differences={Count} entries={Entries} blocked={Blocked}");
    }

    internal string Summary(string fixture) =>
        $"{fixture} had {Count} differences, {Entries} view entries and {Blocked} blocked entries.\n" +
        string.Join(", ", _differences.Select(p => $"{p.Key}={p.Value}")) + "\n" + string.Join("\n", _examples);
}
