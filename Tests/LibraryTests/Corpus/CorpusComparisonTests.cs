using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.Streams;

namespace LibraryTests.Corpus;

/// <summary>Exercise the observer with in-memory controls and synthetic ext images.</summary>
public class CorpusComparisonTests
{
    private const string Refused = """{"volume":{"state":"refused"}}""";
    private const string Root = """
        {"volume":{"label":null}}
        {"path":"/","type":"dir"}
        """;

    private sealed class Reader(params string[] names) : InMemoryFileSystem, IUnixFileSystem
    {
        public Func<IEnumerable<string>>? RootListing { get; set; }

        public override IEnumerable<string> GetFileSystemEntries(string path) => path switch
        {
            "" => RootListing?.Invoke() ?? names,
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

        public Func<string, Stream>? OpenContent { get; set; }
        public long? ContentLength { get; set; }

        public override long GetFileLength(string path) => ContentLength ?? (path.StartsWith("sparse", StringComparison.Ordinal) ? 3 : 0);

        public override SparseStream OpenFile(string path, FileMode mode, FileAccess access)
        {
            if (OpenContent != null)
            {
                return SparseStream.FromStream(OpenContent(path), Ownership.Dispose);
            }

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

    private static string Compare(string text, Func<CorpusSession.Image> open, int differences, CorpusLimits? limits = null, bool extReference = false)
    {
        using var output = new StringWriter();
        var report = new CorpusReport(output);
        CorpusComparison.Compare(report, () => new StringReader(text), open, extReference, limits ?? CorpusLimits.Default);
        var rows = output.ToString();
        Assert.Contains($"result\t/\tdifferences={differences} ", rows);
        Assert.Equal(differences, report.Count);
        return rows;
    }

    private static CorpusSession.Image LinkReader(string target, bool damaged = false)
    {
        var image = Ext.DirectoryRecordTest.LinkImage(target, true, false);
        if (damaged)
        {
            image[8 * 4096] = 0;
        }

        var stream = new MemoryStream(image, writable: false);
        return new CorpusSession.Image(new DiscUtils.Ext.ExtFileSystem(stream), stream);
    }

    private const string LinkRoot = Root + "\n" + """{"path":"/file","type":"file"}""" + "\n";

    [Fact]
    public void CreationFallbackNeverVerifiesBirthEvenAtEpoch()
    {
        var rows = Compare(Root + "\n" + """
            {"path":"/file","type":"file","ctime":"1970-01-01T00:00:00Z","btime":"1970-01-01T00:00:00Z"}
            {"path":"/link","type":"symlink","ctime":"1970-01-01T00:00:00.000000099Z","btime":"1970-01-01T00:00:00Z","target":"gone"}
            """, () => LinkReader("gone"), 2);
        Assert.Contains("ctime available=2 attempted=2 compared=2 matched=2", rows);
        Assert.Contains("btime available=2 attempted=2 compared=2 matched=0", rows);
        Assert.Contains("time\t/link\tbtime view 1970-01-01T00:00:00Z, read unavailable", rows);
        Assert.Contains("btime absent on both sides for 1 entries", rows);
        Assert.Contains("target available=1 attempted=1 compared=1 matched=1", rows);
    }

    private static CorpusSession.Image AttributeReader(bool damaged = false)
    {
        var image = Ext.ExternalAttributeTest.CombinedImage();
        if (damaged)
        {
            image[^1] ^= 1;
        }

        var stream = new MemoryStream(image, writable: false);
        return new CorpusSession.Image(new DiscUtils.Ext.ExtFileSystem(stream), stream);
    }

    private const string AttributeView = Root + "\n" + """
        {"path":"/alias","type":"file"}
        {"path":"/other","type":"file","xattrs":{}}
        """ + "\n";

    private const string DigestA = "ca978112ca1bbdcafac231b39a23dc4da786eff8147c4e72b9807785afee48bb";

    [Fact]
    public void ListRefusalDoesNotBlockBodyGetterOrOtherObservations()
    {
        var view = AttributeView + $$$"""
            {"path":"/file","type":"file","size":1,"xattrs":{"user.b":{"bytes":1,"sha256":"{{{DigestA}}}"}} }
            """;
        var rows = Compare(view, () => AttributeReader(true), 1);
        Assert.Contains("xattrs available=2 attempted=2 compared=1 matched=1", rows);
        Assert.Contains("xattr-value available=1 attempted=1 compared=1 matched=1", rows);
        Assert.Contains("length available=1 attempted=1 compared=1 matched=1", rows);
        Assert.Contains("xattr-get\t/file\t1/62 direct stored=1", rows);
    }

    [Theory]
    [InlineData(1, DigestA, 0)]
    [InlineData(0, DigestA, 1)]
    [InlineData(1, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", 1)]
    public void ShadowedKeyAndInvalidAclAreIndependent(int length, string digest, int differences)
    {
        var view = AttributeView + $$$"""
            {"path":"/file","type":"file","xattrs":{"user.b":{"bytes":{{{length}}},"sha256":"{{{digest}}}"},"system.posix_acl_access":null},"errors":{"getxattr:system.posix_acl_access":"EINVAL"}}
            """;
        var rows = Compare(view, () => AttributeReader(), differences);
        Assert.Contains("xattr-shadow\t/file", rows);
        Assert.Contains("xattr-hidden\t/file", rows);
        Assert.Contains("xattrs available=2 attempted=2 compared=2 matched=2", rows);
        Assert.Contains("error.getxattr:system.posix_acl_access available=1 attempted=1 compared=1 matched=1", rows);
        Assert.Contains("errno.getxattr:system.posix_acl_access available=1 attempted=0", rows);
        if (differences != 0)
        {
            Assert.Contains(length == 0 ? "length mismatch" : "digest mismatch", rows);
        }
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public void ExpectedListFailureRequiresStorageRefusal(bool damaged, int differences)
    {
        var rows = Compare(AttributeView + """
            {"path":"/file","type":"file","xattrs":null,"errors":{"listxattr":"EBADMSG"}}
            """, () => AttributeReader(damaged), differences);
        Assert.Contains($"error.listxattr available=1 attempted=1 compared=1 matched={1 - differences}", rows);
    }

    [Theory]
    [InlineData("null", 0)]
    [InlineData("{}", 1)]
    [InlineData("""{"user.b":null}""", 1)]
    [InlineData("""{"user.b":{"bytes":-1,"sha256":"bad"}}""", 1)]
    [InlineData("[]", 1)]
    public void AbsentEmptyAndMalformedAttributesDiffer(string map, int differences)
    {
        var rows = Compare(AttributeView + $$"""
            {"path":"/file","type":"file","xattrs":{{map}} }
            """, () => AttributeReader(), differences);
        if (map != "null" && map != "{}")
        {
            Assert.Contains("setup\t/", rows);
        }
    }

    [Theory]
    [InlineData("EPERM")]
    [InlineData("EACCES")]
    public void AccessPolicyCannotVerifyOfflineAbsence(string error)
    {
        var rows = Compare(AttributeView + $$$"""
            {"path":"/file","type":"file","xattrs":{"user.b":null,"system.posix_acl_access":null},"errors":{"getxattr:user.b":"{{{error}}}","getxattr:system.posix_acl_access":"EINVAL"}}
            """, () => AttributeReader(), 0);
        Assert.Contains("error.getxattr:user.b available=1 attempted=1 compared=0 matched=0", rows);
        Assert.Contains("VFS policy " + error, rows);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 2)]
    public void OnlySelectedValueIntegrityCanSatisfyGetRefusal(bool corrupt, int differences)
    {
        var rows = Compare(AttributeView + """
            {"path":"/file","type":"file","xattrs":{"user.a":null,"user.b":null},"errors":{"getxattr:user.a":"EUCLEAN","getxattr:user.b":"EUCLEAN"}}
            """, () =>
        {
            var image = Ext.AttributeValueInodeTest.Image();
            if (corrupt)
            {
                image[27 * 1024] ^= 1;
            }

            var stream = new Ext.IndirectFileReadTest.LimitedImage(image)
            {
                StopAt = corrupt ? image.Length : 27 * 1024
            };
            return new CorpusSession.Image(new DiscUtils.Ext.ExtFileSystem(stream), stream);
        }, differences);
        Assert.Contains("xattrs available=2 attempted=2 compared=2 matched=2", rows);
        var count = corrupt ? 1 : 0;
        Assert.Contains($"error.getxattr:user.a available=1 attempted=1 compared={count} matched={count}", rows);
        Assert.Contains($"error.getxattr:user.b available=1 attempted=1 compared={count} matched={count}", rows);
        Assert.Contains("errno.getxattr:user.a available=1 attempted=0", rows);
    }

    [Fact]
    public void UnrelatedIoCannotSatisfyExpectedListFailure()
    {
        var rows = Compare(AttributeView + """
            {"path":"/file","type":"file","errors":{"listxattr":"EUCLEAN"}}
            """, () =>
        {
            var stream = new Ext.IndirectFileReadTest.LimitedImage(Ext.ExternalAttributeTest.CombinedImage())
            {
                StopAt = 31 * 1024
            };
            return new CorpusSession.Image(new DiscUtils.Ext.ExtFileSystem(stream), stream);
        }, 1);
        Assert.Contains("error.listxattr available=1 attempted=1 compared=0 matched=0", rows);
    }

    [Fact]
    public void TimedOutAttributeCallRetiresOwnerBeforeGet()
    {
        using var output = new StringWriter();
        var report = new CorpusReport(output);
        var opens = 0;
        using var session = new CorpusSession(report, () => AttributeReader(++opens == 1), CorpusLimits.Default);
        // Keep the worker incomplete until the timeout and subsequent reopen are
        // observed, regardless of thread scheduling on a busy CI runner.
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Assert.True(session.Open(false));
            Assert.False(session.Run("/file", "xattrs", fs =>
            {
                release.Task.GetAwaiter().GetResult();
                return ((DiscUtils.Ext.ExtFileSystem)fs).GetExtendedAttributesNoFollow("file");
            }, out _, timeout: TimeSpan.FromMilliseconds(10)));
            Assert.Contains("timeout\t/file\txattrs\tfailure", output.ToString());
            Assert.True(session.Run("/file", "xattr-value", fs =>
                ((DiscUtils.Ext.ExtFileSystem)fs).GetExtendedAttributeNoFollow("file", 2, []), out var value));
            Assert.Equal(new byte[] { 98 }, value);
            Assert.Equal(2, opens);
            Assert.Equal(0, report.Field("xattrs").Matched);
        }
        finally
        {
            release.TrySetResult(true);
        }
    }

    [Theory]
    [InlineData("unknown.a")]
    [InlineData("user.\ufffd")]
    public void UnknownAndLossyReferenceKeysCannotEarnSetCredit(string key)
    {
        var rows = Compare(AttributeView + $$$"""
            {"path":"/file","type":"file","xattrs":{"user.b":{"bytes":1,"sha256":"{{{DigestA}}}"},"system.posix_acl_access":null,"{{{key}}}":{"bytes":1,"sha256":"{{{DigestA}}}"} },"errors":{"getxattr:system.posix_acl_access":"EINVAL"}}
            """, () => AttributeReader(), 0);
        Assert.Contains("partial xattr namespace", rows);
        Assert.Contains("xattrs available=2 attempted=2 compared=1 matched=1", rows);
        Assert.Contains("xattr-value available=2 attempted=1 compared=1 matched=1", rows);
    }

    [Fact]
    public void NonExtReaderKeepsUnavailableXattrEvidence()
    {
        var rows = Compare(Root + "\n" + """{"path":"/file","type":"file","xattrs":{}}""",
            () => new(new Reader("file")), 0);
        Assert.Contains("unsupported\t/\txattrs", rows);
        Assert.Contains("xattrs available=1 attempted=0 compared=0 matched=0", rows);
    }

    [Fact]
    public void AclProjectionUsesLinuxWidthsAndIdentityMapping()
    {
        byte[] disk = [1, 0, 0, 0, 1, 0, 6, 0, 2, 0, 4, 0, 232, 3, 0, 0, 4, 0, 4, 0, 16, 0, 4, 0, 32, 0, 4, 0];
        var (value, error) = ExtAttributeComparison.ProjectAcl(disk);
        Assert.Null(error);
        Assert.Equal(new byte[]
        {
            2, 0, 0, 0, 1, 0, 6, 0, 255, 255, 255, 255, 2, 0, 4, 0, 232, 3, 0, 0,
            4, 0, 4, 0, 255, 255, 255, 255, 16, 0, 4, 0, 255, 255, 255, 255, 32, 0, 4, 0, 255, 255, 255, 255
        }, value);
        Assert.Equal("ENODATA", ExtAttributeComparison.ProjectAcl([]).Error);
        Assert.Equal("ENODATA", ExtAttributeComparison.ProjectAcl(disk.AsSpan(0, 4)).Error);
        Assert.Equal("EINVAL", ExtAttributeComparison.ProjectAcl(disk.AsSpan(0, 12)).Error);
        Assert.Equal("EINVAL", ExtAttributeComparison.ProjectAcl(disk.AsSpan(0, 27)).Error);
        disk[7] = 255;
        Assert.Equal((byte)255, ExtAttributeComparison.ProjectAcl(disk).Value?[7]);
        disk[4] = 3;
        Assert.Equal("EINVAL", ExtAttributeComparison.ProjectAcl(disk).Error);
        disk[0] = 0;
        Assert.Equal("EINVAL", ExtAttributeComparison.ProjectAcl(disk.AsSpan(0, 4)).Error);
    }

    private static CorpusSession.Image TimeReader()
    {
        var image = Ext.InodeTimeTest.Image(256);
        var file = image.AsSpan((4 * 1024) + (10 * 256), 256);
        BinaryPrimitives.WriteInt32LittleEndian(file[12..], -1);
        BinaryPrimitives.WriteUInt16LittleEndian(file[128..], 24);
        BinaryPrimitives.WriteUInt32LittleEndian(file[132..], 400);
        BinaryPrimitives.WriteUInt32LittleEndian(file[148..], 0xfffffffc);
        BinaryPrimitives.WriteUInt16LittleEndian(file[2..], ushort.MaxValue);
        BinaryPrimitives.WriteUInt16LittleEndian(file[120..], ushort.MaxValue);
        var stream = new MemoryStream(image, writable: false);
        return new CorpusSession.Image(new DiscUtils.Ext.ExtFileSystem(stream), stream);
    }

    [Fact]
    public void OnlyLinuxExtBirthCarriesTheUnnormalizedNanosecondWord()
    {
        var view = Root + "\n" + """
            {"path":"/file","type":"file","owner":{"uid":4294967295,"gid":0},"ctime":"1969-12-31T23:59:59.000000199Z","btime":"1970-01-01T00:00:00.1073741823Z"}
            {"path":"/dir","type":"dir","atime":"1970-01-01T00:00:00.0Z"}
            """;
        var rows = Compare(view, TimeReader, 0, extReference: true);
        Assert.Contains("normalized\t/file\tbtime", rows);
        Assert.Contains("ctime available=1 attempted=1 compared=1 matched=1", rows);
        Assert.Contains("owner available=1 attempted=1 compared=1 matched=1", rows);
        Assert.Contains("time\t/file\tbtime", Compare(view, TimeReader, 1));
    }

    [Fact]
    public void MetadataDifferencesAreCountedIndependently()
    {
        var rows = Compare(Root + "\n" + """
            {"path":"/file","type":"file","owner":{"uid":65534,"gid":0},"ctime":"1969-12-31T23:59:59.000000099Z","mtime":"1970-01-01T00:00:00.000000100Z"}
            {"path":"/dir","type":"dir"}
            """, TimeReader, 3);
        Assert.Contains("owner\t/file\tview 65534:0, read 4294967295:0", rows);
        Assert.Contains("ctime available=1 attempted=1 compared=1 matched=0", rows);
        Assert.Contains("mtime available=1 attempted=1 compared=1 matched=0", rows);
        Assert.Contains("btime missing reference", rows);
    }

    [Theory]
    [InlineData("1970-01-01T00:00:00.Z")]
    [InlineData("1970-01-01T00:00:00.0000000xZ")]
    [InlineData("9999-12-31T23:59:59.1000000000Z")]
    public void MalformedBirthReferenceIsNotAReaderError(string timestamp)
    {
        var rows = Compare(LinkRoot + $$"""
            {"path":"/link","type":"symlink","btime":"{{timestamp}}","target":"gone"}
            """, () => LinkReader("gone"), 1, extReference: true);
        Assert.Contains("reference\t/link\tbtime invalid", rows);
        Assert.Contains("target available=1 attempted=1 compared=1 matched=1", rows);
    }

    [Fact]
    public void InvalidTimeTypeCannotEstablishAbsenceOrBlockTheLink()
    {
        var rows = Compare(LinkRoot + """
            {"path":"/link","type":"symlink","btime":0,"target":"gone"}
            """, () => LinkReader("gone"), 1);
        Assert.Contains("reference\t/link\tbtime invalid", rows);
        Assert.Contains("btime available=1 attempted=0 compared=0 matched=0", rows);
        Assert.Contains("target available=1 attempted=1 compared=1 matched=1", rows);
    }

    [Theory]
    [InlineData("1000000000", true)]
    [InlineData("1073741824", false)]
    [InlineData("9999999999", false)]
    public void NanosecondCarryStaysWithinTheStoredRange(string fraction, bool normalized)
    {
        var view = Root + "\n" + $$"""
            {"path":"/file","type":"file","btime":"1970-01-01T00:00:00.{{fraction}}Z"}
            {"path":"/dir","type":"dir"}
            """;
        var rows = Compare(view, TimeReader, 1, extReference: true);
        Assert.Equal(normalized, rows.Contains("normalized\t/file\tbtime"));
        Assert.Contains("btime available=1 attempted=1 compared=1 matched=0", rows);
    }

    [Fact]
    public void GenericUnixReaderStillReportsChangeTimeAsUnsupported()
    {
        var rows = Compare(Root + "\n" + """
            {"path":"/file","type":"file","ctime":"1970-01-01T00:00:00Z"}
            """, () => new(new Reader("file")), 0);
        Assert.Contains("unsupported\t/\tctime", rows);
        Assert.Contains("ctime available=1 attempted=0", rows);
    }

    [Fact]
    public void LinkTargetIsIndependentOfTheReferent()
    {
        var rows = Compare(LinkRoot + """
            {"path":"/link","type":"symlink","object":14,"size":4,"target":"file","nlink":1,"mtime":"1970-01-01T00:00:00.000000099Z"}
            """, () => LinkReader("file"), 0);
        Assert.Contains("target available=1 attempted=1 compared=1 matched=1", rows);
        Assert.Contains("link-length available=1 attempted=1 compared=1 matched=1", rows);
        Assert.DoesNotContain("no lstat", rows);
    }

    [Theory]
    [InlineData("""{"path":"/link","type":"file"}""", "type")]
    [InlineData("""{"path":"/link","type":"symlink","object":11,"target":"file"}""", "inode")]
    [InlineData("""{"path":"/link","type":"symlink","target":"gone"}""", "target")]
    [InlineData("""{"path":"/link","type":"symlink","errors":{"readlink":"EIO"}}""", "unexpected-success")]
    public void LinkMismatchesRemainVisible(string entry, string kind)
    {
        var rows = Compare(LinkRoot + entry, () => LinkReader("file"), 1);
        Assert.Contains(kind + "\t/link\t", rows);
    }

    [Fact]
    public void ExpectedLinkCannotBeSatisfiedByARegularFile()
    {
        var rows = Compare(Root + "\n" + """{"path":"/link","type":"symlink","target":"file"}""",
            () => RawReader("link"u8.ToArray()), 1);
        Assert.Contains("type\t/link\t", rows);
        Assert.Contains("target available=1 attempted=0", rows);
    }

    [Fact]
    public void RawParentPreservesLinkIdentity()
    {
        var image = Ext.DirectoryRecordTest.TreeImage();
        image[(7 * 1024) + 20] = 0xff;
        Ext.DirectoryRecordTest.Link(image, 13, "gone");
        var rows = Compare(LinkRoot + """
            {"path":"/�ne","type":"dir","name_raw":"ff6e65","object":12}
            {"path":"/�ne/sub","type":"symlink","object":13,"target":"gone","ctime":"1970-01-01T00:00:00Z"}
            """, () => new(new DiscUtils.Ext.ExtFileSystem(new MemoryStream(image, writable: false))), 0);
        Assert.Contains("target available=1 attempted=1 compared=1 matched=1", rows);
        Assert.Contains("ctime available=1 attempted=1 compared=1 matched=1", rows);
    }

    [Fact]
    public void ReadLinkErrorIsNotAnInodeError()
    {
        var rows = Compare(LinkRoot + """
            {"path":"/link","type":"symlink","object":14,"size":4,"ctime":"1970-01-01T00:00:00Z","errors":{"readlink":"EIO"}}
            """, () => LinkReader("file", true), 0);
        Assert.Contains("ctime available=1 attempted=1 compared=1 matched=1", rows);
        Assert.Contains("error.readlink available=1 attempted=1 compared=1 matched=1", rows);
        Assert.Contains("link-length available=1 attempted=1 compared=1 matched=1", rows);
        Assert.DoesNotContain("error.lstat", rows);
    }

    [Fact]
    public void MissingTargetCannotProveReadLink()
    {
        var rows = Compare(LinkRoot + """{"path":"/link","type":"symlink"}""", () => LinkReader("gone"), 0);
        Assert.Contains("missing or ambiguous link target", rows);
        Assert.DoesNotContain("target available=", rows);
    }

    [Fact]
    public void TimedOutReadLinkCannotPublishAfterReopen()
    {
        using var output = new StringWriter();
        var report = new CorpusReport(output);
        var opens = 0;
        using var session = new CorpusSession(report, () => LinkReader(++opens == 1 ? "gone" : "file"), CorpusLimits.Default);
        // Keep the worker incomplete until the timeout and subsequent reopen are
        // observed, regardless of thread scheduling on a busy CI runner.
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Assert.True(session.Open(false));
            Assert.False(session.Run("/link", "readlink", fs =>
            {
                release.Task.GetAwaiter().GetResult();
                return ((DiscUtils.Ext.ExtFileSystem)fs).ReadLink("link");
            }, out _, timeout: TimeSpan.FromMilliseconds(10)));
            Assert.Contains("timeout\t/link\treadlink\tfailure", output.ToString());
            Assert.True(session.Run("/link", "readlink", fs => ((DiscUtils.Ext.ExtFileSystem)fs).ReadLink("link"), out var target));
            Assert.True(session.IsExt);
            Assert.Equal("file", target);
            Assert.Equal(2, opens);
        }
        finally
        {
            release.TrySetResult(true);
        }
    }

    private static CorpusSession.Image RawReader(params byte[][] names)
    {
        var stream = new MemoryStream(Ext.RawNameTest.Image(names), writable: false);
        return new CorpusSession.Image(new DiscUtils.Ext.ExtFileSystem(stream), stream);
    }

    [Fact]
    public void HoleMapRequiresExactOrderedCoverageButAllowsTouchingSegments()
    {
        (long Start, long End)[] ranges = [(1, 5), (7, 9)];
        Assert.Null(CorpusComparison.CompareCoverage(10, ranges, [new(1, 1), new(2, 3), new(7, 2)]));
        Assert.Null(CorpusComparison.CompareCoverage(10, [], []));
        Assert.NotNull(CorpusComparison.CompareCoverage(10, ranges, []));
        Assert.NotNull(CorpusComparison.CompareCoverage(10, [], [new(0, 1)]));
        Assert.NotNull(CorpusComparison.CompareCoverage(10, ranges, [new(1, 4), new(7, 1)]));
        Assert.NotNull(CorpusComparison.CompareCoverage(10, ranges, [new(1, 5), new(7, 2)]));
        Assert.NotNull(CorpusComparison.CompareCoverage(10, ranges, [new(7, 2), new(1, 4)]));
        Assert.NotNull(CorpusComparison.CompareCoverage(10, ranges, [new(1, 4), new(4, 1), new(7, 2)]));
        Assert.NotNull(CorpusComparison.CompareCoverage(10, ranges, [new(-1, 2)]));
        Assert.NotNull(CorpusComparison.CompareCoverage(10, ranges, [new(1, long.MaxValue)]));
        Assert.NotNull(CorpusComparison.CompareCoverage(10, ranges, [new(1, -1)]));
        Assert.NotNull(CorpusComparison.CompareCoverage(10, ranges, [new(1, 0)]));
    }

    [Fact]
    public void HoleMapMustReachTheEndOfTheIterator()
    {
        static IEnumerable<StreamExtent> Failing()
        {
            yield return new StreamExtent(0, 1);
            throw new IOException("late mapping failure");
        }

        Assert.Throws<IOException>(() => CorpusComparison.CompareCoverage(1, [(0, 1)], Failing()));
    }

    [Fact]
    public void CompleteHoleMapAndZeroSampleRemainSeparate()
    {
        var image = Ext.RawNameTest.Image("file"u8.ToArray());
        var inode = image.AsSpan((4 * 1024) + (10 * 128), 128);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[40..], 0);
        var rows = Compare(Root + "\n" + """
            {"path":"/file","type":"file","size":2,"content":{"holes":[[0,2]]}}
            """, () => new(new DiscUtils.Ext.ExtFileSystem(new MemoryStream(image, writable: false))), 0);
        Assert.Contains("hole-map available=1 attempted=1 compared=1 matched=1", rows);
        Assert.Contains("hole-sample available=1 attempted=1 compared=1 matched=1", rows);
    }

    [Fact]
    public void HoleMapRejectsUnexpectedDataAndSkipsUncertainEvidence()
    {
        var rows = Compare(Root + "\n" + """
            {"path":"/file","type":"file","size":2,"content":{"holes":[[0,2]]}}
            """, () => RawReader("file"u8.ToArray()), 2);
        Assert.Contains("hole-map available=1 attempted=1 compared=1 matched=0", rows);
        Assert.Contains("hole-sample available=1 attempted=1 compared=1 matched=0", rows);
        var uncertain = Compare(Root + "\n" + """
            {"path":"/file","type":"file","size":2,"errors":{"FS_IOC_FIEMAP":"EIO"},"content":{"holes":[[0,2]]}}
            """, () => RawReader("file"u8.ToArray()), 0);
        Assert.Contains("hole-map available=1 attempted=0 compared=0 matched=0", uncertain);
    }

    [Theory]
    [InlineData("[[0,2],[1,1]]")]
    [InlineData("[[1,1],[0,1]]")]
    [InlineData("[[1,2]]")]
    [InlineData("[[0,0]]")]
    [InlineData("[[0.5,1]]")]
    public void InvalidReferenceHolesCannotVerifyCoverage(string holes)
    {
        var rows = Compare(Root + "\n" + $$$"""
            {"path":"/file","type":"file","size":2,"content":{"holes":{{{holes}}}}}
            """, () => RawReader("file"u8.ToArray()), 1);
        Assert.Contains("setup\t/", rows);
        Assert.Contains("hole-map available=1 attempted=0", rows);
    }

    [Fact]
    public void StoredNamesDisambiguateReplacementAndSelectExactContent()
    {
        var rows = Compare(Root + "\n" + """
            {"path":"/�","type":"file","name_raw":"ff","object":11,"size":2,"content":{"holes":[],"sha256":"af2b07b1b168c37ee2c44101f232ae23e1d7d8b62e84e8798610ddedbcf63ef8"}}
            {"path":"/�","type":"file","object":12,"size":2,"content":{"sha256":"df4388d6decb090ca52180602b8c34ac36c9af6db3c878f3462b56ef7afa8e9c"}}
            {"path":"/�","type":"file","name_raw":"fe","object":13}
            {"path":"/a\\b","type":"file","object":14}
            {"path":"/a_b","type":"file","object":15}
            """, () => RawReader([255], "�"u8.ToArray(), [254], "a\\b"u8.ToArray(), "a_b"u8.ToArray()), 0);
        Assert.Contains("name_raw available=2 attempted=2 compared=2 matched=2", rows, StringComparison.Ordinal);
        Assert.Contains("content available=2 attempted=2 compared=2 matched=2", rows, StringComparison.Ordinal);
        Assert.Contains("hole-map available=1 attempted=1 compared=1 matched=1", rows);
        Assert.Contains("bytes 615c62, inode 14", rows, StringComparison.Ordinal);
        Assert.DoesNotContain("duplicate-view", rows, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("f")]
    [InlineData("FF")]
    [InlineData("zz")]
    [InlineData("61")]
    [InlineData("ff00")]
    [InlineData("2fff")]
    public void InvalidRawIdentityCannotPassByDisplay(string hex)
    {
        var rows = Compare(Root + "\n" + $$"""
            {"path":"/�","type":"file","name_raw":"{{hex}}"}
            """, () => RawReader([255]), 1);
        Assert.Contains("setup\t/", rows, StringComparison.Ordinal);
        Assert.DoesNotContain("verified\t/�", rows, StringComparison.Ordinal);
    }

    [Fact]
    public void WrongBytesWithTheSameDisplayRemainMissingAndExtra()
    {
        var rows = Compare(Root + "\n" + """
            {"path":"/�","type":"file","name_raw":"ff"}
            """, () => RawReader([254]), 2);
        Assert.Contains("missing\t/�\tfile, bytes ff", rows, StringComparison.Ordinal);
        Assert.Contains("extra\t/\tlisted by reader only, bytes fe", rows, StringComparison.Ordinal);
        Assert.DoesNotContain("verified\t/�", rows, StringComparison.Ordinal);
    }

    [Fact]
    public void RepeatedRawNamesDoNotAuthorizeDescendants()
    {
        var rows = Compare(Root + "\n" + """
            {"path":"/�","type":"dir","name_raw":"ff"}
            {"path":"/�/child","type":"file"}
            {"path":"/�","type":"dir","name_raw":"ff"}
            """, () => RawReader([255]), 0);
        Assert.Contains("duplicate-view\t/�", rows, StringComparison.Ordinal);
        Assert.Contains("blocked\t/�/child", rows, StringComparison.Ordinal);
        Assert.DoesNotContain("verified\t/�", rows, StringComparison.Ordinal);
    }

    [Fact]
    public void DistinctRawDirectoriesWithOneDisplayCannotClaimAChild()
    {
        var image = Ext.RawNameTest.Image([255], [254]);
        for (var i = 10; i <= 11; i++)
        {
            image[(4 * 1024) + (i * 128) + 1] = 0x41;
        }

        var rows = Compare(Root + "\n" + """
            {"path":"/�","type":"dir","name_raw":"ff"}
            {"path":"/�/child","type":"file"}
            {"path":"/�","type":"dir","name_raw":"fe"}
            """, () => new(new DiscUtils.Ext.ExtFileSystem(new MemoryStream(image, writable: false))), 0);
        Assert.Contains("blocked\t/�/child", rows, StringComparison.Ordinal);
        Assert.Contains("name_raw available=2 attempted=2 compared=2 matched=2", rows, StringComparison.Ordinal);
    }

    [Fact]
    public void ReopenedSessionMustUseTheNewImagesByteNamespace()
    {
        using var output = new StringWriter();
        var report = new CorpusReport(output);
        var opens = 0;
        using var session = new CorpusSession(report, () => ++opens == 1 ? RawReader([254]) : RawReader([255]), CorpusLimits.Default);
        // Keep the worker incomplete until the timeout and subsequent reopen are
        // observed, regardless of thread scheduling on a busy CI runner.
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Assert.True(session.Open(false));
            Assert.False(session.Run("/", "lstat", _ =>
            {
                release.Task.GetAwaiter().GetResult();
                return 0;
            }, out _, timeout: TimeSpan.FromMilliseconds(10)));
            Assert.Contains("timeout\t/\tlstat\tfailure", output.ToString());
            Assert.True(session.Run("/�", "lstat", fs => ((DiscUtils.Ext.ExtFileSystem)fs).GetRawFileInfo([[255]]), out var metadata));
            Assert.Equal(11, metadata.UnixInfo.Inode);
            Assert.Equal(2, opens);
        }
        finally
        {
            release.TrySetResult(true);
        }
    }

    [Fact]
    public void ListedIdentityMismatchPreventsMetadataAndContentClaims()
    {
        var rows = Compare(Root + "\n" + """
            {"path":"/?","type":"file","object":12,"size":2}
            """, () => RawReader([63]), 1);
        Assert.Contains("inode\t/?\tbytes 3f, listed 11, view 12", rows, StringComparison.Ordinal);
        Assert.DoesNotContain("presence,type", rows, StringComparison.Ordinal);
    }

    [Fact]
    public void UnsupportedReaderCannotClaimRawVerification()
    {
        var rows = Compare(Root + "\n" + """
            {"path":"/�","type":"file","name_raw":"ff"}
            """, () => new(new Reader("�")), 0);
        Assert.Contains("unsupported\t/\tname_raw", rows, StringComparison.Ordinal);
        Assert.Contains("name_raw available=1 attempted=0 compared=0 matched=0", rows, StringComparison.Ordinal);
    }

    [Fact]
    public void RawListingLimitCannotPublishAPartialResult()
    {
        var rows = Compare(Root + "\n" + """
            {"path":"/?","type":"file"}
            """, () => RawReader([63], [42]), 1, new CorpusLimits(1, 15, 5));
        Assert.Contains("limit\t/", rows, StringComparison.Ordinal);
        Assert.Contains("blocked\t/?", rows, StringComparison.Ordinal);
        Assert.DoesNotContain("extra\t/", rows, StringComparison.Ordinal);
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

    [Theory]
    [InlineData("Invalid superblock magic", "malformed-metadata", 0)]
    [InlineData("Old ext revision - not supported", "missing-capability", 1)]
    [InlineData("disk error", "unknown-io", 1)]
    public void MountRefusalsRecordCauseWithoutClaimingErrno(string message, string category, int differences)
    {
        var rows = Compare(Refused, () => throw new IOException(message), differences);
        Assert.Contains("reader-refusal\t/\topen " + category, rows);
        Assert.Contains("errno-unavailable\t/\tmount reference errno unavailable", rows);
        Assert.DoesNotContain("errno.mount available=", rows);
    }

    [Theory]
    [InlineData("Invalid extent header magic", "malformed-metadata", 0)]
    [InlineData("listing", "operation-refusal", 0)]
    [InlineData("Incompatible ext features present: Encrypt", "missing-capability", 1)]
    public void OperationRefusalsSeparateCapabilityAndErrno(string message, string category, int differences)
    {
        var rows = Compare("""
            {"volume":{"label":null}}
            {"path":"/","type":"dir","errors":{"readdir":"EIO","seek":"EUNKNOWN","FS_IOC_FIEMAP":"OVER_65536_EXTENTS"}}
            """, () => new(new Reader { RootListing = () => throw new IOException(message) }), differences);
        Assert.Contains("reader-refusal\t/\treaddir " + category, rows);
        Assert.Contains("error.readdir available=1 attempted=1 compared=" + (differences == 0 ? "1 matched=1" : "0 matched=0"), rows);
        Assert.Contains("errno.readdir available=1 attempted=0 compared=0 matched=0", rows);
        Assert.Contains("unsupported\t/\terrno.readdir", rows);
        Assert.DoesNotContain("errno.seek available=", rows);
        Assert.DoesNotContain("errno.FS_IOC_FIEMAP available=", rows);
    }

    [Fact]
    public void TypedUnsupportedOperationIsNotARefusalMatch()
    {
        var rows = Compare("""
            {"volume":{"label":null}}
            {"path":"/","type":"dir","errors":{"readdir":"EIO"}}
            """, () => new(new Reader { RootListing = () => throw new NotSupportedException() }), 1);
        Assert.Contains("reader-refusal\t/\treaddir missing-capability", rows);
        Assert.Contains("error\t/\treaddir NotSupportedException", rows);
        Assert.Contains("error.readdir available=1 attempted=1 compared=0 matched=0", rows);
        Assert.DoesNotContain("operation-refused\t/", rows);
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
    public void ListingLimitDoesNotEstablishUnexpectedSuccessForReferenceRefusal()
    {
        const string view = """
            {"volume":{"label":null}}
            {"path":"/","type":"dir","errors":{"readdir":"EIO"}}
            {"path":"/first","type":"file"}
            """;
        var rows = Compare(view, () => new(new Reader("first", "second", "third")), 1,
            CorpusLimits.Default with { DirectoryEntries = 2 });
        Assert.Contains("limit\t/\tlisting exceeds 2", rows);
        Assert.Contains("error.readdir available=1 attempted=1 compared=0 matched=0", rows);
        Assert.DoesNotContain("unexpected-success", rows);
        Assert.Contains("blocked\t/first", rows);
    }

    [Fact]
    public void ListingAtExactLimitEstablishesPresenceAndAbsence()
    {
        var rows = Compare(Root + "\n" + """
            {"path":"/first","type":"file","size":0}
            {"path":"/absent","type":"file"}
            """, () => new(new Reader("first", "extra")), 2, CorpusLimits.Default with { DirectoryEntries = 2 });
        Assert.Contains("resource-budget\t/\tdirectory entries=2, reader seconds=300, listing seconds=15", rows);
        Assert.Contains("verified\t/first\tpresence,type,length", rows);
        Assert.Contains("missing\t/absent", rows);
        Assert.Contains("extra\t/extra", rows);
        Assert.Contains("readdir available=1 attempted=1 compared=1 matched=1", rows);
        Assert.Contains("presence available=2 attempted=2 compared=2 matched=1", rows);
        Assert.DoesNotContain("limit\t/", rows);
    }

    [Fact]
    public void TruncatedListingDisposesEnumeratorAndPublishesNoPartialEvidence()
    {
        var yielded = 0;
        var disposed = false;
        IEnumerable<string> Listing()
        {
            try
            {
                foreach (var name in new[] { "first", "first", "extra" })
                {
                    yielded++;
                    yield return name;
                }

                throw new InvalidOperationException("Enumeration continued past the cap probe");
            }
            finally
            {
                disposed = true;
            }
        }

        var rows = Compare(Root + "\n" + """
            {"path":"/first","type":"file"}
            {"path":"/absent","type":"file"}
            """, () => new(new Reader { RootListing = Listing }), 1, CorpusLimits.Default with { DirectoryEntries = 2 });
        Assert.Equal(3, yielded);
        Assert.True(disposed);
        Assert.Contains("limit\t/\tlisting exceeds 2", rows);
        Assert.Contains("blocked\t/first", rows);
        Assert.Contains("blocked\t/absent", rows);
        Assert.Contains("presence available=2 attempted=0 compared=0 matched=0", rows);
        Assert.Contains("readdir available=1 attempted=1 compared=0 matched=0", rows);
        Assert.DoesNotContain("missing\t/", rows);
        Assert.DoesNotContain("extra\t/", rows);
        Assert.DoesNotContain("duplicate-reader", rows);
    }

    [Fact]
    public void CompleteListingAtCapEstablishesUnexpectedSuccessForReferenceRefusal()
    {
        var rows = Compare("""
            {"volume":{"label":null}}
            {"path":"/","type":"dir","errors":{"readdir":"EIO"}}
            """, () => new(new Reader("first", "second")), 1, CorpusLimits.Default with { DirectoryEntries = 2 });
        Assert.Contains("unexpected-success\t/\treaddir expected EIO", rows);
        Assert.Contains("error.readdir available=1 attempted=1 compared=1 matched=0", rows);
        Assert.DoesNotContain("limit\t/", rows);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ListingFailureBeforeCapRemainsOperationFailureOrRefusal(bool expectedRefusal)
    {
        var disposed = false;
        IEnumerable<string> Listing()
        {
            try
            {
                yield return "first";
                throw new IOException("late listing failure");
            }
            finally
            {
                disposed = true;
            }
        }

        var view = expectedRefusal ? """
            {"volume":{"label":null}}
            {"path":"/","type":"dir","errors":{"readdir":"EIO"}}
            """ : Root;
        var rows = Compare(view + "\n" + """
            {"path":"/first","type":"file"}
            """, () => new(new Reader { RootListing = Listing }), expectedRefusal ? 0 : 1,
            CorpusLimits.Default with { DirectoryEntries = 2 });
        Assert.True(disposed);
        Assert.Contains(expectedRefusal ? "operation-refused\t/\treaddir Linux EIO" : "error\t/\treaddir IOException: late listing failure", rows);
        Assert.Contains("blocked\t/first", rows);
        Assert.Contains("presence available=1 attempted=0 compared=0 matched=0", rows);
        Assert.DoesNotContain("limit\t/", rows);
        Assert.DoesNotContain("missing\t/", rows);
        Assert.DoesNotContain("extra\t/", rows);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ListingDeadlineOrReaderBudgetDoesNotPublishPartialListing(bool readerBudget)
    {
        using var release = new ManualResetEventSlim();
        using var disposed = new ManualResetEventSlim();
        IEnumerable<string> Listing()
        {
            try
            {
                yield return "first";
                if (!release.Wait(TimeSpan.FromSeconds(15)))
                {
                    throw new InvalidOperationException("Test release timed out");
                }

                yield return "second";
            }
            finally
            {
                disposed.Set();
            }
        }

        try
        {
            var rows = Compare(Root + "\n" + """
                {"path":"/first","type":"file"}
                """, () => new(new Reader { RootListing = Listing }), 1,
                new CorpusLimits(2, readerBudget ? 1 : 15, readerBudget ? 15 : 1));
            Assert.Contains((readerBudget ? "budget" : "timeout") + "\t/\treaddir", rows);
            Assert.Contains("blocked\t/first", rows);
            Assert.Contains("readdir available=1 attempted=1 compared=0 matched=0", rows);
            Assert.DoesNotContain("missing\t/", rows);
            Assert.DoesNotContain("extra\t/", rows);
        }
        finally
        {
            release.Set();
            Assert.True(disposed.Wait(TimeSpan.FromSeconds(15)));
        }
    }

    [Theory]
    [InlineData(0, 300, 15)]
    [InlineData(2, 0, 15)]
    [InlineData(2, 300, 0)]
    [InlineData(2, int.MaxValue, 15)]
    public void InvalidResourceLimitsAreSetupFailures(int entries, int budget, int listing)
    {
        var rows = Compare(Root, () => throw new InvalidOperationException("Reader should not open"), 1,
            new CorpusLimits(entries, budget, listing));
        Assert.Contains("setup\t/\tSystem.IO.InvalidDataException: Invalid corpus resource limits", rows);
        Assert.DoesNotContain("mount available", rows);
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
        Assert.Contains("errno.seek available=1 attempted=0 compared=0 matched=0", rows);
        Assert.Contains("errno.readdir available=2 attempted=0 compared=0 matched=0", rows);
        Assert.Contains("errno.open available=1 attempted=0 compared=0 matched=0", rows);
        Assert.Contains("errno.read available=1 attempted=0 compared=0 matched=0", rows);
    }

    private const string EmptyDigest = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    private sealed class DigestStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public List<(long Position, int Count)> Requests { get; } = [];
        public int ReadLimit { get; set; } = int.MaxValue;
        public bool FailDispose { get; set; }
        public int Disposals { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Requests.Add((Position, count));
            return base.Read(buffer, offset, Math.Min(count, ReadLimit));
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                Disposals++;
                if (FailDispose)
                {
                    throw new IOException("digest disposal");
                }
            }
        }
    }

    [Theory]
    [InlineData("open", 0)]
    [InlineData("dispose", 0)]
    [InlineData("mismatch", 1)]
    public void EmptyDigestStillObservesStreamAndContinuesAfterFailure(string failure, int compared)
    {
        var first = new DigestStream([]) { FailDispose = failure == "dispose" };
        var next = new DigestStream([]);
        var opens = new List<string>();
        var reader = new Reader("first", "next")
        {
            OpenContent = path =>
            {
                opens.Add(path);
                if (path == "next")
                {
                    return next;
                }

                return failure == "open" ? throw new IOException("digest open") : first;
            }
        };
        var expected = failure == "mismatch" ? DigestA : EmptyDigest;
        var rows = Compare(Root + "\n" + $$$"""
            {"path":"/first","type":"file","size":0,"content":{"sha256":"{{{expected}}}"}}
            {"path":"/next","type":"file","size":0,"content":{"sha256":"{{{EmptyDigest}}}"}}
            """, () => new(reader), 1);
        Assert.Equal(["first", "next"], opens);
        Assert.Empty(first.Requests);
        Assert.Empty(next.Requests);
        Assert.Equal(failure == "open" ? 0 : 1, first.Disposals);
        Assert.Equal(1, next.Disposals);
        Assert.Contains($"content available=2 attempted=2 compared={compared + 1} matched=1", rows);
        Assert.Contains("length available=2 attempted=2 compared=2 matched=2", rows);
    }

    [Fact]
    public void StoredNameWithCompleteHoleVerifiesEmptyDigestAndMapping()
    {
        var image = Ext.RawNameTest.Image([255]);
        var inode = image.AsSpan((4 * 1024) + (10 * 128), 128);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[40..], 0);
        var rows = Compare(Root + "\n" + $$$"""
            {"path":"/�","type":"file","name_raw":"ff","object":11,"size":2,"content":{"holes":[[0,2]],"sha256":"{{{EmptyDigest}}}"}}
            """, () => new(new DiscUtils.Ext.ExtFileSystem(new MemoryStream(image, writable: false))), 0);
        Assert.Contains("content available=1 attempted=1 compared=1 matched=1", rows);
        Assert.Contains("hole-map available=1 attempted=1 compared=1 matched=1", rows);
        Assert.Contains("raw hole samples require component-aware probes", rows);
    }

    // Independent sha256sum digests of the specified number of zero bytes.
    [Theory]
    [InlineData(1, "6e340b9cffb37a989ca544e6bb780a2c78901d3fb33738768511a30617afa01d")]
    [InlineData(65535, "9f797b60edaf440d5831da53c35f4d4847a2f55adc64cfe887a7bcfcd9eca495")]
    [InlineData(65536, "de2f256064a0af797747c2b97505dc0b9f3df0de4f489eac731c23ae9ca9cc31")]
    [InlineData(65537, "3266304f31be278d06c3bd3eb9aa3e00c59bedec0a890de466568b0b90b0e01f")]
    public void DigestRequestsRespectBufferAndRangeEnd(int size, string digest)
    {
        var stream = new DigestStream(new byte[size]);
        var reader = new Reader("data") { ContentLength = size, OpenContent = _ => stream };
        var rows = Compare(Root + "\n" + $$$"""
            {"path":"/data","type":"file","size":{{{size}}},"content":{"sha256":"{{{digest}}}"}}
            """, () => new(reader), 0);
        Assert.Contains("content available=1 attempted=1 compared=1 matched=1", rows);
        Assert.Equal(1, stream.Disposals);
        Assert.Equal((0L, Math.Min(size, 65536)), stream.Requests[0]);
        Assert.Equal(size > 65536 ? 2 : 1, stream.Requests.Count);
        if (size > 65536)
        {
            Assert.Equal((65536L, 1), stream.Requests[1]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DigestShortReadsRespectHolesAndPrematureEnd(bool truncated)
    {
        var digest = new DigestStream(truncated ? [0, 1] : [0, 1, 2, 0, 3, 0]) { ReadLimit = 1 };
        var sample = new DigestStream(new byte[6]);
        var opens = 0;
        var reader = new Reader("data") { ContentLength = 6, OpenContent = _ => ++opens == 1 ? digest : sample };
        var rows = Compare(Root + "\n" + """
            {"path":"/data","type":"file","size":6,"content":{"holes":[[0,1],[3,1],[5,1]],"sha256":"039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81"}}
            """, () => new(reader), truncated ? 1 : 0);
        Assert.Equal(2, opens);
        Assert.Equal(1, digest.Disposals);
        Assert.Equal(1, sample.Disposals);
        Assert.Contains("hole-sample available=1 attempted=1 compared=1 matched=1", rows);
        if (truncated)
        {
            Assert.Equal([(1L, 2), (2L, 1)], digest.Requests);
            Assert.Contains("the stream ended at 2, before 3", rows);
            Assert.Contains("content available=1 attempted=1 compared=0 matched=0", rows);
        }
        else
        {
            Assert.Equal([(1L, 2), (2L, 1), (4L, 1)], digest.Requests);
            Assert.Contains("content available=1 attempted=1 compared=1 matched=1", rows);
        }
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
    public void UnavailableIsolatedProbeCannotVerifyHoleSamples()
    {
        var rows = Compare(Root + "\n" + """
            {"path":"/sparse","type":"file","size":3,"errors":{"FS_IOC_FIEMAP":"EBADMSG"},"content":{"holes":[[0,3]]}}
            """, () => new(new Reader("sparse")), 0, extReference: true);

        Assert.Contains("unobserved\t/sparse\thole reads require process isolation", rows);
        Assert.Contains("mapping-read-probe available=1 attempted=0 compared=0 matched=0", rows);
        Assert.Contains("hole-sample available=1 attempted=0 compared=0 matched=0", rows);

        // A capped mapping is not a mapping error, but its samples still require isolation.
        var capped = Compare(Root + "\n" + """
            {"path":"/sparse","type":"file","size":3,"errors":{"FS_IOC_FIEMAP":"OVER_65536_EXTENTS"},"content":{"holes":[[1,1]]}}
            """, () => new(new Reader("sparse")), 0, extReference: true);

        Assert.Contains("unobserved\t/sparse\thole reads require process isolation", capped);
        Assert.DoesNotContain("mapping-read-probe", capped);
        Assert.Contains("hole-sample available=1 attempted=0 compared=0 matched=0", capped);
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
