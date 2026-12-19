using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.Streams;
using LibraryTests.Dataset;

namespace LibraryTests.Corpus;

/// <summary>
/// A fixture of the DiscUtils conformance corpus (not checked in): a disk image <c>&lt;fixture&gt;-img0.vhdx</c> and its sidecars. The
/// sidecar used here is <c>&lt;fixture&gt;.view.jsonl</c>, what the format's reference driver reported for the volume: one line for the
/// volume, then one per file, directory, link or special file, with its path, type, size and (for regular files) the SHA-256 of its content.
/// </summary>
/// <remarks>
/// Each file system has a folder of fixtures, named by <c>DISCUTILS_CORPUS_&lt;FS&gt;</c> (for example <c>DISCUTILS_CORPUS_EXT4</c>);
/// the images may sit in another folder, named by <c>DISCUTILS_CORPUS_&lt;FS&gt;_IMAGES</c>. Tests of a file system whose folder is not
/// set are skipped. <c>DISCUTILS_CORPUS_TRACE</c> optionally names a file that always holds the step being run, so that a hang names its path.
/// The optional <c>DISCUTILS_CORPUS_MAX_DIRECTORY_ENTRIES</c>, <c>DISCUTILS_CORPUS_READER_BUDGET_SECONDS</c> and
/// <c>DISCUTILS_CORPUS_LISTING_TIMEOUT_SECONDS</c> settings override the observer defaults of 1000000 entries, 300 seconds overall
/// and 15 seconds per listing. A truncated enumeration establishes no presence or absence assertions.
/// </remarks>
internal static class CorpusFixture
{
    private static string Variable(string fs) => "DISCUTILS_CORPUS_" + fs.ToUpperInvariant();

    /// <summary>
    /// The fixture folder of <paramref name="fs" />: <c>DISCUTILS_CORPUS_&lt;FS&gt;</c>, else under <c>DISCUTILS_DATASET</c> (a Test-Fixtures
    /// checkout's <c>images/&lt;fs&gt;</c>, where its fetch tool puts the published files beside the manifests, or a datasets folder's
    /// <c>&lt;fs&gt;</c>) when that folder holds views. Null when there is none.
    /// </summary>
    private static string? Folder(string fs)
    {
        if (Environment.GetEnvironmentVariable(Variable(fs)) is { Length: > 0 } folder)
        {
            return folder;
        }

        if (Environment.GetEnvironmentVariable(Dataset.Dataset.RootVariable) is not { Length: > 0 } root)
        {
            return null;
        }

        return new[] { Path.Combine(root, "images", fs), Path.Combine(root, fs) }
            .FirstOrDefault(f => Directory.Exists(f) && Directory.EnumerateFiles(f, "*.view.jsonl*").Any());
    }

    private static string Images(string fs) =>
        Environment.GetEnvironmentVariable(Variable(fs) + "_IMAGES") is { Length: > 0 } images ? images : Folder(fs)!;

