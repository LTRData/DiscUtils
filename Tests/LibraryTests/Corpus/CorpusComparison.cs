using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using DiscUtils;
using DiscUtils.Ext;
using DiscUtils.Streams;
using static LibraryTests.Corpus.CorpusNames;
using LibraryTests.Dataset;
using Row = System.Collections.Generic.Dictionary<string, object?>;

namespace LibraryTests.Corpus;

/// <summary>Consume the parent-first reference walk with ambiguous paths identified in advance.
/// Only a complete listing on both sides can establish absence. Never descend into an unexpected
/// or unresolved subtree.</summary>
internal sealed class CorpusComparison(CorpusReport report, CorpusSession session, bool extReference,
    CorpusNames names, CorpusLimits limits, Action<string, string, long[], bool>? isolatedProbe)
{
    private const int MaxDepth = 64;
    private int _absentBirthTimes;
    private readonly Dictionary<string, DirectoryListing> _listings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _directories = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ambiguousReaderPaths = new(StringComparer.Ordinal);

    private static object? Get(Row? row, string key) => row != null && row.TryGetValue(key, out var value) ? value : null;

    /// <summary>Compare a repeatable reference view with independently opened reader instances.
    /// An Ext reference can require Ext-specific evidence even when the reader fails to open.
    /// </summary>
    internal static void Compare(CorpusReport report, Func<TextReader> view, Func<CorpusSession.Image> open,
        bool extReference, CorpusLimits? requestedLimits = null, Action<string, string, long[], bool>? isolatedProbe = null)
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

            // Discover repeated displays and directories requiring exact byte comparisons
            // before starting the reader-operation budget.
            var names = new CorpusNames();
            if (state != "refused")
            {
                names.Scan(reader);
            }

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

            new CorpusComparison(report, session, extReference, names, limits, isolatedProbe).Walk(walk, DatasetManifest.Str(volume, "label"), mounted);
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

    private void Walk(TextReader reader, string? label, bool mounted)
    {
        if (label != null)
        {
            report.Field("volume").Available++;
            if (mounted && session.Run("/", "volume", f => f.VolumeLabel, out var actual))
            {
                report.Compare("volume", "/", actual == label, $"label '{actual}', view says '{label}'");
                report.FinishEntry("/");
            }
        }

        while (reader.ReadLine() is { } line)
        {
            var entry = (Row)MiniJson.Parse(line)!;
            var path = DatasetManifest.Str(entry, "path") ?? throw new InvalidDataException("Missing path");
            var type = DatasetManifest.Str(entry, "type") ?? throw new InvalidDataException("Missing type");
            if (!path.StartsWith("/", StringComparison.Ordinal) || (report.Entries == 0 && path != "/"))
            {
                throw new InvalidDataException($"Invalid path or missing root at {path}");
            }

            report.Entries++;
            var errors = Get(entry, "errors") as Row;
            var parent = Parent(path);
            var repeated = names.Repeated(path);
            if (!_seen.Add(path) && !repeated)
            {
                throw new InvalidDataException($"Reference path changed during comparison: {path}");
            }

            if (!_seen.Contains(parent))
            {
                throw new InvalidDataException($"Missing or out-of-order parent for {path}");
            }

            _listings.TryGetValue(parent, out var listing);
            var raw = listing?.Components != null;
            Account(entry, path, type, errors, raw);
            var ambiguousReference = repeated && !(raw && names.HasUniqueIdentity(path, entry));
            if (ambiguousReference)
            {
                var rawName = DatasetManifest.Str(entry, "name_raw");
                var detail = $"record {report.Entries}, object {Get(entry, "object")}";
                if (rawName != null)
                {
                    detail += $", name_raw {rawName}";
                }

                report.Note("duplicate-view", path, detail);
                report.Note("unobserved", path, "ambiguous reference path");
            }

            if (!mounted || (path != "/" && listing == null))
            {
                report.Blocked++;
                report.Note("blocked", path, mounted ? parent : "mount");
                continue;
            }

            var component = raw ? Component(path, entry) : null;
            var key = component == null ? path : Hex(component);
            var ambiguousReader = _ambiguousReaderPaths.Contains(path);
            if (ambiguousReference || ambiguousReader)
            {
                if (ambiguousReader)
                {
                    report.Note("unobserved", path, "ambiguous reader path");
                }

                listing?.Names.Remove(key);
                continue;
            }

            var detailText = raw ? $"{type}, bytes {key}" : type;
            if (path == "/" || report.CompareAttempt("presence", path, listing?.Names.Remove(key) == true, detailText, "missing"))
            {
                if (component != null && listing?.Components is { } ancestors && listing.Stored != null)
                {
                    var stored = listing.Stored[key];
                    var inode = stored.Inode;
                    report.Note("stored-name", path, $"bytes {key}, inode {inode}");
                    if (Get(entry, "name_raw") is string hex)
                    {
                        report.CompareAttempt("name_raw", path, hex == Hex(stored.GetNameBytes()), $"bytes {key}");
                    }

                    if (Number(Get(entry, "object")) is { } expected && inode != expected)
                    {
                        report.Fail("inode", path, $"bytes {key}, listed {inode}, view {expected}");
                    }
                    else
                    {
                        Check(entry, path, type, errors, [.. ancestors, component], inode);
                    }
                }
                else
                {
                    Check(entry, path, type, errors);
                }
            }

            report.FinishEntry(path);
        }

        if (_absentBirthTimes != 0)
        {
            report.Note("unobserved", "/", $"btime absent on both sides for {_absentBirthTimes} entries");
        }

        if (report.Entries == 0)
        {
            report.Fail("view", "/", "Listed volume has no root");
        }

        foreach (var pair in _listings)
        {
            foreach (var extra in pair.Value.Names)
            {
                if (pair.Value.Components != null)
                {
                    report.Fail("extra", pair.Key, $"listed by reader only, bytes {extra}");
                }
                else
                {
                    report.Fail("extra", extra, "listed by reader only");
                }
            }
        }
    }

    private void Account(Row entry, string path, string type, Row? errors, bool raw)
    {
        void Available(string key, string? field = null, bool unsupported = false)
        {
            if (Get(entry, key) == null) { return; }
            report.Field(field ?? key).Available++;
            if (unsupported) { report.Unsupported(key); }
        }

        if (path != "/") { report.Field("presence").Available++; }
        if (Get(errors, "lstat") == null) { report.Field("type").Available++; }
        if (type == "dir" && Get(errors, "readdir") == null) { report.Field("readdir").Available++; }
        Available("mode_octal", "mode");
        Available("owner");
        Available("nlink");
        Available("ext4:rdev", "rdev");
        Available("atime");
        Available("mtime");
        Available("btime");
        Available("ctime", unsupported: !session.IsExt);
        Available("target", unsupported: !session.SupportsLinkMetadata);
        if (type == "symlink")
        {
            Available("size", "link-length", unsupported: !session.SupportsLinkMetadata);
        }

        var isExt = session.IsExt || extReference;
        Available("xattrs", unsupported: !isExt);
        if (isExt && (Get(entry, "xattrs") != null || errors != null))
        {
            ExtAttributeComparison.Account(report, Get(entry, "xattrs"), errors);
        }
        Available("name_raw", unsupported: !raw);
        if (type == "file")
        {
            Available("size", "length");
            var content = Get(entry, "content") as Row;
            if (Get(content, "sha256") != null) { report.Field("content").Available++; }
            if (isExt && Number(Get(entry, "size")) > 0 && Get(content, "holes") is List<object?>)
            {
                report.Field("hole-map").Available++;
            }

            if (Get(content, "holes") is List<object?> { Count: > 0 })
            {
                report.Field("hole-sample").Available++;
                if (!isExt)
                {
                    report.Unsupported("hole-map");
                }

                if (HasMappingError(errors))
                {
                    report.Field(Ext4HoleProbe.ObservationField).Available++;
                }
            }
        }

        if (errors == null) { return; }
        foreach (var error in errors)
        {
            report.Note("reference-error", path, $"{error.Key} {error.Value}");
            report.Field("error." + error.Key).Available++;
            // errors contains Linux errno names, an unknown errno marker and observer limit markers.
            // DiscUtils exposes exceptions, so error.* records only the operation outcome.
            if (error.Value is string errno && errno.Length > 1 && errno[0] == 'E' && errno != "EUNKNOWN" &&
                errno.Skip(1).All(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9'))
            {
                var field = "errno." + error.Key;
                report.Field(field).Available++;
                report.Unsupported(field);
            }
            if (error.Key is not ("open" or "read" or "lstat" or "readdir")
                && (error.Key != "readlink" || !session.SupportsLinkMetadata)
                && !(isExt && ExtAttributeComparison.IsOperation(error.Key)))
            {
                report.Unsupported("error." + error.Key);
            }
        }
    }

    private void Check(Row entry, string path, string type, Row? errors, byte[][]? components = null, long? listedInode = null)
    {
        // A following Unix lookup cannot establish the link's own metadata.
        if ((type == "symlink" && !session.SupportsLinkMetadata) || (components == null && (Get(entry, "name_raw") != null || path.IndexOf('\\') >= 0)))
        {
            report.Note("unobserved", path, type == "symlink" ? "no lstat" : "raw name");
            return;
        }

        if (path.Count(c => c == '/') > MaxDepth)
        {
            report.Fail("limit", path, $"depth exceeds {MaxDepth}");
            return;
        }

        if (type == "symlink")
        {
            components ??= DirectoryPath(path);
        }

        var name = components == null ? path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar) : string.Empty;
        var lstat = Get(errors, "lstat") as string;
        var readdir = Get(errors, "readdir") as string;
        var found = session.Run(path, "lstat", f => Lookup(f, name, components), out var result, lstat);
        if (readdir != null && !names.Repeated(path))
        {
            List(path, name, readdir, components);
        }

        if (!found || !report.Compare("type", path, result.Type == type, $"{result.Type}, view says {type}"))
        {
            return;
        }

        if (listedInode.HasValue && result.Info?.Inode != listedInode)
        {
            report.Fail("inode", path, $"listed {listedInode}, resolved {result.Info?.Inode}");
            return;
        }

        if (result.Metadata != null && (Get(entry, "xattrs") != null || Get(errors, "listxattr") != null))
        {
            var owner = result.Metadata.UnixInfo.Inode;
            if (Number(Get(entry, "object")) is { } expected && owner != expected)
            {
                if (type != "symlink")
                {
                    report.Fail("inode", path, $"attribute owner {owner}, view {expected}");
                }
            }
            else
            {
                new ExtAttributeComparison(report, session, path, name, components, owner)
                    .Check(Get(entry, "xattrs") as Row, errors);
            }
        }

        if (type == "symlink" && result.Metadata != null && components != null)
        {
            CheckLink(path, entry, errors, components, result.Metadata);
            return;
        }

        if (result.Info != null)
        {
            Metadata(path, entry, result.Info, result.Metadata);
        }

        Time(path, entry, "mtime", f => components == null ? f.GetLastWriteTimeUtc(name) : ((ExtFileSystem)f).GetRawFileInfo(components).LastWriteTimeUtc);
        Time(path, entry, "atime", f => components == null ? f.GetLastAccessTimeUtc(name) : ((ExtFileSystem)f).GetRawFileInfo(components).LastAccessTimeUtc);
        if (result.Metadata == null)
        {
            Time(path, entry, "btime", f => f.GetCreationTimeUtc(name));
        }

        if (type == "file")
        {
            FileData(path, name, entry, errors, components);
        }
        else if (type == "dir" && readdir == null && !names.Repeated(path))
        {
            if (result.Info is { Inode: > 0 } info)
            {
                for (var ancestor = path; ancestor != "/";)
                {
                    ancestor = Parent(ancestor);
                    if (_directories.TryGetValue(ancestor, out var inode) && inode == info.Inode)
                    {
                        report.Fail("cycle", path, $"directory inode {inode} already at {ancestor}");
                        return;
                    }
                }

                _directories.Add(path, info.Inode);
            }

            List(path, name, null, components);
        }
    }

    private sealed class DirectoryListing
    {
        internal byte[][]? Components { get; init; }
        internal Dictionary<string, ExtDirectoryEntry>? Stored { get; init; }
        internal HashSet<string> Names { get; } = new(StringComparer.Ordinal);
        internal List<(string Kind, string Path, string Detail)> Issues { get; } = [];
    }

    // Consume the enumerable into the comparison set directly. Nothing from a
    // partial listing, including duplicate/invalid-name diagnostics, is published.
    private DirectoryListing? ReadListing(DiscFileSystem fs, string path, string name, byte[][]? components)
    {
        if (fs is ExtFileSystem ext && (components != null || names.NeedsBytes(path)))
        {
            var directory = components ?? DirectoryPath(path);
            var raw = new DirectoryListing { Components = directory, Stored = new(StringComparer.Ordinal) };
            foreach (var entry in ext.GetRawDirectoryEntries(directory))
            {
                if (raw.Names.Count == limits.DirectoryEntries)
                {
                    return null;
                }

                var key = Hex(entry.GetNameBytes());
                if (!raw.Names.Add(key))
                {
                    throw new IOException($"Duplicate stored name {key}");
                }

                raw.Stored.Add(key, entry);
            }

            return raw;
        }

        var listing = new DirectoryListing();
        var count = 0;
        foreach (var item in fs.GetFileSystemEntries(name))
        {
            if (count == limits.DirectoryEntries)
            {
                return null;
            }

            count++;
            var child = "/" + item.TrimStart('\\', '/').Replace('\\', '/');
            if (child == path || child.EndsWith("/.", StringComparison.Ordinal) || child.EndsWith("/..", StringComparison.Ordinal)
                || Parent(child) != path || child.EndsWith("/", StringComparison.Ordinal))
            {
                listing.Issues.Add(("invalid-name", path, item));
            }
            else if (!listing.Names.Add(child))
            {
                listing.Issues.Add(("duplicate-reader", child, "repeated listing"));
            }
        }

        return listing;
    }

    private void List(string path, string name, string? errno, byte[][]? components)
    {
        if (!session.Run(path, "readdir", f => ReadListing(f, path, name, components), out var listing, errno,
            TimeSpan.FromSeconds(limits.ListingSeconds), static result => result != null))
        {
            return;
        }

        if (listing == null)
        {
            report.Fail("limit", path, $"listing exceeds {limits.DirectoryEntries}");
            return;
        }

        report.Compare("readdir", path, true, string.Empty);
        foreach (var (kind, child, detail) in listing.Issues)
        {
            if (kind == "duplicate-reader")
            {
                _ambiguousReaderPaths.Add(child);
            }

            report.Fail(kind, child, detail);
        }

        _listings.Add(path, listing);
    }

    private void CheckLink(string path, Row entry, Row? errors, byte[][] components, ExtFileMetadata metadata)
    {
        var info = metadata.UnixInfo;
        if (Number(Get(entry, "object")) is { } inode && inode != info.Inode)
        {
            report.Fail("inode", path, $"link inode {info.Inode}, view {inode}");
            return;
        }

        Metadata(path, entry, info, metadata);
        if (Number(Get(entry, "size")) is { } length)
        {
            report.CompareAttempt("link-length", path, length == metadata.Length, $"link size {metadata.Length}, view {length}");
        }

        ExtTime(path, "mtime", Get(entry, "mtime"), metadata.LastWriteTimeUtc);
        ExtTime(path, "atime", Get(entry, "atime"), metadata.LastAccessTimeUtc);

        var errno = Get(errors, "readlink") as string;
        var target = Get(entry, "target") as string;
        byte[]? expected = null;
        if (errno == null)
        {
            // The schema carries only text. A replacement character could be a lossy projection.
            if (target == null || target.IndexOf('\ufffd') >= 0)
            {
                report.Note("unobserved", path, "missing or ambiguous link target");
                return;
            }

            try
            {
                expected = new UTF8Encoding(false, true).GetBytes(target);
            }
            catch (EncoderFallbackException)
            {
                report.Note("unobserved", path, "unrepresentable link target");
                return;
            }
        }

        if (session.Run(path, "readlink", fs => ((ExtFileSystem)fs).ReadRawLink(components), out var actual, errno)
            && expected != null)
        {
            var equal = expected.AsSpan().SequenceEqual(actual);
            report.Compare("target", path, equal, equal ? string.Empty : $"view {Hex(expected)}, read {Hex(actual)}");
        }
    }

    private static (string Type, UnixFileSystemInfo? Info, ExtFileMetadata? Metadata) Lookup(DiscFileSystem fs, string name, byte[][]? components)
    {
        if (fs is not IUnixFileSystem unix)
        {
            return ((fs.GetAttributes(name) & FileAttributes.Directory) != 0 ? "dir" : "file", null, null);
        }

        // Use lstat even for expected ordinary files. Following an unexpected link can mask a type mismatch.
        ExtFileMetadata? metadata = null;
        if (fs is ExtFileSystem ext)
        {
            metadata = components == null ? ext.GetFileInfoNoFollow(name) : ext.GetRawFileInfoNoFollow(components);
        }

        var info = metadata?.UnixInfo ?? unix.GetUnixFileInfo(name);
        return (info.FileType switch
        {
            UnixFileType.Regular => "file",
            UnixFileType.Directory => "dir",
            UnixFileType.Link => "symlink",
            UnixFileType.Character => "chardev",
            UnixFileType.Block => "blockdev",
            UnixFileType.Fifo => "fifo",
            UnixFileType.Socket => "socket",
            var other => other.ToString()
        }, info, metadata);
    }

    private void Metadata(string path, Row entry, UnixFileSystemInfo info, ExtFileMetadata? metadata)
    {
        if (Get(entry, "mode_octal") is string text)
        {
            var expected = Convert.ToInt32(text, 8) & 0xfff;
            var actual = (int)info.Permissions & 0xfff;
            report.CompareAttempt("mode", path, expected == actual, $"view {text}, read {Convert.ToString(actual, 8)}");
        }

        if (Get(entry, "owner") is Row owner && Number(Get(owner, "uid")) is { } uid && Number(Get(owner, "gid")) is { } gid)
        {
            var user = metadata?.RawUserId ?? unchecked((uint)info.UserId);
            var group = metadata?.RawGroupId ?? unchecked((uint)info.GroupId);
            report.CompareAttempt("owner", path, uid == user && gid == group, $"view {uid}:{gid}, read {user}:{group}");
        }

        if (metadata != null)
        {
            ExtTime(path, "ctime", Get(entry, "ctime"), metadata.ChangeTimeUtc);
            ExtTime(path, "btime", Get(entry, "btime"), metadata.BirthTimeUtc);
        }

        if (Number(Get(entry, "nlink")) is { } nlink)
        {
            report.CompareAttempt("nlink", path, nlink == info.LinkCount, $"view {nlink}, read {info.LinkCount}");
        }

        if (Get(entry, "ext4:rdev") is List<object?> { Count: 2 } dev && Number(dev[0]) is { } major && Number(dev[1]) is { } minor)
        {
            // Linux new_decode_dev on the raw i_block value returned by the reader.
            var raw = (uint)info.DeviceId;
            var readMajor = (raw & 0xfff00) >> 8;
            var readMinor = (raw & 0xff) | ((raw >> 12) & 0xfff00);
            report.CompareAttempt("rdev", path, readMajor == major && readMinor == minor, $"view {major}:{minor}, read {readMajor}:{readMinor}");
        }
    }

    private void ExtTime(string path, string field, object? reference, DateTime? actual, bool attempted = false)
    {
        if (reference == null)
        {
            if (field == "btime")
            {
                if (actual.HasValue)
                {
                    report.Note("unobserved", path, "btime missing reference");
                }
                else
                {
                    _absentBirthTimes++;
                }
            }

            return;
        }

        if (reference is not string iso || !TryExtTime(iso, extReference && field == "btime", out var expected, out var carried))
        {
            report.Fail("reference", path, $"{field} invalid UTC timestamp {reference}");
            return;
        }

        if (carried)
        {
            report.Note("normalized", path, $"{field} view {iso}, carried nanoseconds to {expected:O}");
        }

        if (!attempted)
        {
            report.Field(field).Attempted++;
        }

        var equal = actual == expected;
        report.Compare(field, path, equal, equal ? string.Empty :
            $"{field} view {iso}, read {actual?.ToString("O", CultureInfo.InvariantCulture) ?? "unavailable"}", "time");
    }

    // Work from the signed whole second so sub-tick fractions truncate even before 1970.
    private static bool TryExtTime(string iso, bool linuxBirth, out DateTime value, out bool carried)
    {
        value = default;
        carried = false;
        if (iso.Length < 20 || iso[^1] != 'Z' ||
            !DateTime.TryParseExact(iso[..19], "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value))
        {
            return false;
        }

        if (iso.Length == 20)
        {
            return true;
        }

        if (iso[19] != '.' || iso.Length == 21)
        {
            return false;
        }

        var digits = iso.Length - 21;
        var ticks = 0;
        for (var i = 0; i < digits; i++)
        {
            var digit = iso[20 + i] - '0';
            if (digit is < 0 or > 9)
            {
                return false;
            }

            if (i < 7)
            {
                ticks = (ticks * 10) + digit;
            }
        }

        for (var i = digits; i < 7; i++)
        {
            ticks *= 10;
        }

        // The Linux ext fixture writer can print an unnormalized 30-bit ns word for crtime.
        if (linuxBirth && digits == 10 && iso[20] == '1')
        {
            var nanos = int.Parse(iso[20..^1], CultureInfo.InvariantCulture);
            if (nanos <= 0x3fffffff)
            {
                ticks = nanos / 100;
                carried = true;
            }
        }

        if (ticks > DateTime.MaxValue.Ticks - value.Ticks)
        {
            return false;
        }

        value = value.AddTicks(ticks);
        return true;
    }

    private void Time(string path, Row entry, string field, Func<DiscFileSystem, DateTime> read)
    {
        var reference = Get(entry, field);
        if (reference == null)
        {
            return;
        }

        if (session.IsExt)
        {
            if (session.Run(path, field, read, out var value))
            {
                ExtTime(path, field, reference, value, attempted: true);
            }

            return;
        }

        // Other filesystems retain the original whole-second comparison.
        if (reference is not string iso)
        {
            return;
        }

        var dot = iso.IndexOf('.');
        var whole = dot < 0 ? iso : iso.Substring(0, dot) + "Z";
        var expected = DateTimeOffset.Parse(whole, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
        if (session.Run(path, field, read, out var actual))
        {
            report.Compare(field, path, actual.Ticks / TimeSpan.TicksPerSecond == expected.UtcDateTime.Ticks / TimeSpan.TicksPerSecond,
                $"{field} view {iso}, read {actual:O}", "time");
        }
    }

    // The fixture generator can turn any SEEK_DATA error into a final hole.
    // FIEMAP's observer-side extent limit is not a kernel mapping failure.
    private static bool HasMappingError(Row? errors)
        => Get(errors, "seek") != null ||
           Get(errors, "FS_IOC_FIEMAP") is string error && error != "OVER_65536_EXTENTS";

    private void FileData(string path, string name, Row entry, Row? errors, byte[][]? components)
    {
        var length = Number(Get(entry, "size"));
        var sameLength = false;
        if (length.HasValue)
        {
            sameLength = session.Run(path, "length", f => components == null ? f.GetFileLength(name) : ((ExtFileSystem)f).GetRawFileInfo(components).Length, out var actual)
                && report.Compare("length", path, actual == length, $"{actual}, view says {length}");
        }

        if (Get(errors, "open") is string open)
        {
            session.Run(path, "open", f =>
            {
                using var stream = Open(f, name, components);
                return true;
            }, out _, open);
            return;
        }

        if (Get(errors, "read") is string read)
        {
            // A failure opening the file cannot satisfy an expected failure during read.
            if (session.Run(path, "open", f => Open(f, name, components), out var stream))
            {
                session.Run(path, "read", _ =>
                {
                    using (stream) { stream.CopyTo(Stream.Null); }
                    return true;
                }, out _, read);
            }

            return;
        }

        if (!sameLength || !length.HasValue || Get(entry, "content") is not Row content) { return; }
        var holes = Holes(content, length.Value, session.IsExt);
        var ranges = DataRanges(length.Value, holes);
        var mappingError = HasMappingError(errors);
        if (Get(content, "sha256") is string digest)
        {
            // With an explicit seek failure the range evidence is unavailable.
            // A whole-file hole on a nonempty file with a mapping error can
            // also be the generator's fallback, without reading any data.
            if (Get(errors, "seek") != null || (mappingError && length.Value > 0 && !ranges.Any()))
            {
                report.Note("unobserved", path, "content: data-range digest unavailable after mapping error");
            }
            else if (session.Run(path, "content", f => HashDataRanges(f, name, components, ranges), out var hash))
            {
                report.Compare("content", path, hash == digest, $"SHA-256 {hash}, view says {digest}");
            }
        }

        // Preserve the independent digest and sampling operations even when mapping fails.
        if (session.IsExt && length.Value > 0 && Get(content, "holes") is List<object?>)
        {
            if (mappingError)
            {
                report.Note("unobserved", path, "hole-map: reference coverage uncertain after mapping error");
            }
            else if (session.Run(path, "hole-map", f =>
            {
                using var stream = Open(f, name, components);
                var position = stream.Position;
                var difference = CompareCoverage(length.Value, ranges, stream.Extents);
                return stream.Position != position || stream.Length != length.Value
                    ? "unexpected stream position or length after mapping"
                    : difference;
            }, out var difference))
            {
                report.Compare("hole-map", path, difference == null, difference ?? string.Empty);
            }
        }

        if (holes.Count > 0 && components != null)
        {
            report.Note("unobserved", path, "raw hole samples require component-aware probes");
            return;
        }

        if (holes.Count > 0)
        {
            var offsets = new[] { holes.First(), holes.Last() }
                .SelectMany(hole => new[] { hole.Start, hole.End - 1 }).Distinct().ToArray();
            if (mappingError)
            {
                report.Note("unobserved", path, "hole-sample: reference hole evidence uncertain after mapping error");
            }

            // Preserve isolation even for the FIEMAP observer's extent cap.
            if (extReference && (mappingError || Get(errors, "FS_IOC_FIEMAP") != null))
            {
                if (isolatedProbe is null)
                {
                    report.Note("unobserved", path, "hole reads require process isolation after mapping error or limit");
                }
                else
                {
                    isolatedProbe(path, name, offsets, mappingError);
                }
            }
            else if (mappingError)
            {
                if (session.Run(path, Ext4HoleProbe.ObservationField, f => Ext4HoleProbe.Observe(f, name, offsets), out var observation))
                {
                    report.Note(Ext4HoleProbe.ObservationField, path, observation);
                }
            }
            else if (session.Run(path, "hole-sample", f => Ext4HoleProbe.Sample(f, name, offsets), out var difference))
            {
                report.Compare("hole-sample", path, difference == null, difference ?? string.Empty);
            }
        }
    }

    /// <summary>Consume each expected interval exactly, allowing adjacent native segments.</summary>
    internal static string? CompareCoverage(long length, IEnumerable<(long Start, long End)> ranges,
        IEnumerable<StreamExtent> actual)
    {
        using var expected = ranges.GetEnumerator();
        var remaining = expected.MoveNext();
        var next = remaining ? expected.Current.Start : length;
        foreach (var extent in actual)
        {
            if (extent.Length <= 0 || extent.Start < 0 || extent.Start > length - extent.Length)
            {
                return $"invalid logical extent {extent} for length {length}";
            }

            if (!remaining || extent.Start != next || extent.Start + extent.Length > expected.Current.End)
            {
                return $"unexpected logical extent {extent} at expected offset {next}";
            }

            next += extent.Length;
            if (next == expected.Current.End)
            {
                remaining = expected.MoveNext();
                next = remaining ? expected.Current.Start : length;
            }
        }

        return remaining ? $"missing logical coverage at {next}" : null;
    }

    /// <summary>The view's holes of a file, as sorted [offset, end) pairs.</summary>
    private static List<(long Start, long End)> Holes(Row content, long length, bool strict)
    {
        var holes = new List<(long Start, long End)>();
        if (content.TryGetValue("holes", out var h) && h is List<object?> list)
        {
            foreach (var item in list)
            {
                if (item is List<object?> { Count: 2 } pair && Number(pair[0]) is { } o && Number(pair[1]) is { } l && o >= 0 && l > 0 && o <= length - l)
                {
                    if (strict && (pair[0] is not long || pair[1] is not long ||
                        (holes.Count > 0 && o < holes[^1].End)))
                    {
                        throw new InvalidDataException("Expected ordered, non-overlapping integer hole ranges");
                    }

                    holes.Add((o, o + l));
                }
                else
                {
                    throw new InvalidDataException("Invalid hole range");
                }
            }
        }

        if (!strict)
        {
            holes.Sort();
        }

        return holes;
    }

    private static long? Number(object? v) => v switch { long l => l, double d => (long)d, int i => i, _ => null };

    private static IEnumerable<(long Start, long End)> DataRanges(long length, List<(long Start, long End)> holes)
    {
        var position = 0L;
        foreach (var (start, end) in holes)
        {
            if (start > position)
            {
                yield return (position, start);
            }

            position = Math.Max(position, end);
        }

        if (position < length)
        {
            yield return (position, length);
        }
    }

    private static SparseStream Open(DiscFileSystem fs, string name, byte[][]? components)
        => components == null ? fs.OpenFile(name, FileMode.Open, FileAccess.Read) : ((ExtFileSystem)fs).OpenRawFile(components);

    /// <summary>SHA-256 of the recorded data ranges in offset order. Hole bytes are never read.</summary>
    private static string HashDataRanges(DiscFileSystem fileSystem, string path, byte[][]? components, IEnumerable<(long Start, long End)> ranges)
    {
        using var stream = Open(fileSystem, path, components);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // Empty files and complete holes still require the open and the empty digest.
        byte[]? buffer = null;
        foreach (var (start, end) in ranges)
        {
            buffer ??= new byte[64 * 1024];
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

        return BitConverter.ToString(sha.GetHashAndReset()).Replace("-", "").ToLowerInvariant();
    }
}