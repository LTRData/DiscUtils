using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using LibraryTests.Dataset;
using Row = System.Collections.Generic.Dictionary<string, object?>;

namespace LibraryTests.Corpus;

/// <summary>Reference-only prepass. A raw field describes just the last component.
/// Repeated parent displays cannot identify which directory owns a descendant.</summary>
internal sealed class CorpusNames
{
    private static readonly UTF8Encoding Strict = new(false, true);
    private static readonly char[] Special = ['\\', '*', '?', ':', '\ufffd'];
    private readonly HashSet<string> _rawParents = new(StringComparer.Ordinal);
    private readonly HashSet<string> _repeated = new(StringComparer.Ordinal);
    private readonly HashSet<(string Path, string? Raw)> _sameIdentity = [];

    internal void Scan(TextReader reader)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var exceptional = new HashSet<(string Path, string? Raw)>();
        while (reader.ReadLine() is { } line)
        {
            var entry = (Row)MiniJson.Parse(line)!;
            var path = DatasetManifest.Str(entry, "path") ?? throw new InvalidDataException("Missing path");
            if (!seen.Add(path))
            {
                _repeated.Add(path);
            }

            var supplied = entry.TryGetValue("name_raw", out var value);
            if (supplied || path.IndexOfAny(Special) >= 0)
            {
                _rawParents.Add(Parent(path));
                var identity = (path, value as string);
                if (!exceptional.Add(identity))
                {
                    _sameIdentity.Add(identity);
                }
            }
        }
    }

    internal bool Repeated(string path) => _repeated.Contains(path);

    internal bool NeedsBytes(string path) => _rawParents.Contains(path);

    internal bool HasUniqueIdentity(string path, Row entry)
        => path.IndexOf('\ufffd') >= 0 && !_sameIdentity.Contains((path, DatasetManifest.Str(entry, "name_raw")));

    internal static string Parent(string path) => path.Substring(0, Math.Max(1, path.LastIndexOf('/')));

    internal static byte[][] DirectoryPath(string path)
        => path.Split(['/'], StringSplitOptions.RemoveEmptyEntries).Select(part => Strict.GetBytes(part)).ToArray();

    internal static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();

    internal static byte[] Component(string path, Row entry)
    {
        if (!entry.TryGetValue("name_raw", out var value))
        {
            return Strict.GetBytes(path.Substring(path.LastIndexOf('/') + 1));
        }

        if (value is not string hex || hex.Length is 0 or > 510 || (hex.Length % 2) != 0
            || hex.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
        {
            throw new InvalidDataException($"Invalid name_raw at {path}");
        }

        var bytes = new byte[hex.Length / 2];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = Convert.ToByte(hex.Substring(2 * i, 2), 16);
        }

        if (bytes.Contains((byte)0) || bytes.Contains((byte)'/'))
        {
            throw new InvalidDataException($"Invalid raw component at {path}");
        }

        try
        {
            _ = Strict.GetCharCount(bytes);
        }
        catch (DecoderFallbackException)
        {
            return bytes;
        }

        throw new InvalidDataException($"Unexpected valid UTF-8 in name_raw at {path}");
    }
}
