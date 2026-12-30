using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using CorpusTests.SelfTests;
using DiscUtils.Ext;
using LibraryTests.Corpus;
using Xunit;

namespace CorpusTests.Ext4;

/// <summary>
/// A 4 MiB image made with mke2fs 1.47.2 -b 4096 -O ^has_journal -d, checked with e2fsck -fn.
/// debugfs linked alias to dangling (inode 17). The long link uses inode 23 and data block 13.
/// No volume mount or external corpus is required.
/// </summary>
public sealed class RawWalkTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SparseObservationCombinesGapsAndUnwrittenData(bool readFirst)
    {
        const int block = 4096;
        const string path = "/dir/child";
        var bytes = Image();
        // Inode 19 after debugfs 1.47.2 fallocate /dir/child 2 3 and set_inode_field /dir/child size 8193.
        var inode = bytes.AsSpan((35 * block) + 512, 256);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[4..], 8193);
        inode[28] = 24;
        inode[42] = 2;
        inode[64] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(inode[68..], 0x8002);
        inode[72] = 23;
        BinaryPrimitives.WriteUInt16LittleEndian(inode[124..], 0x541c);
        BinaryPrimitives.WriteUInt16LittleEndian(inode[130..], 0xf126);

        // Initialized zero data, a gap, then unwritten blocks with nonzero backing bytes.
        bytes.AsSpan(12 * block, block).Clear();
        bytes.AsSpan(23 * block, 2 * block).Fill(0xab);

        using var disk = new MemoryStream(bytes, writable: false);
        using var fs = new ExtFileSystem(disk);
        using (var stream = fs.OpenRawFile(["dir"u8.ToArray(), "child"u8.ToArray()]))
        {
            var buffer = new byte[8193];
            if (readFirst)
            {
                stream.ReadExactly(buffer);
                Assert.Equal(new byte[8193], buffer);
            }

            stream.Position = 37;
            var data = Assert.Single(stream.Extents);
            Assert.Equal((0L, (long)block), (data.Start, data.Length));
            Assert.Equal(1, Assert.Single(stream.GetExtentsInRange(block - 1, 3)).Length);
            Assert.Empty(stream.GetExtentsInRange(block, block + 1));
            Assert.Equal(37, stream.Position);

            stream.Position = 0;
            Array.Fill(buffer, (byte)1);
            await stream.ReadExactlyAsync(buffer);
            Assert.Equal(new byte[8193], buffer);
        }

        var rows = WalkImage(fs, []);

        var child = One(rows, path);
        Assert.Equal("[[4096,4097]]", child["content"]?["holes"]?.ToJsonString());
        Assert.Equal(Digest(new string('\0', 8193)), Hash(child));
        Assert.Equal("[]", One(rows, @"/back\slash")["content"]?["holes"]?.ToJsonString());
        Assert.Null(One(rows, "/dangling")["content"]);
    }

    [Fact]
    public void NoFollowMetadataPreservesUnsignedOwnersAndDistinguishesBirthFromChange()
    {
        var rows = Walk(bytes =>
        {
            // Reproduce debugfs 1.47.2 set_inode_field edits and the resulting checksums.
            var link = bytes.AsSpan(35 * 4096, 256); // Inode 17, also listed as alias.
            BinaryPrimitives.WriteUInt16LittleEndian(link[2..], 0xffff);
            BinaryPrimitives.WriteUInt16LittleEndian(link[24..], 1);
            BinaryPrimitives.WriteUInt16LittleEndian(link[120..], 0xffff);
            BinaryPrimitives.WriteUInt16LittleEndian(link[122..], 0x8000);
            BinaryPrimitives.WriteInt32LittleEndian(link[8..], -1);
            BinaryPrimitives.WriteInt32LittleEndian(link[12..], 2);
            BinaryPrimitives.WriteInt32LittleEndian(link[16..], 1);
            BinaryPrimitives.WriteUInt32LittleEndian(link[132..], 0xfffffffc); // 1,073,741,823 ns
            BinaryPrimitives.WriteUInt32LittleEndian(link[136..], (101 << 2) | 1);
            BinaryPrimitives.WriteUInt32LittleEndian(link[140..], 99 << 2);
            link[144..152].Clear();
            BinaryPrimitives.WriteUInt16LittleEndian(link[124..], 0xc340);
            BinaryPrimitives.WriteUInt16LittleEndian(link[130..], 0x111e);

            var directory = bytes.AsSpan((35 * 4096) + 256, 256);
            // Undeclared birth bytes remain in inode 18, outside i_extra_isize.
            BinaryPrimitives.WriteUInt16LittleEndian(directory[128..], 0);
            BinaryPrimitives.WriteUInt16LittleEndian(directory[124..], 0x9cf0);
        });

        foreach (var link in new[] { One(rows, "/dangling"), One(rows, "/alias") })
        {
            Assert.Equal(uint.MaxValue, (uint)link["owner"]!["uid"]!);
            Assert.Equal(0x80000001u, (uint)link["owner"]!["gid"]!);
            Assert.Equal("1969-12-31T23:59:59.000000000Z", (string?)link["atime"]);
            Assert.Equal("2106-02-07T06:28:17.000000100Z", (string?)link["mtime"]);
            Assert.Equal("1970-01-01T00:00:03.073741800Z", (string?)link["ctime"]);
            Assert.Equal("1970-01-01T00:00:00.000000000Z", (string?)link["btime"]);
        }

        var dir = One(rows, "/dir");
        Assert.NotNull(dir["ctime"]);
        Assert.True(dir.ContainsKey("btime"));
        Assert.Null(dir["btime"]);
        Assert.NotNull(One(rows, "/")["ctime"]);
        Assert.NotNull(One(rows, "/dir/child")["btime"]);
    }

    [Theory]
    [InlineData("mtime")]
    [InlineData("atime")]
    [InlineData("ctime")]
    [InlineData("btime")]
    public void JudgeComparesEveryTimestampAtTickPrecision(string field)
    {
        using var made = new TemporarySet();
        var fixture = made.Add("ticks", "{'open':'ok','cases':[]}",
            [TemporarySet.Volume, $"{{'path':'/a','{field}':'1970-01-01T00:00:00.000000199Z'}}"]);
        var format = new Ext4Format();
        Verdict Compare(string? value)
        {
            var row = new JsonObject { ["path"] = "/a", [field] = value };
            var answer = new Answer(true, null, [TemporarySet.Json(TemporarySet.Volume), row], [], true, 1);
            return Assert.Single(Judge.Of(format, fixture, answer).Cases).Verdict;
        }

        Assert.Equal(Verdict.Right, Compare("1970-01-01T00:00:00.000000100Z"));
        Assert.Equal(Verdict.Wrong, Compare("1970-01-01T00:00:00.000000200Z"));
        Assert.Equal(Verdict.Wrong, Compare(null));
    }

    [Fact]
    public void NamesStayDistinctEvenWithIdenticalDisplayPaths()
    {
        var rows = Walk();
        Assert.Equal(Digest("good"), Hash(One(rows, @"/back\slash")));
        Assert.Equal(Digest("other"), Hash(One(rows, "/back_slash")));
        Assert.Equal(Digest("Z"), Hash(One(rows, "/tab\tand\nnewline")));
        Assert.Equal(Digest("full"), Hash(One(rows, "/" + new string('0', 254) + "1")));
        var same = rows.Where(r => Judge.PathOf(r) == "/\uFFFD").ToArray();
        Assert.Equal(3, same.Length);
        Assert.Equal(["80", "ff"], same.Where(r => r.ContainsKey("name_raw")).Select(r => (string?)r["name_raw"]).Order());
        Assert.Equal(Digest("D"), Hash(Assert.Single(same, r => !r.ContainsKey("name_raw"))));
        Assert.Equal([Digest("A"), Digest("B")], rows.Where(r => Judge.PathOf(r) == "/\uFFFD/child").Select(Hash));
    }

    [Fact]
    public void LinksGiveTheirOwnInodeAndBytesWithoutEnteringTargets()
    {
        var rows = Walk();
        Assert.Equal("dir", (string?)One(rows, "/directory")["target"]);
        Assert.Equal(20, (long)One(rows, "/directory")["object"]!);
        Assert.Equal(".", (string?)One(rows, "/cycle")["target"]);
        Assert.Equal("self", (string?)One(rows, "/self")["target"]);
        Assert.DoesNotContain(rows, r => Judge.PathOf(r).StartsWith("/directory/", StringComparison.Ordinal));
        Assert.Equal(Digest("C"), Hash(One(rows, "/dir/child")));
        foreach (var path in new[] { "/dangling", "/alias" })
        {
            var link = One(rows, path);
            Assert.Equal(17, (long)link["object"]!);
            Assert.Equal("../missing", (string?)link["target"]);
        }

        var invalid = One(rows, "/invalid");
        Assert.Equal("/dir/./../x\\\uFFFD", (string?)invalid["target"]);
        Assert.Equal("2f6469722f2e2f2e2e2f785cff", (string?)invalid["target_raw"]);
        Assert.Equal(13, (long)invalid["size"]!);
        foreach (var (name, size) in new[] { ("fast", 59), ("slow", 60), ("long", 100), ("longest", 4095) })
        {
            var link = One(rows, "/" + name);
            Assert.Equal("symlink", (string?)link["type"]);
            Assert.Equal(size, (long)link["size"]!);
            Assert.Equal(new string('0', size - 1) + "1", (string?)link["target"]);
            Assert.False(link.ContainsKey("target_raw"));
            Assert.False(link.ContainsKey("content"));
        }
    }

    [Fact]
    public void LinkTargetIsComparedEvenIfEverythingElseAgrees()
    {
        var actual = One(Walk(), "/invalid");
        Assert.DoesNotContain(new Ext4Format().Gaps, g => g.Field == "target");
        var expected = actual.DeepClone().AsObject();
        expected["target"] = "different";
        var check = Guide.Check(TemporarySet.Json("{'open':'ok','cases':[]}"),
            [TemporarySet.Json(TemporarySet.Volume), expected], [TemporarySet.Json(TemporarySet.Volume), actual]);
        Assert.Equal("target", Assert.Single(check.Wrong).Field);
    }

    [Fact]
    public void AmbiguousRetryKeepsBothRawNamesAndSkipsBothLookups()
    {
        var rows = Walk(skip: [new("hang", "lstat", "/\uFFFD", "stalled")]);
        var skipped = rows.Where(r => Judge.PathOf(r) == "/\uFFFD").ToArray();
        Assert.Equal(3, skipped.Length);
        Assert.All(skipped, r => Assert.NotNull(r["errors"]?["lstat"]));
        Assert.Equal(["80", "ff"], skipped.Where(r => r.ContainsKey("name_raw")).Select(r => (string?)r["name_raw"]).Order());
        Assert.DoesNotContain(rows, r => Judge.PathOf(r) == "/\uFFFD/child");
    }

    [Theory]
    [InlineData(6)]
    [InlineData(7)]
    public void EqualDisplaysKeepEveryRawOccurrence(int count)
    {
        var rows = Enumerable.Range(0, count).Select(i => new JsonObject
        {
            ["path"] = "/\uFFFD", ["type"] = "file", ["name_raw"] = (128 + i).ToString("x2")
        }).ToArray();
        var check = Guide.Check(TemporarySet.Json("{'open':'ok','cases':[]}"),
            [TemporarySet.Json(TemporarySet.Volume), .. rows], [TemporarySet.Json(TemporarySet.Volume), .. rows.Reverse()]);
        Assert.Equal(count == 6 ? 0 : 6, check.Wrong.Count);
    }

    [Fact]
    public void AttributeDisplayReservesLiteralNamesAndOrdersByScalar()
    {
        var trace = new OperationDiagnostics();
        var keys = Ext4Attributes.Visible(
        [
            (1, [0xff]), (1, [0xfe]), (1, [0xff]),
            (1, "� [757365722efe]"u8.ToArray()), (1, "�"u8.ToArray()),
            (1, "😀"u8.ToArray()), (1, "\ue000"u8.ToArray()),
            (7, "data"u8.ToArray()), (5, [1]), (11, [2]), (12, [3])
        ], trace);
        Assert.Equal(["user.\ue000", "user.�", "user.� [757365722efe]", "user.� [757365722efe] [757365722efe]",
            "user.� [757365722eff]", "user.😀"], keys.Select(k => k.Display));
        Assert.Null(keys[2].Raw);
        Assert.Equal("757365722efe", keys[3].Raw);
        Assert.Equal(new byte[] { 0xff }, keys[4].Suffix);
        Assert.Equal(1, trace.Decisions["duplicateAttribute"]);
        Assert.Equal(3, trace.Decisions["hiddenAttribute"]);
        Assert.Equal(1, trace.Decisions["unsupportedAttribute"]);
        Assert.Throws<InvalidDataException>(() => Ext4Attributes.Visible([(0, "user.a"u8.ToArray()), (1, [97])], null));
    }

    [Fact]
    public void AttributeNamespacesIncludeCorrectedNonstandardNames()
    {
        var keys = Ext4Attributes.Visible(
        [
            (0, "n3"u8.ToArray()), (1, []), (2, []), (3, []), (4, [97]), (6, [97]),
            (7, "foo"u8.ToArray()), (8, []), (10, [97])
        ], null);
        Assert.Equal(["gnu.a", "n3", "security.a", "system.foo", "system.posix_acl_access",
            "system.posix_acl_default", "system.richacl", "trusted.a", "user."], keys.Select(k => k.Display));
    }

    [Theory]
    [InlineData("01000000", "02000000")]
    [InlineData("010000000100070002000600feffffff040005001000050020000000",
        "0200000001000700ffffffff02000600feffffff04000500ffffffff10000500ffffffff20000000ffffffff")]
    public void CompactAclExpandsToUserBytes(string stored, string expected)
    {
        var (value, error) = ExtAclProjection.Project(Convert.FromHexString(stored), includeEmptyHeader: true);
        Assert.Null(error);
        Assert.Equal(Convert.FromHexString(expected), value);
    }

    [Theory]
    [InlineData("", "ENODATA")]
    [InlineData("02000000", "EINVAL")]
    [InlineData("0100000003000000", "EINVAL")]
    [InlineData("0100000002000100", "EINVAL")]
    [InlineData("010000000100", "EINVAL")]
    public void InvalidAclDoesNotPublishPartialBytes(string stored, string expected)
    {
        var (value, error) = ExtAclProjection.Project(Convert.FromHexString(stored), includeEmptyHeader: true);
        Assert.Equal(expected, error);
        Assert.Null(value);
    }

    [Fact]
    public void ListAndGetFailuresLeaveOtherOperationsIntact()
    {
        var rows = Walk(WithAttributes, new("hang", "listxattr", "/", "stalled"),
            new("crash", "getxattr:user.first", "/dangling", "interrupted"));
        var root = One(rows, "/");
        Assert.NotNull(root["errors"]?["listxattr"]);
        Assert.Null(root["xattrs"]);
        var link = One(rows, "/dangling");
        Assert.NotNull(link["errors"]?["getxattr:user.first"]);
        var attributes = Assert.IsType<JsonObject>(link["xattrs"]);
        Assert.True(attributes.ContainsKey("user.first"));
        Assert.Null(attributes["user.first"]);
        Assert.Equal(Digest("def"), (string?)attributes["user.second"]?["sha256"]);
        Assert.Equal(0, (int?)attributes["trusted.empty"]?["bytes"]);
        Assert.Equal(Digest(""), (string?)attributes["trusted.empty"]?["sha256"]);
        Assert.Equal("../missing", (string?)link["target"]);
        Assert.Equal(Digest("abc"), (string?)One(rows, "/alias")["xattrs"]?["user.first"]?["sha256"]);
        Assert.Empty(Assert.IsType<JsonObject>(One(rows, "/self")["xattrs"]));
    }

    [Fact]
    public void NoFollowAttributesAreIndependentOfReadlinkAndHints()
    {
        var rows = Walk(WithAttributes, new ReadEvent("hang", "readlink", "/dangling", "stalled"));
        Assert.Empty(new Ext4Format().Gaps);
        Assert.Equal(Digest("data"), (string?)One(rows, "/")["xattrs"]?["user.root"]?["sha256"]);
        var link = One(rows, "/dangling");
        Assert.NotNull(link["errors"]?["readlink"]);
        Assert.Equal(Digest("abc"), (string?)link["xattrs"]?["user.first"]?["sha256"]);
    }

    // debugfs 1.47.2 ea_set on root and dangling (also listed as alias).
    // Copy both checksum halves and the body from offset 124 of each inode.
    private static void WithAttributes(byte[] bytes)
    {
        Convert.FromHexString(
            "8374000020000e3a00000000000000000000000061d9316b000000000000000000000000000002ea04015800" +
            "000000000400000000000000726f6f7400000000000000000000000000000000000000000000000000000000" +
            "0000000000000000000000000000000000000000000000000000000000000000000000000000000064617461").CopyTo(bytes, 139520 + 124);
        Convert.FromHexString(
            "13ba0000200016b200000000000000000000000061d9316b000000000000000000000000000002ea05015800" +
            "0000000003000000000000006669727374000000060154000000000003000000000000007365636f6e640000" +
            "05045400000000000000000000000000656d7074790000000000000000000000000000006465660061626300").CopyTo(bytes, 143360 + 124);
    }

    [Fact]
    public void RetrySkipsOnlyTheInterruptedOperation()
    {
        var rows = Walk(skip: [new("hang", "readlink", "/dangling", "stalled")]);
        var skipped = One(rows, "/dangling");
        Assert.NotNull(skipped["errors"]?["readlink"]);
        Assert.Equal("symlink", (string?)skipped["type"]);
        Assert.False(skipped.ContainsKey("target"));
        Assert.Equal("../missing", (string?)One(rows, "/alias")["target"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailureKeepsTheCorrectOperationAndOtherEntries(bool inode)
    {
        // Break the inode checksum or put a NUL inside the nonresident link.
        var rows = Walk(bytes => bytes[inode ? (35 * 4096) + 0x600 : (13 * 4096) + 4] = 0);
        var bad = One(rows, "/long");
        Assert.NotNull(bad["errors"]?[inode ? "lstat" : "readlink"]);
        Assert.Equal(!inode, bad.ContainsKey("object"));
        Assert.Equal(!inode, bad.ContainsKey("xattrs"));
        Assert.Equal(!inode, bad.ContainsKey("ctime"));
        Assert.Equal(!inode, bad.ContainsKey("btime"));
        Assert.False(bad.ContainsKey("target"));
        Assert.Equal("self", (string?)One(rows, "/self")["target"]);
    }

    private static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string? Hash(JsonObject row) => (string?)row["content"]?["sha256"];

    private static JsonObject One(IEnumerable<JsonObject> rows, string path) => Assert.Single(rows, r => Judge.PathOf(r) == path);

    private static byte[] Image()
    {
        using var compressed = typeof(RawWalkTests).Assembly.GetManifestResourceStream("raw.img.gz") ?? throw new InvalidDataException();
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        var bytes = new byte[4 << 20];
        gzip.ReadExactly(bytes);
        return bytes;
    }

    private static JsonObject[] Walk(Action<byte[]>? damage = null, params ReadEvent[] skip)
    {
        var bytes = Image();
        damage?.Invoke(bytes);
        using var disk = new MemoryStream(bytes, writable: false);
        using var fs = new ExtFileSystem(disk);
        return WalkImage(fs, skip);
    }

    private static JsonObject[] WalkImage(ExtFileSystem fs, ReadEvent[] skip)
    {
        using var made = new TemporarySet();
        // An incorrect hint must never prevent actual descent.
        var fixture = made.Add("raw", "{'open':'ok','cases':[]}", [TemporarySet.Volume, "{'path':'/dir','type':'symlink'}"]);
        using var output = new StringWriter();
        var format = new Ext4Format();
        var into = new Observation(format, fixture, skip, output);
        format.Walk(fs, fixture, into);
        into.WriteCurrent();
        return [.. output.ToString().Split('\n').Where(line => line.StartsWith('{')).Skip(1).Select(line => JsonNode.Parse(line)!.AsObject())];
    }
}
