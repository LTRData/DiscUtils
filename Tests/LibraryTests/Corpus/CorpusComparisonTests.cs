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
            "ambiguous" => throw new InvalidOperationException("ambiguous path lookup"),
            "link" => throw new InvalidOperationException("followed a link"),
            _ => new() { Inode = 4, FileType = UnixFileType.Regular }
        };

        public override long GetFileLength(string path) => path.StartsWith("sparse", StringComparison.Ordinal) ? 3 : 0;

        public override SparseStream OpenFile(string path, FileMode mode, FileAccess access)
        {
            if (path is "denied" or "sparse-denied") { throw new IOException("open"); }
            if (path == "sparse-read-error")
            {
                return SparseStream.FromStream(new RefusedRead(), Ownership.Dispose);
            }

            return SparseStream.FromStream(new MemoryStream(path switch
            {
                "sparse" => [1, 0, 2],
                "sparse-zero" => [0, 0, 0],
                _ => []
            }), Ownership.Dispose);
        }
    }

    private sealed class RefusedRead() : MemoryStream(new byte[3], writable: false)
    {
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("read");
#if NETCOREAPP
        public override int Read(Span<byte> buffer) => throw new IOException("read");
#endif
        public override int ReadByte() => throw new IOException("read");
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
            """, () => new(new Reader("alias", "alias2", "cycle", "aa", "aa")), 2);
        Assert.Contains("duplicate-view\t/aa\trecord 5, object 27\tobservation", rows);
        Assert.Contains("duplicate-view\t/aa\trecord 6, object 27\tobservation", rows);
        Assert.Contains("unobserved\t/aa\tambiguous reference path", rows);
        Assert.DoesNotContain("verified\t/aa", rows);
        Assert.Contains("duplicate-reader\t/aa", rows);
        Assert.Contains("cycle\t/cycle", rows);
        Assert.Contains("readdir available=4 attempted=3 compared=3 matched=3", rows);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LateDuplicateReferenceDoesNotVerifyFirstPathOrDescendants(bool listed)
    {
        var rows = Compare(Root + "\n" + """
            {"path":"/ambiguous","type":"dir","object":27}
            {"path":"/ambiguous/child","type":"file","size":0}
            {"path":"/other","type":"file","object":4,"size":0}
            {"path":"/ambiguous","type":"file","object":28,"size":0}
            """, () => new(listed ? new Reader("ambiguous", "other") : new Reader("other")), 0);
        Assert.Contains("duplicate-view\t/ambiguous\trecord 2, object 27\tobservation", rows);
        Assert.Contains("duplicate-view\t/ambiguous\trecord 5, object 28\tobservation", rows);
        Assert.Contains("unobserved\t/ambiguous\tambiguous reference path", rows);
        Assert.Contains("blocked\t/ambiguous/child\t/ambiguous", rows);
        Assert.Contains("verified\t/other\tpresence,type,length", rows);
        Assert.Contains("presence available=4 attempted=1 compared=1 matched=1", rows);
        Assert.DoesNotContain("verified\t/ambiguous", rows);
        Assert.DoesNotContain("missing\t/ambiguous", rows);
        Assert.DoesNotContain("extra\t/ambiguous", rows);
    }

    [Fact]
    public void RepeatedPathUnderFailedListingRemainsAmbiguousAndBlocked()
    {
        var rows = Compare(Root + "\n" + """
            {"path":"/broken","type":"dir"}
            {"path":"/broken/aa","type":"file","object":27}
            {"path":"/broken/aa","type":"file","object":27}
            """, () => new(new Reader("broken")), 1);
        Assert.Contains("error\t/broken\treaddir IOException: listing", rows);
        Assert.Contains("duplicate-view\t/broken/aa\trecord 3, object 27\tobservation", rows);
        Assert.Contains("duplicate-view\t/broken/aa\trecord 4, object 27\tobservation", rows);
        Assert.Contains("blocked=2", rows);
        Assert.Contains("presence available=3 attempted=1 compared=1 matched=1", rows);
        Assert.DoesNotContain("verified\t/broken/aa", rows);
    }

    [Fact]
    public void ReaderDuplicateWithUniqueReferenceFailsWithoutVerifyingArbitraryObject()
    {
        var rows = Compare(Root + "\n" + """
            {"path":"/ambiguous","type":"file","object":27,"size":0}
            {"path":"/other","type":"file","object":4,"size":0}
            """, () => new(new Reader("ambiguous", "other", "ambiguous")), 1);
        Assert.Contains("duplicate-reader\t/ambiguous\trepeated listing\tfailure", rows);
        Assert.Contains("unobserved\t/ambiguous\tambiguous reader path", rows);
        Assert.Contains("verified\t/other\tpresence,type,length", rows);
        Assert.DoesNotContain("verified\t/ambiguous", rows);
        Assert.DoesNotContain("duplicate-view", rows);
    }

    [Fact]
    public void DistinctPathsToSameObjectAreComparedIndependently()
    {
        var rows = Compare(Root + "\n" + """
            {"path":"/aa","type":"file","object":4,"size":0}
            {"path":"/ab","type":"file","object":4,"size":0}
            """, () => new(new Reader("aa", "ab")), 0);
        Assert.Contains("verified\t/aa\tpresence,type,length", rows);
        Assert.Contains("verified\t/ab\tpresence,type,length", rows);
        Assert.Contains("presence available=2 attempted=2 compared=2 matched=2", rows);
        Assert.DoesNotContain("duplicate-view", rows);
        Assert.DoesNotContain("duplicate-reader", rows);
        Assert.DoesNotContain("unobserved", rows);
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

    [Theory]
    [InlineData("sparse", "offset 0=1, offset 2=2")]
    [InlineData("sparse-zero", "offset 0=0, offset 2=0")]
    [InlineData("sparse-denied", "IOException: open")]
    [InlineData("sparse-read-error", "IOException: read")]
    public void FailedMappingWithWholeFileHoleReportsOnlyDiagnosticReads(string name, string detail)
    {
        var rows = Compare(Root + "\n" + $$$"""
            {"path":"/{{{name}}}","type":"file","size":3,"errors":{"FS_IOC_FIEMAP":"EBADMSG"},"content":{"holes":[[0,3]],"sha256":"e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"}}
            """, () => new(new Reader(name)), 0);
        Assert.Contains("reference-error\t/" + name + "\tFS_IOC_FIEMAP EBADMSG", rows);
        Assert.Contains("mapping-read-probe\t/" + name, rows);
        Assert.Contains(detail, rows);
        Assert.Contains("content available=1 attempted=0 compared=0 matched=0", rows);
        Assert.Contains("hole-sample available=1 attempted=0 compared=0 matched=0", rows);
        Assert.Contains("mapping-read-probe available=1 attempted=1 compared=0 matched=0", rows);
        Assert.Contains("error.FS_IOC_FIEMAP available=1 attempted=0 compared=0 matched=0", rows);
        Assert.DoesNotContain("error.read available", rows);
    }

    [Fact]
    public void VerifiedDataRangesRemainComparableWhenFiemapIsCappedOrRefused()
    {
        // SHA-256 of bytes 1 and 2, outside the reported hole.
        const string digest = "a12871fee210fb8619291eaea194581cbd2531e4b23759d225f6806923f63222";
        var rows = Compare(Root + "\n" + $$$"""
            {"path":"/sparse","type":"file","size":3,"errors":{"FS_IOC_FIEMAP":"EUCLEAN"},"content":{"holes":[[1,1]],"sha256":"{{{digest}}}"}}
            """, () => new(new Reader("sparse")), 0);
        Assert.Contains("content available=1 attempted=1 compared=1 matched=1", rows);
        Assert.Contains("hole-sample available=1 attempted=0 compared=0 matched=0", rows);
        Assert.Contains("mapping-read-probe\t/sparse\toffset 1=0", rows);

        var capped = Compare(Root + "\n" + $$$"""
            {"path":"/sparse","type":"file","size":3,"errors":{"FS_IOC_FIEMAP":"OVER_65536_EXTENTS"},"content":{"holes":[[1,1]],"sha256":"{{{digest}}}"}}
            """, () => new(new Reader("sparse")), 0);
        Assert.Contains("content available=1 attempted=1 compared=1 matched=1", capped);
        Assert.Contains("hole-sample available=1 attempted=1 compared=1 matched=1", capped);
        Assert.DoesNotContain("mapping-read-probe", capped);
    }

    [Fact]
    public void MappingErrorDoesNotHideHashMismatchOrExpectedReadFailure()
    {
        const string empty = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
        var rows = Compare(Root + "\n" + $$$"""
            {"path":"/sparse","type":"file","size":3,"errors":{"FS_IOC_FIEMAP":"EUCLEAN"},"content":{"holes":[[1,1]],"sha256":"{{{empty}}}"}}
            """, () => new(new Reader("sparse")), 1);
        Assert.Contains("content\t/sparse\tSHA-256", rows);
        Assert.Contains("mapping-read-probe\t/sparse\toffset 1=0", rows);

        var read = Compare(Root + "\n" + """
            {"path":"/sparse","type":"file","size":3,"errors":{"FS_IOC_FIEMAP":"EUCLEAN","read":"EIO"},"content":null}
            """, () => new(new Reader("sparse")), 1);
        Assert.Contains("unexpected-success\t/sparse\tread expected EIO", read);
        Assert.DoesNotContain("mapping-read-probe", read);
    }

    [Fact]
    public void ExplicitSeekFailureDoesNotEstablishHashOrReadFailure()
    {
        var rows = Compare(Root + "\n" + """
            {"path":"/sparse","type":"file","size":3,"errors":{"seek":"EIO"},"content":{"holes":[[0,3]],"sha256":"e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"}}
            """, () => new(new Reader("sparse")), 0);
        Assert.Contains("content available=1 attempted=0 compared=0 matched=0", rows);
        Assert.Contains("hole-sample available=1 attempted=0 compared=0 matched=0", rows);
        Assert.Contains("mapping-read-probe\t/sparse\toffset 0=1, offset 2=2", rows);
        Assert.Contains("error.seek available=1 attempted=0 compared=0 matched=0", rows);

        var read = Compare(Root + "\n" + """
            {"path":"/sparse-read-error","type":"file","size":3,"errors":{"FS_IOC_FIEMAP":"EUCLEAN","read":"EIO"},"content":null}
            """, () => new(new Reader("sparse-read-error")), 0);
        Assert.Contains("operation-refused\t/sparse-read-error\tread Linux EIO", read);
        Assert.Contains("error.read available=1 attempted=1 compared=1 matched=1", read);
        Assert.DoesNotContain("mapping-read-probe", read);
    }

    [Fact]
    public void ZeroLengthDigestAndCompleteReferenceHoleStillCompare()
    {
        var rows = Compare(Root + "\n" + """
            {"path":"/zero","type":"file","size":0,"errors":{"FS_IOC_FIEMAP":"EUCLEAN"},"content":{"holes":[],"sha256":"e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"}}
            {"path":"/sparse-zero","type":"file","size":3,"content":{"holes":[[0,3]],"sha256":"e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"}}
            """, () => new(new Reader("zero", "sparse-zero")), 0);
        Assert.Contains("content available=2 attempted=2 compared=2 matched=2", rows);
        Assert.Contains("hole-sample available=1 attempted=1 compared=1 matched=1", rows);
        Assert.DoesNotContain("mapping-read-probe", rows);
    }

    [Fact]
    public void XattrMappingFailureDoesNotInvalidateFileData()
    {
        var rows = Compare(Root + "\n" + """
            {"path":"/sparse-zero","type":"file","size":3,"errors":{"FS_IOC_FIEMAP:xattr":"EUCLEAN"},"content":{"holes":[[0,3]],"sha256":"e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"}}
            """, () => new(new Reader("sparse-zero")), 0);
        Assert.Contains("content available=1 attempted=1 compared=1 matched=1", rows);
        Assert.Contains("hole-sample available=1 attempted=1 compared=1 matched=1", rows);
        Assert.DoesNotContain("mapping-read-probe", rows);
    }

#if NETCOREAPP
    [Theory]
    [InlineData(true, false, 0, "observation:offset 0=9", 0)]
    [InlineData(true, false, 0, "observation:IOException: checked read", 0)]
    [InlineData(true, false, 0, "unrecognized output", 1)]
    [InlineData(true, false, 1, "observation:offset 0=9", 1)]
    [InlineData(true, false, 139, "", 1)]
    [InlineData(true, true, -1, "", 1)]
    [InlineData(false, false, -1, "", 1)]
    public void DiagnosticChildMustReportCompletedObservation(bool started, bool timedOut, int exitCode, string output, int differences)
    {
        using var rows = new StringWriter();
        var report = new CorpusReport(rows);
        var field = report.Field(Ext4HoleProbe.ObservationField);
        field.Available++;
        field.Attempted++;
        Ext4HoleProbe.ReportChildResult(report, "/sparse",
            new Helpers.ChildProcessResult(started, timedOut, exitCode, output, string.Empty), observeOnly: true);
        report.Finish();
        Assert.Equal(differences, report.Count);
        Assert.Contains("mapping-read-probe available=1 attempted=1 compared=0 matched=0", rows.ToString());
        if (differences == 0)
        {
            Assert.Contains("mapping-read-probe\t/sparse\t" + output.Substring("observation:".Length), rows.ToString());
        }
    }
#endif
}