    /// <summary>
    /// The fixtures of <paramref name="fs" /> that have a view, in ordinal order, as theory data; <c>DISCUTILS_CORPUS_ONLY</c> (names separated
    /// by ';') narrows them. Empty when the folder is not set (the theory is then skipped).
    /// </summary>
    public static IEnumerable<object[]> Fixtures(string fs)
    {
        if (Folder(fs) is not { } folder)
        {
            return [];
        }

        var only = (Environment.GetEnvironmentVariable("DISCUTILS_CORPUS_ONLY") ?? string.Empty)
            .Split([';'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToList();
        return Directory.GetFiles(folder, "*.view.jsonl").Concat(Directory.GetFiles(folder, "*.view.jsonl.zst"))
            .Select(f => Path.GetFileName(f))
            .Select(f => f.Substring(0, f.Length - (f.EndsWith(".zst", StringComparison.Ordinal) ? ".view.jsonl.zst" : ".view.jsonl").Length))
            .Distinct(StringComparer.Ordinal)
            .Where(f => only.Count == 0 || only.Contains(f, StringComparer.Ordinal))
            .OrderBy(f => f, StringComparer.Ordinal)
            .Select(f => new object[] { f });
    }

    /// <summary>
    /// A published fixture file is <c>&lt;file&gt;.zst</c> in the zstd seekable format; it is read in place when present, else the plain
    /// <paramref name="path" /> is read.
    /// </summary>
    private static Stream OpenFixtureFile(string path)
    {
        if (File.Exists(path + ".zst"))
        {
#if NET5_0_OR_GREATER
            return new SeekableZstdStream(path + ".zst");
#else
            if (!File.Exists(path))
            {
                throw new PlatformNotSupportedException($"{path}.zst: compressed fixtures need .NET 5 or later.");
            }
#endif
        }

        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    /// <summary>
    /// The file name of the image a reader opens: the manifest's image of role <c>image</c> when the manifest is beside the view (a fixture
    /// may use another fixture's image, as an unlocked view of an encrypted fixture does), else <c>&lt;fixture&gt;-img0.vhdx</c>.
    /// </summary>
    private static string ImageFile(string folder, string fixture)
    {
        var manifest = Path.Combine(folder, fixture + ".manifest.json");
        if (File.Exists(manifest)
            && MiniJson.Parse(File.ReadAllText(manifest)) is Dictionary<string, object?> m
            && m.TryGetValue("images", out var images) && images is List<object?> list)
        {
            foreach (var image in list.OfType<Dictionary<string, object?>>())
            {
                if (DatasetManifest.Str(image, "role") == "image" && DatasetManifest.Str(image, "file") is { } file)
                {
                    return file;
                }
            }
        }

        return fixture + "-img0.vhdx";
    }

    /// <summary>Why the tests of <paramref name="fs" /> are skipped, or null when its fixture folder is set.</summary>
    public static string? SkipReason(string fs) =>
        Folder(fs) is null ? $"No {fs} corpus fixtures: set {Variable(fs)} to their folder, or {Dataset.Dataset.RootVariable} to a Test-Fixtures checkout with them fetched." : null;

    /// <summary>Report setup and comparison failures even when the image or view cannot be opened.</summary>
    public static void AssertMatchesView<T>(string fs, string fixture, Func<SparseStream, T> open)
        where T : DiscFileSystem
    {
        using var output = CreateReport(fixture);
        var report = new CorpusReport(output);
        Compare(report, () => new StreamReader(OpenFixtureFile(Path.Combine(Folder(fs)!, fixture + ".view.jsonl"))),
            () => OpenImage(fs, fixture, s => open(s)), fs == "ext4" ? fixture : null);

        Assert.True(report.Count == 0, report.Summary(fixture));
    }

    private static TextWriter CreateReport(string fixture)
    {
        if (Environment.GetEnvironmentVariable("DISCUTILS_CORPUS_REPORT") is not { Length: > 0 } reports)
        {
            return TextWriter.Null;
        }

        Directory.CreateDirectory(reports);
        return new StreamWriter(Path.Combine(reports, fixture + ".tsv"));
    }

    internal static CorpusSession.Image OpenImage(string fs, string fixture, Func<SparseStream, DiscFileSystem> open)
    {
        var path = Path.Combine(Images(fs), ImageFile(Folder(fs)!, fixture));
        // A missing file, broken container or inaccessible virtual stream is never an ext mount refusal.
        Stream? source = null;
        VirtualDisk? disk = null;
        SparseStream content;
        try
        {
            source = OpenFixtureFile(path);
            disk = new DiscUtils.Vhdx.Disk(source, Ownership.Dispose);
            content = disk.Content;
        }
        catch (Exception ex)
        {
            if (disk != null) { disk.Dispose(); }
            else { source?.Dispose(); }
            throw new InvalidDataException($"Image setup failed for {path}", ex);
        }

        try
        {
            return new CorpusSession.Image(open(content), disk);
        }
        catch
        {
            disk.Dispose();
            throw;
        }
    }

    internal static void Compare(CorpusReport report, Func<TextReader> view, Func<CorpusSession.Image> open,
        string? extFixture = null, CorpusLimits? requestedLimits = null)
    {
        try
        {
            var limits = requestedLimits ?? CorpusLimits.FromEnvironment();
            limits.Validate();
            using var reader = view();
            var headerLine = reader.ReadLine() ?? throw new InvalidDataException("Empty view");
            var header = (Dictionary<string, object?>)MiniJson.Parse(headerLine)!;
            var volume = (Dictionary<string, object?>)header["volume"]!;
            var state = DatasetManifest.Str(volume, "state");
            if (state != null && state != "refused")
            {
                throw new InvalidDataException($"Unknown view state '{state}'");
            }

            report.Note("reference", "/", state ?? "listed");
            if (limits != CorpusLimits.Default)
            {
                report.Note("resource-budget", "/", limits.Describe());
            }

            // This pass reads only the reference and retains only repeated paths.
            // Perform it before starting the reader-operation budget.
            var ambiguousPaths = state == "refused"
                ? new HashSet<string>(StringComparer.Ordinal)
                : CorpusComparison.FindAmbiguousPaths(reader);
            using var session = new CorpusSession(report, open, limits);
            var mounted = session.Open(state == "refused");
            report.FinishEntry("/");
            if (state == "refused")
            {
                if (reader.ReadLine() != null)
                {
                    report.Fail("view", "/", "Refused volume has tree records");
                }

                return;
            }

            using var walk = view();
            if (walk.ReadLine() != headerLine)
            {
                throw new InvalidDataException("Reference header changed during comparison");
            }

            new CorpusComparison(report, session, extFixture, ambiguousPaths, limits).Walk(walk, DatasetManifest.Str(volume, "label"), mounted);
        }
        catch (Exception ex)
        {
            report.Fail("setup", "/", ex.ToString());
        }
        finally
        {
            report.Finish();
        }
    }
}
