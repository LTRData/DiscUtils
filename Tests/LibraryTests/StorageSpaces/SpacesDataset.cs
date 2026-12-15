using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace LibraryTests.StorageSpaces;

/// <summary>
///     The Storage Spaces lab dataset (Test-Fixtures' <c>dataset\spaces</c>, built by <c>spaces-fixture</c> in its <c>tools\lab</c>): a flat folder
///     of fixtures, each the pool's members <c>&lt;name&gt;.dN.vhdx</c> (or <c>.raw</c>) and <c>&lt;name&gt;.manifest.json</c>, plus the folder's
///     own <see cref="Dataset.Dataset.ListFileName" /> and <c>README.md</c>. A fixture is named by its manifest; its members are the listed files
///     <c>&lt;name&gt;.d&lt;index&gt;.&lt;ext&gt;</c>, in index order.
/// </summary>
internal sealed class SpacesDataset : Dataset.Dataset
{
    public static readonly SpacesDataset Spaces = new SpacesDataset("SPACES", "spaces");

    private SpacesDataset(string prefix, string driver) : base(prefix, driver) { }

    /// <summary>The fixtures the list names (manifest names without <c>.manifest.json</c>), in ordinal order.</summary>
    public IReadOnlyList<string> Fixtures =>
        Files.Select(f => System.IO.Path.GetFileName(f.Path.Replace('\\', '/')))
             .Where(n => n.EndsWith(".manifest.json", StringComparison.OrdinalIgnoreCase) && n.IndexOf('.') == n.Length - ".manifest.json".Length)
             .Select(n => n.Substring(0, n.Length - ".manifest.json".Length))
             .OrderBy(n => n, StringComparer.Ordinal)
             .ToList();

    /// <summary>
    ///     The listed member files of <paramref name="fixture" />, by index (full paths). A listed member that is missing throws, so a test of it
    ///     fails; an index gap throws too.
    /// </summary>
    public IReadOnlyList<string> Members(string fixture)
    {
        var pattern = new Regex("^" + Regex.Escape(fixture) + @"\.d(\d+)\.(vhdx|raw)$", RegexOptions.IgnoreCase);
        var members = Files.Select(f => System.IO.Path.GetFileName(f.Path.Replace('\\', '/')))
                           .Select(n => (Name: n, Match: pattern.Match(n)))
                           .Where(m => m.Match.Success)
                           .Select(m => (m.Name, Index: int.Parse(m.Match.Groups[1].Value, CultureInfo.InvariantCulture)))
                           .OrderBy(m => m.Index)
                           .ToList();

        for (var i = 0; i < members.Count; i++)
        {
            if (members[i].Index != i)
            {
                throw new InvalidDataException($"{fixture}: member d{i} is not listed in {Root}\\{ListFileName}.");
            }
        }

        return members.Select(m => Path(m.Name)).ToList();
    }

    /// <summary>
    ///     Why a test of <paramref name="fixture" /> is skipped: no dataset, or the list does not name its first member. Null otherwise, also when
    ///     the first member is listed but missing (the test then fails).
    /// </summary>
    public string? FixtureSkipReason(string? fixture) => SkipReason(fixture is null ? null : fixture + ".d0");
}

/// <summary>A test of the Storage Spaces dataset; skipped when there is no dataset or the list does not name one of the given fixtures.</summary>
public sealed class SpacesFactAttribute : FactAttribute
{
    public SpacesFactAttribute(params string[] fixtures)
    {
        Skip = fixtures.Length == 0
            ? SpacesDataset.Spaces.FixtureSkipReason(null)
            : fixtures.Select(f => SpacesDataset.Spaces.FixtureSkipReason(f)).FirstOrDefault(r => r is not null);
    }
}

/// <summary>A theory over Storage Spaces fixtures; skipped when there is no dataset or the list does not name one of the given fixtures.</summary>
public sealed class SpacesTheoryAttribute : TheoryAttribute
{
    public SpacesTheoryAttribute(params string[] fixtures)
    {
        Skip = fixtures.Length == 0
            ? SpacesDataset.Spaces.FixtureSkipReason(null)
            : fixtures.Select(f => SpacesDataset.Spaces.FixtureSkipReason(f)).FirstOrDefault(r => r is not null);
    }
}