using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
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
/// </remarks>
internal static class CorpusFixture
{
    /// <summary>How long one operation on one entry may take before it is reported as a hang and left behind.</summary>
    private static readonly TimeSpan EntryTimeout = TimeSpan.FromSeconds(15);

    /// <summary>The deepest directory the walk enters; far beyond any fixture, and far below a stack overflow.</summary>
    private const int MaxDepth = 64;

    /// <summary>The most entries one directory listing may return; a damaged directory can make a reader list without end.</summary>
    private const int MaxEntriesPerDirectory = 1_000_000;

    /// <summary>The longest the walk of one fixture may take before the rest is skipped and reported as a hang.</summary>
    private static readonly TimeSpan FixtureBudget = TimeSpan.FromMinutes(5);

    private static readonly string? TracePath = Environment.GetEnvironmentVariable("DISCUTILS_CORPUS_TRACE");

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
            throw new PlatformNotSupportedException($"{path}.zst: compressed fixtures need .NET 5 or later.");
#endif
        }

        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    private static string[] ReadAllLines(string path)
    {
        using var reader = new StreamReader(OpenFixtureFile(path));
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
        {
            lines.Add(line);
        }

        return [.. lines];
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

    /// <summary>Opens a fixture's disk image read-only (VHDX, compressed or plain).</summary>
    private static VirtualDisk OpenDisk(string path) =>
        new DiscUtils.Vhdx.Disk(OpenFixtureFile(path), Ownership.Dispose);

    /// <summary>Why the tests of <paramref name="fs" /> are skipped, or null when its fixture folder is set.</summary>
    public static string? SkipReason(string fs) =>
        Folder(fs) is null ? $"No {fs} corpus fixtures: set {Variable(fs)} to their folder, or {Dataset.Dataset.RootVariable} to a Test-Fixtures checkout with them fetched." : null;

    /// <summary>
    /// Opens the fixture's image read-only, builds the file system with <paramref name="open" /> on the image's content, walks the whole tree
    /// and asserts that it matches the view: the same paths, each of the same type, and each regular file with the recorded length and content.
    /// All differences are collected and reported together, grouped by kind. An entry whose operation throws is reported as an error; one that
    /// does not finish in time is reported as a hang, and the rest of the walk runs on a freshly opened copy of the image.
    /// </summary>
    public static void AssertMatchesView<T>(string fs, string fixture, Func<SparseStream, T> open)
        where T : DiscFileSystem
    {
        var lines = ReadAllLines(Path.Combine(Folder(fs)!, fixture + ".view.jsonl"));
        var volume = (Dictionary<string, object?>)((Dictionary<string, object?>)MiniJson.Parse(lines[0])!)["volume"]!;
        var view = lines.Skip(1)
            .Select(l => (Dictionary<string, object?>)MiniJson.Parse(l)!)
            .ToDictionary(e => DatasetManifest.Str(e, "path")!, StringComparer.Ordinal);

        var problems = new Problems();
        try
        {
            Compare(Path.Combine(Images(fs), ImageFile(Folder(fs)!, fixture)), s => open(s), volume, view, problems);
        }
        finally
        {
            if (Environment.GetEnvironmentVariable("DISCUTILS_CORPUS_REPORT") is { Length: > 0 } reports)
            {
                Directory.CreateDirectory(reports);
                problems.Write(Path.Combine(reports, fixture + ".tsv"));
            }
        }

        Assert.True(problems.Count == 0, problems.Report(fixture, view.Count));
    }

    private static void Compare(string imagePath, Func<SparseStream, DiscFileSystem> open, Dictionary<string, object?> volume,
        Dictionary<string, Dictionary<string, object?>> view, Problems problems)
    {
        // Opening the volume can itself throw or hang; either is recorded against the root and ends the comparison.
        Session? opened = null;
        var task = Task.Run(() => opened = new Session(imagePath, open));
        try
        {
            if (!task.Wait(EntryTimeout))
            {
                problems.Add("hang", "/", ": opening the file system did not finish");
                return;
            }
        }
        catch (AggregateException e)
        {
            var inner = e.InnerException ?? e;
            problems.Add("open", "/", $": opening the file system failed, {inner.GetType().Name}: {inner.Message}");
            return;
        }

        using var session = opened!;

        if (DatasetManifest.Str(volume, "label") is { } label && session.FileSystem.VolumeLabel != label)
        {
            problems.Add("volume", "/", $": label '{session.FileSystem.VolumeLabel}', view says '{label}'");
        }

        var found = Walk(session, problems);
        var compared = ReportCoverage(view, problems);

        foreach (var (path, entry) in view)
        {
            var type = DatasetManifest.Str(entry, "type");
            if (!found.TryGetValue(path, out var actualType))
            {
                problems.Add("missing", path, $" ({type})");
                continue;
            }

            if (actualType != type)
            {
                problems.Add("type", path, $": {actualType}, view says {type}");
                continue;
            }

            session.Run(path, "metadata", f => CheckMetadata(f, path, type, entry, compared, problems), problems);

            if (type == "file")
            {
                session.Run(path, "read", f => CheckFile(f, path, entry, problems), problems);
            }
        }

        foreach (var path in found.Keys.Where(p => p != "/" && !view.ContainsKey(p)))
        {
            problems.Add("extra", path, $" ({found[path]})");
        }
    }

    /// <summary>Every entry of the file system as a view path (<c>/a/b</c>) with its view type; directories are entered, links are not followed.</summary>
    private static Dictionary<string, string> Walk(Session session, Problems problems)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal) { ["/"] = "dir" };
        var pending = new Stack<string>();
        pending.Push(string.Empty);
        var walkClock = System.Diagnostics.Stopwatch.StartNew();
        var entered = new HashSet<string>(StringComparer.Ordinal) { "/" };
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            List<string> entries = [];
            var listed = 0;
            if (!session.Run(ViewPath(directory), "list", f =>
                {
                    foreach (var e in f.GetFileSystemEntries(directory))
                    {
                        if (++listed > MaxEntriesPerDirectory)
                        {
                            break;
                        }

                        entries.Add(e);
                    }
                }, problems))
            {
                continue;
            }

            if (listed > MaxEntriesPerDirectory)
            {
                problems.Add("loop", ViewPath(directory), $": more than {MaxEntriesPerDirectory} entries listed, walk stopped here");
            }

            var distinct = entries.Distinct(StringComparer.Ordinal).ToList();
            if (distinct.Count != entries.Count)
            {
                problems.Add("loop", ViewPath(directory), $": {entries.Count - distinct.Count} duplicate names listed");
            }

            foreach (var entry in distinct)
            {
                if (walkClock.Elapsed > FixtureBudget)
                {
                    problems.Add("hang", ViewPath(entry), $": the walk took more than {FixtureBudget.TotalMinutes} minutes, stopped here");
                    return found;
                }

                string? type = null;
                if (!session.Run(ViewPath(entry), "type", f => type = TypeOf(f, entry), problems))
                {
                    continue;
                }

                found[ViewPath(entry)] = type!;
                if (type == "dir")
                {
                    // A name that the file system reports with a separator in it can lead back to the same directory; a
                    // runaway depth would end in a stack overflow inside the file system, which no test can catch.
                    if (entry.Count(c => c is '\\' or '/') > MaxDepth)
                    {
                        problems.Add("loop", new string(ViewPath(entry).Take(200).ToArray()),$": deeper than {MaxDepth} levels, walk stopped here");
                        continue;
                    }

                    // A damaged entry (an empty name, say) can name the directory it sits in, so its path comes back unchanged.
                    if (!entered.Add(ViewPath(entry)))
                    {
                        problems.Add("loop", ViewPath(entry), ": listed again as its own subdirectory, walk stopped here");
                        continue;
                    }

                    pending.Push(entry);
                }
            }
        }

        return found;
    }

    /// <summary>The view's name for the type of an entry: from the Unix file type when the file system has one, else from its attributes.</summary>
    private static string TypeOf(DiscFileSystem fileSystem, string path)
    {
        if (fileSystem is IUnixFileSystem unix)
        {
            return unix.GetUnixFileInfo(path).FileType switch
            {
                UnixFileType.Regular => "file",
                UnixFileType.Directory => "dir",
                UnixFileType.Link => "symlink",
                UnixFileType.Character => "chardev",
                UnixFileType.Block => "blockdev",
                UnixFileType.Fifo => "fifo",
                UnixFileType.Socket => "socket",
                var other => other.ToString()
            };
        }

        return (fileSystem.GetAttributes(path) & FileAttributes.Directory) != 0 ? "dir" : "file";
    }

    /// <summary>Checks a regular file's length and, when the view records it, the SHA-256 of its content.</summary>
    private static void CheckFile(DiscFileSystem fileSystem, string viewPath, Dictionary<string, object?> entry, Problems problems)
    {
        var path = FsPath(viewPath);
        var length = DatasetManifest.Num(entry, "size");
        var actualLength = fileSystem.GetFileLength(path);
        if (actualLength != length)
        {
            problems.Add("length", viewPath, $": {actualLength}, view says {length}");
            return;
        }

        if (entry.TryGetValue("content", out var c) && c is Dictionary<string, object?> content && DatasetManifest.Str(content, "sha256") is { } expected)
        {
            var actual = HashDataRanges(fileSystem, path, length, Holes(content));
            if (actual != expected)
            {
                problems.Add("content", viewPath, ": SHA-256 differs");
            }
        }
    }

    /// <summary>The view's holes of a file, as sorted, merged [offset, end) pairs.</summary>
    private static List<(long Start, long End)> Holes(Dictionary<string, object?> content)
    {
        var holes = new List<(long, long)>();
        if (content.TryGetValue("holes", out var h) && h is List<object?> list)
        {
            foreach (var item in list)
            {
                if (item is List<object?> { Count: 2 } pair && Number(pair[0]) is { } o && Number(pair[1]) is { } l && l > 0)
                {
                    holes.Add((o, o + l));
                }
            }
        }

        holes.Sort();
        return holes;
    }

    private static long? Number(object? v) => v switch { long l => l, double d => (long)d, int i => i, _ => null };

    /// <summary>SHA-256 of the bytes of [0, length) outside <paramref name="holes" />, in offset order; hole bytes are never read.</summary>
    private static string HashDataRanges(DiscFileSystem fileSystem, string path, long length, List<(long Start, long End)> holes)
    {
        using var stream = fileSystem.OpenFile(path, FileMode.Open, FileAccess.Read);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        long position = 0;
        void Range(long start, long end)
        {
            if (end <= start)
            {
                return;
            }

            stream.Position = start;
            var left = end - start;
            while (left > 0)
            {
                var n = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
                if (n <= 0)
                {
                    throw new EndOfStreamException($"the stream ended at {end - left}, before {end}");
                }

                sha.AppendData(buffer, 0, n);
                left -= n;
            }
        }

        foreach (var (start, end) in holes)
        {
            Range(position, Math.Min(start, length));
            position = Math.Max(position, Math.Min(end, length));
        }

        Range(position, length);
        return BitConverter.ToString(sha.GetHashAndReset()).Replace("-", "").ToLowerInvariant();
    }

    /// <summary>The properties of the view's entries that this reader could be asked about; reports each one it cannot return, once, and the ones compared.</summary>
    private static HashSet<string> ReportCoverage(Dictionary<string, Dictionary<string, object?>> view, Problems problems)
    {
        bool Any(string key) => view.Values.Any(e => e.TryGetValue(key, out var v) && v != null);
        bool AnyContent(Func<Dictionary<string, object?>, bool> test) =>
            view.Values.Any(e => e.TryGetValue("content", out var c) && c is Dictionary<string, object?> d && test(d));

        var compared = new HashSet<string>(StringComparer.Ordinal) { "type", "length" };
        if (AnyContent(d => DatasetManifest.Str(d, "sha256") != null))
        {
            compared.Add("content");
        }

        // The ext reader exposes only physical allocation extents (File.EnumerateAllocationExtents, in PathToExtents), without logical
        // offsets, and GetExtentsInRange of its file buffers always reports [0, size) as data, so a file's holes cannot be read.
        if (AnyContent(d => d.TryGetValue("holes", out var h) && h != null))
        {
            problems.Add("unsupported", "/", ": holes");
        }

        if (Any("mode_octal")) { compared.Add("mode"); }
        if (Any("owner")) { compared.Add("owner"); }
        if (Any("nlink")) { compared.Add("nlink"); }
        if (Any("mtime")) { compared.Add("mtime"); }
        if (Any("atime")) { compared.Add("atime"); }

        // GetCreationTimeUtc is the creation (birth) time by contract; the ext reader fills it from the inode's ctime field (offset 12),
        // so btime is compared against it. No API returns the inode change time.
        if (Any("btime")) { compared.Add("btime"); }
        if (Any("ctime")) { problems.Add("unsupported", "/", ": ctime"); }
        if (view.Values.Any(e => e.TryGetValue("ext4:rdev", out var v) && v != null)) { compared.Add("rdev"); }

        // Symlink targets are read by the internal ext Symlink.TargetPath only; no public member returns them. Extended attributes are not read at all.
        if (Any("target")) { problems.Add("unsupported", "/", ": target"); }
        if (Any("xattrs")) { problems.Add("unsupported", "/", ": xattrs"); }

        problems.Compared = string.Join(",", compared);
        return compared;
    }

    /// <summary>Compares the Unix metadata of one entry that the view records and that this reader can return.</summary>
    private static void CheckMetadata(DiscFileSystem fileSystem, string viewPath, string? type, Dictionary<string, object?> entry,
        HashSet<string> compared, Problems problems)
    {
        var path = FsPath(viewPath);

        object? Get(string key) => entry.TryGetValue(key, out var v) ? v : null;

        if (fileSystem is IUnixFileSystem unix)
        {
            var info = unix.GetUnixFileInfo(path);

            if (Get("mode_octal") is string modeText && compared.Contains("mode"))
            {
                var expected = Convert.ToInt32(modeText, 8) & 0xfff;
                var actual = (int)info.Permissions & 0xfff;
                if (expected != actual)
                {
                    problems.Add("mode", viewPath, $": view {expected:o4}, read {actual:o4}");
                }
            }

            if (Get("owner") is Dictionary<string, object?> owner && Number(owner.GetValueOrDefault("uid")) is { } uid && Number(owner.GetValueOrDefault("gid")) is { } gid
                && (uid != (uint)info.UserId || gid != (uint)info.GroupId))
            {
                problems.Add("owner", viewPath, $": view {uid}:{gid}, read {(uint)info.UserId}:{(uint)info.GroupId}");
            }

            if (Number(Get("nlink")) is { } nlink && nlink != info.LinkCount)
            {
                problems.Add("nlink", viewPath, $": view {nlink}, read {info.LinkCount}");
            }

            if (Get("ext4:rdev") is List<object?> { Count: 2 } rdev && Number(rdev[0]) is { } major && Number(rdev[1]) is { } minor)
            {
                // DiscUtils returns the raw i_block value; decode it as Linux does for the 32-bit device number (new_decode_dev).
                var raw = (uint)info.DeviceId;
                var readMajor = (raw & 0xfff00) >> 8;
                var readMinor = (raw & 0xff) | ((raw >> 12) & 0xfff00);
                if (readMajor != major || readMinor != minor)
                {
                    problems.Add("rdev", viewPath, $": view {major}:{minor}, read {readMajor}:{readMinor}");
                }
            }
        }

        CheckTime(viewPath, "mtime", Get("mtime"), () => fileSystem.GetLastWriteTimeUtc(path), problems);
        CheckTime(viewPath, "atime", Get("atime"), () => fileSystem.GetLastAccessTimeUtc(path), problems);
        CheckTime(viewPath, "btime", Get("btime"), () => fileSystem.GetCreationTimeUtc(path), problems);
    }

    /// <summary>The ext reader returns whole seconds (it reads only the 32-bit second fields of the inode), so the view's time is cut to seconds.</summary>
    private static void CheckTime(string viewPath, string name, object? viewValue, Func<DateTime> read, Problems problems)
    {
        if (viewValue is not string iso)
        {
            return;
        }

        var dot = iso.IndexOf('.');
        var whole = dot < 0 ? iso : iso.Substring(0, dot) + "Z";
        if (!DateTimeOffset.TryParse(whole, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var expected))
        {
            problems.Add("error", viewPath, $": the view's {name} '{iso}' cannot be parsed");
            return;
        }

        var actual = read();
        if (actual.Ticks - actual.Ticks % TimeSpan.TicksPerSecond != expected.UtcDateTime.Ticks)
        {
            problems.Add("time", viewPath, $": {name} view {iso}, read {actual.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", System.Globalization.CultureInfo.InvariantCulture)}Z");
        }
    }
    private static void Trace(string step)
    {
        if (TracePath is { Length: > 0 })
        {
            File.WriteAllText(TracePath, step);
        }
    }

    private static string ViewPath(string fsPath) => "/" + fsPath.Trim('\\', '/').Replace('\\', '/');

    private static string FsPath(string viewPath) => viewPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);

    /// <summary>
    /// The image and file system the walk runs on. An operation that hangs keeps its thread, and may keep using the image's stream, so after a
    /// hang the image is opened again and the hung copy is abandoned (disposed only at the end).
    /// </summary>
    private sealed class Session : IDisposable
    {
        private readonly string _imagePath;
        private readonly Func<SparseStream, DiscFileSystem> _open;
        private readonly List<IDisposable> _opened = [];

        public Session(string imagePath, Func<SparseStream, DiscFileSystem> open)
        {
            _imagePath = imagePath;
            _open = open;
            FileSystem = Open();
        }

        public DiscFileSystem FileSystem { get; private set; }

        private DiscFileSystem Open()
        {
            Trace("open " + _imagePath);
            var disk = OpenDisk(_imagePath);
            _opened.Add(disk);
            var fileSystem = _open(disk.Content);
            _opened.Add(fileSystem);
            return fileSystem;
        }

        /// <summary>
        /// Runs one operation on one entry. An exception is recorded as an error and an operation that does not finish within
        /// <see cref="EntryTimeout" /> as a hang; either returns false.
        /// </summary>
        public bool Run(string viewPath, string what, Action<DiscFileSystem> action, Problems problems)
        {
            Trace($"{what} {viewPath}");
            var fileSystem = FileSystem;
            var task = Task.Run(() => action(fileSystem));
            try
            {
                if (task.Wait(EntryTimeout))
                {
                    return true;
                }

                problems.Add("hang", viewPath, $": {what} did not finish in {EntryTimeout.TotalSeconds:0} s");
                FileSystem = Open();
            }
            catch (AggregateException e)
            {
                var inner = e.InnerException ?? e;
                problems.Add("error", viewPath, $": {what} failed, {inner.GetType().Name}: {inner.Message}");
            }

            return false;
        }

        public void Dispose()
        {
            for (var i = _opened.Count - 1; i >= 0; i--)
            {
                try
                {
                    _opened[i].Dispose();
                }
                catch (Exception)
                {
                    // A copy abandoned after a hang may still be in use; its failure to close is not a finding.
                }
            }
        }
    }

    /// <summary>The differences found, by kind; safe to add to from an operation's thread.</summary>
    private sealed class Problems
    {
        private readonly List<(string Kind, string Path, string Detail)> _items = [];

        /// <summary>The properties that were compared, for the report's <c>compared</c> line.</summary>
        public string Compared { get; set; } = string.Empty;

        /// <summary>The number of differences; an <c>unsupported</c> property is a gap of the reader's API, not a difference, and is not counted.</summary>
        public int Count
        {
            get
            {
                lock (_items)
                {
                    return _items.Count(p => p.Kind != "unsupported");
                }
            }
        }

        public void Add(string kind, string path, string detail)
        {
            lock (_items)
            {
                _items.Add((kind, path, detail));
            }
        }

        /// <summary>Writes one line per difference: kind, path and detail, tab-separated, with tabs, newlines and backslashes escaped.</summary>
        public void Write(string file)
        {
            static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\n", "\\n").Replace("\r", "\\r");

            lock (_items)
            {
                File.WriteAllLines(file, _items.Select(p => $"{p.Kind}\t{Escape(p.Path)}\t{Escape(p.Detail)}")
                    .Append($"compared\t/\t: {Compared}"));
            }
        }

        public string Report(string fixture, int entries)
        {
            lock (_items)
            {
                var lines = new List<string> { $"{fixture}: {_items.Count} differences from the view ({entries} entries)." };
                foreach (var group in _items.GroupBy(p => p.Kind))
                {
                    lines.Add($"-- {group.Key}: {group.Count()}");
                    lines.AddRange(group.Take(15).Select(p => "   " + p.Path + p.Detail));
                }

                return string.Join(Environment.NewLine, lines);
            }
        }
    }
}
