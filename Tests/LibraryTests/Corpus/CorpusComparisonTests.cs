using System;
using System.Collections.Generic;
using System.IO;
using DiscUtils;
using DiscUtils.Streams;

namespace LibraryTests.Corpus;

/// <summary>Exercise the observer independently of the external corpus and the production Ext reader.</summary>
public class CorpusComparisonTests
{
    private const string Refused = """{"volume":{"state":"refused"}}""";
    private const string Root = """
        {"volume":{"label":null}}
        {"path":"/","type":"dir"}
        """;

    private sealed class Reader(params string[] names) : InMemoryFileSystem, IUnixFileSystem
    {
        public override IEnumerable<string> GetFileSystemEntries(string path) => path switch
        {
            "" => names,
            "broken" => throw new IOException("listing"),
            _ => []
        };

        public UnixFileSystemInfo GetUnixFileInfo(string path) => path switch
        {
            "" or "cycle" => new() { Inode = 2, FileType = UnixFileType.Directory },
            "broken" or "alias" or "alias2" => new() { Inode = 3, FileType = UnixFileType.Directory },
            "bad" => throw new IOException("lookup"),
            "link" => throw new InvalidOperationException("followed a link"),
            _ => new() { Inode = 4, FileType = UnixFileType.Regular }
        };

        public override long GetFileLength(string path) => path == "sparse" ? 3 : 0;

        public override SparseStream OpenFile(string path, FileMode mode, FileAccess access)
        {
            if (path == "denied") { throw new IOException("open"); }
            return SparseStream.FromStream(new MemoryStream(path == "sparse" ? [1, 0, 2] : []), Ownership.Dispose);
        }
    }

    private static string Compare(string text, Func<CorpusSession.Image> open, int differences)
    {
        using var output = new StringWriter();
        var report = new CorpusReport(output);
        CorpusFixture.Compare(report, () => new StringReader(text), open);
        var rows = output.ToString();
        Assert.Contains($"result\t/\tdifferences={differences} ", rows);
        Assert.Equal(differences, report.Count);
        return rows;
    }

    [Fact]
    public void RefusalRequiresKnownRejectionAndNeverWalks()
    {
        var match = Compare(Refused, () => throw new IOException("Invalid superblock magic"), 0);
        Assert.Contains("refused\t/\tInvalid", match);
        Assert.Contains("compared\t/\tmount\t", match);
        Assert.Contains("unexpected-open\t/", Compare(Refused, () => new(new Reader("unexpected")), 1));
        Assert.Contains("unsupported-open\t/", Compare(Refused, () => throw new IOException("Old ext revision - not supported"), 1));
        Assert.Contains("open-error\t/", Compare(Refused, () => throw new IOException("disk error"), 1));
        Assert.Contains("setup\t/", Compare(Refused, () => throw new InvalidDataException("container"), 1));
    }

    [Fact]
    public void MissingViewAndFailedOpenHaveFinalReports()
    {
        Assert.Contains("setup\t/", Compare("", () => new(new Reader()), 1));
        var rows = Compare(Root, () => throw new NotSupportedException(), 1);
        Assert.Contains("type available=1 attempted=0 compared=0 matched=0", rows);
        Assert.Contains("compared\t/\t\t", rows);
        Assert.Contains("blocked=1", rows);
    }

    [Fact]
    public void FailedListingAndLookupDoNotManufactureAbsence()
    {
        var rows = Compare(Root + "\n" + """
            {"path":"/broken","type":"dir"}
            {"path":"/broken/child","type":"file","size":1}
            {"path":"/bad","type":"file"}
            {"path":"/ok","type":"file","size":0}
            {"path":"/absent","type":"file"}
            """, () => new(new Reader("broken", "bad", "ok", "extra")), 4);
        Assert.Contains("blocked\t/broken/child", rows);
        Assert.Contains("error\t/bad\tlstat", rows);
        Assert.Contains("missing\t/absent", rows);
        Assert.Contains("extra\t/extra", rows);
        Assert.Contains("verified\t/ok\tpresence,type,length", rows);
        Assert.Contains("length available=2 attempted=1 compared=1 matched=1", rows);
    }

    [Fact]
    public void DuplicateObservationsAndAncestryAreDistinctFromSiblingAliases()
    {
        var rows = Compare(Root + "\n" + """
            {"path":"/alias","type":"dir"}
            {"path":"/alias2","type":"dir"}
            {"path":"/cycle","type":"dir"}
            {"path":"/aa","type":"file","object":27}
            {"path":"/aa","type":"file","object":27}
            """, () => new(new Reader("alias", "alias2", "cycle", "aa", "aa")), 3);
        Assert.Contains("duplicate-view\t/aa\trecord 6, object 27", rows);
        Assert.Contains("duplicate-reader\t/aa", rows);
        Assert.Contains("cycle\t/cycle", rows);
        Assert.Contains("readdir available=4 attempted=3 compared=3 matched=3", rows);
    }

    [Fact]
    public void ErrorsApplyOnlyToTheRecordedOperation()
    {
        var rows = Compare(Root + "\n" + """
            {"path":"/bad","type":"other","errors":{"lstat":"EIO","readdir":"EIO"}}
            {"path":"/broken","type":"dir","errors":{"readdir":"EIO"}}
            {"path":"/denied","type":"file","errors":{"open":"EIO"}}
            {"path":"/readable","type":"file","size":1,"errors":{"read":"EIO","seek":"EINVAL"}}
            """, () => new(new Reader("bad", "broken", "denied", "readable")), 3);
        Assert.Contains("operation-refused\t/bad\tlstat", rows);
        Assert.Contains("unexpected-success\t/bad\treaddir", rows);
        Assert.Contains("operation-refused\t/broken\treaddir", rows);
        Assert.Contains("operation-refused\t/denied\topen", rows);
        Assert.Contains("unexpected-success\t/readable\tread", rows);
        Assert.Contains("length\t/readable", rows);
        Assert.Contains("error.seek available=1 attempted=0 compared=0 matched=0", rows);
    }

    [Fact]
    public void EmptyDigestHoleSamplesAndLinkCoverageAreIndependent()
    {
        var rows = Compare(Root + "\n" + """
            {"path":"/link","type":"symlink","target":"other"}
            {"path":"/zero","type":"file","size":0,"content":{"holes":[],"sha256":"e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"}}
            {"path":"/sparse","type":"file","size":3,"content":{"holes":[[0,3]],"sha256":"e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"}}
            """, () => new(new Reader("link", "zero", "sparse")), 1);
        Assert.Contains("unobserved\t/link", rows);
        Assert.Contains("content available=2 attempted=2 compared=2 matched=2", rows);
        Assert.Contains("hole-sample available=1 attempted=1 compared=1 matched=0", rows);
        Assert.Contains("type available=4 attempted=3 compared=3 matched=3", rows);
        Assert.DoesNotContain("volume available", rows);
    }
}
