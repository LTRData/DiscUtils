using System.Collections.Generic;
using System.IO;
using System.Text;
using DiscUtils;
using DiscUtils.Fat;

namespace LibraryTests.Dataset;

/// <summary>
///     <see cref="DatasetCompare.Compare" /> on a FAT volume made in memory (no dataset): the baseline a new provider's lab tests start from accepts a
///     matching manifest and reports a missing, extra, retyped, resized or changed entry.
/// </summary>
public class DatasetCompareTest
{
    private static readonly byte[] Small = Encoding.ASCII.GetBytes("small file");
    private static readonly byte[] Inner = Encoding.ASCII.GetBytes("inner file content");

    [Fact]
    public void MatchingManifestHasNoDifferences()
    {
        using var fs = Volume();
        var failures = new List<string>();
        DatasetCompare.Compare("fat", fs, Manifest(), true, failures);
        Assert.Empty(failures);
    }

    [Fact]
    public void DifferencesAreReported()
    {
        using var fs = Volume();
        var entries = Manifest();
        entries[0]["sha256"] = Sha(Inner); // A.TXT: other content
        entries[2]["length"] = 1L; // D\INNER.TXT: other length
        entries.Add(Entry(@"MISSING.TXT", Small)); // not on the volume
        entries.RemoveAll(e => (string)e["path"]! == "EXTRA.TXT"); // on the volume only
        entries[1]["directory"] = false; // D: a file to Windows

        var failures = new List<string>();
        DatasetCompare.Compare("fat", fs, entries, true, failures);

        Assert.Contains("fat: 'A.TXT' content differs from Windows", failures);
        Assert.Contains("fat: 'MISSING.TXT' is missing from the listing", failures);
        Assert.Contains("fat: 'EXTRA.TXT' is not in the Windows manifest", failures);
        Assert.Contains("fat: 'D' is a directory, Windows says otherwise", failures);
        Assert.Contains(@"fat: 'D\INNER.TXT' length 18, Windows 1", failures);
    }

    [Fact]
    public void ExtraNamesCanBeIgnored()
    {
        using var fs = Volume();
        var entries = Manifest();
        entries.RemoveAll(e => (string)e["path"]! == "EXTRA.TXT");
        var failures = new List<string>();
        DatasetCompare.Compare("fat", fs, entries, false, failures, p => p == "EXTRA.TXT");
        Assert.Empty(failures);
    }

    [Fact]
    public void MixedSeparatorsAndRootPrefixesShareOneOrdinalKey()
    {
        using var fs = Volume();
        fs.CreateDirectory("System Volume Information");
        var entries = Manifest();
        entries[2]["path"] = "/D/INNER.TXT";
        var failures = new List<string>();
        DatasetCompare.Compare("fat", fs, entries, true, failures);
        Assert.Empty(failures);

        entries.Add(Entry(@"D\INNER.TXT", Inner));
        DatasetCompare.Compare("fat", fs, entries, false, failures);
        Assert.Contains(@"fat: 'D\INNER.TXT' listed twice in the Windows manifest", failures);
        failures.Clear();

        entries.RemoveAt(entries.Count - 1);
        entries[2]["path"] = "D/inner.txt";
        DatasetCompare.Compare("fat", fs, entries, false, failures, p => p == @"D\INNER.TXT");
        Assert.Equal(new[] { @"fat: 'D\inner.txt' is missing from the listing" }, failures);
    }

    private static FatFileSystem Volume()
    {
        var fs = FatFileSystem.FormatFloppy(new MemoryStream(), FloppyDiskType.HighDensity, "LAB");
        Write(fs, "A.TXT", Small);
        fs.CreateDirectory("D");
        Write(fs, @"D\INNER.TXT", Inner);
        Write(fs, "EXTRA.TXT", Small);
        return fs;
    }

    private static List<Dictionary<string, object?>> Manifest() =>
    [
        Entry("A.TXT", Small),
        new Dictionary<string, object?> { ["path"] = "D", ["directory"] = true },
        Entry(@"D\INNER.TXT", Inner),
        Entry("EXTRA.TXT", Small)
    ];

    private static Dictionary<string, object?> Entry(string path, byte[] data) => new Dictionary<string, object?>
        { ["path"] = path, ["directory"] = false, ["length"] = (long)data.Length, ["sha256"] = Sha(data) };

    private static void Write(DiscFileSystem fs, string path, byte[] data)
    {
        using var file = fs.OpenFile(path, FileMode.Create, FileAccess.Write);
        file.Write(data, 0, data.Length);
    }

    private static string Sha(byte[] data) => DatasetManifest.Sha256Hex(new MemoryStream(data));
}