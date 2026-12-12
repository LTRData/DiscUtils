using System.Globalization;
using System.Text.RegularExpressions;

namespace DiscUtilsCli;

/// <summary>
///     The other files of a numbered set: files beside a disk image whose names differ from it only in the number just before the extension
///     (<c>pool.d0.vhdx</c>, <c>pool.d1.vhdx</c>; <c>disk1.vhd</c>, <c>disk2.vhd</c>). The interactive mode offers them as a choice; it never adds
///     them on its own, since such names do not prove the files are one set.
/// </summary>
internal static class NumberedDisks
{
    /// <summary>The most files offered at once; a larger match is more likely a folder of unrelated images.</summary>
    public const int Limit = 64;

    private static readonly Regex Numbered = new(@"^(?<prefix>.*?)(?<number>\d+)(?<extension>\.[^.\\/]+)$", RegexOptions.CultureInvariant);

    /// <summary>
    ///     The numbered siblings of <paramref name="path" /> that are not in <paramref name="exclude" />, in number order; empty when the name has no
    ///     number before its extension, it is a device path, or more than <see cref="Limit" /> files match.
    /// </summary>
    public static IReadOnlyList<string> Siblings(string path, IReadOnlyCollection<string> exclude)
    {
        var name = Path.GetFileName(path);
        var directory = Path.GetDirectoryName(path);

        if (name.Length == 0 || DiscUtils.Windows.DeviceDisk.IsDevicePath(path) || Numbered.Match(name) is not { Success: true } match)
        {
            return [];
        }

        var prefix = match.Groups["prefix"].Value;
        var extension = match.Groups["extension"].Value;
        var excluded = new HashSet<string>(exclude.Select(Normalize), StringComparer.OrdinalIgnoreCase) { Normalize(path) };
        List<(long Number, string Path)> siblings = [];

        string[] files;

        try
        {
            files = Directory.GetFiles(directory is { Length: > 0 } ? directory : ".", $"{prefix}*{extension}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }

        foreach (var file in files)
        {
            // The same prefix and extension, and only digits between them.
            if (Numbered.Match(Path.GetFileName(file)) is { Success: true } other
                && string.Equals(other.Groups["prefix"].Value, prefix, StringComparison.OrdinalIgnoreCase)
                && string.Equals(other.Groups["extension"].Value, extension, StringComparison.OrdinalIgnoreCase)
                && !excluded.Contains(Normalize(file))
                && long.TryParse(other.Groups["number"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                siblings.Add((number, directory is { Length: > 0 } ? file : Path.GetFileName(file)));
            }
        }

        return siblings.Count > Limit ? [] : [.. siblings.OrderBy(s => s.Number).ThenBy(s => s.Path, StringComparer.OrdinalIgnoreCase).Select(s => s.Path)];
    }

    private static string Normalize(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }
}
