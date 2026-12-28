using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CorpusTests.SelfTests;
using DiscUtils.Ext;
using Xunit;

namespace CorpusTests.Ext4;

/// <summary>
/// A 4 MiB image made with mke2fs 1.47.2 -b 4096 -O ^has_journal -d, checked with e2fsck -fn.
/// debugfs linked alias to dangling (inode 17). The long link uses inode 23 and data block 13.
/// No volume mount or external corpus is required.
/// </summary>
public sealed class RawWalkTests
{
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
        Assert.False(bad.ContainsKey("target"));
        Assert.Equal("self", (string?)One(rows, "/self")["target"]);
    }

    private static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string? Hash(JsonObject row) => (string?)row["content"]?["sha256"];

    private static JsonObject One(IEnumerable<JsonObject> rows, string path) => Assert.Single(rows, r => Judge.PathOf(r) == path);

    private static JsonObject[] Walk(Action<byte[]>? damage = null, params ReadEvent[] skip)
    {
        using var made = new TemporarySet();
        // An incorrect hint must never prevent actual descent.
        var fixture = made.Add("raw", "{'open':'ok','cases':[]}", [TemporarySet.Volume, "{'path':'/dir','type':'symlink'}"]);
        using var compressed = typeof(RawWalkTests).Assembly.GetManifestResourceStream("raw.img.gz") ?? throw new InvalidDataException();
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        var bytes = new byte[4 << 20];
        gzip.ReadExactly(bytes);
        damage?.Invoke(bytes);
        using var disk = new MemoryStream(bytes, writable: false);
        using var fs = new ExtFileSystem(disk);
        using var output = new StringWriter();
        var format = new Ext4Format();
        var into = new Observation(format, fixture, skip, output);
        format.Walk(fs, into);
        into.WriteCurrent();
        return [.. output.ToString().Split('\n').Where(line => line.StartsWith('{')).Skip(1).Select(line => JsonNode.Parse(line)!.AsObject())];
    }
}
