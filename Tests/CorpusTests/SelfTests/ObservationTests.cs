using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DiscUtils.Streams;
using Xunit;

namespace CorpusTests.SelfTests;

public sealed class ObservationTests : IDisposable
{
    private readonly TemporarySet _made = new();

    public void Dispose() => _made.Dispose();

    [Fact]
    public void WhatIsUndefinedIsNotReadAndHolesHaveToBeZero()
    {
        var disk = new ThrowingStream("abc\0\0\0\0defXXghi"u8.ToArray(), 10, 2);

        var line = Hash(disk, "{'sha256':'?','holes':[[3,4]],'ranges':[{'offset':10,'length':2,'kind':'undefined'}]}");

        Assert.Null(line["errors"]);
        Assert.Equal(Sha("abcdefghi"), (string?)line["content"]!["sha256"]);
    }

    [Fact]
    public void AByteInAHoleThatIsNotZeroIsTold()
    {
        var line = Hash(new MemoryStream("abc\0\0x\0def"u8.ToArray()), "{'sha256':'?','holes':[[3,4]]}");
        Assert.Equal("the byte at 5 in a hole is not zero", (string?)line["content"]!["sha256"]);
    }

    [Fact]
    public void ContentThatEndsEarlyIsTold()
    {
        var line = Hash(new MemoryStream("abc"u8.ToArray()), "{'sha256':'?','holes':[]}", size: 5);
        Assert.Equal("the content ends early", (string?)line["content"]!["sha256"]);
    }

    [Fact]
    public void ASizeBeyondEveryNumberIsNoHint()
    {
        var fixture = _made.Add("a", "{'open':'ok','cases':[]}", [TemporarySet.Volume, "{'path':'/a','type':'file','size':99999999999999999999}"]);
        Assert.Null(new Observation(new SelfTestFormat(), fixture, [], new StringWriter()).Expected.Single().Size);
    }

    [Fact]
    public void EachSetOfHolesHasItsHash()
    {
        var line = Hash(new MemoryStream("\0bc"u8.ToArray()), "{'sha256':'?','holes':[]}",
            right: "{'path':'/a','field':'content','value':{'sha256':'?','holes':[[0,1]]}}");
        Assert.Equal([Sha("\0bc"), Sha("bc")], line["content"]!["by_holes"]!.AsArray().Select(h => (string)h!["sha256"]!));
    }

    [Fact]
    public void OfTwoAnswersWithTheSameHolesTheHashOfTheRightOneIsGiven()
    {
        var line = Hash(new MemoryStream("abc"u8.ToArray()), $"{{'sha256':'{Sha("xbc")}','holes':[]}}",
            right: $"{{'path':'/a','field':'content','value':{{'sha256':'{Sha("bc")}','holes':[],'ranges':[{{'offset':0,'length':1,'kind':'undefined'}}]}}}}");
        Assert.Equal(Sha("bc"), (string?)line["content"]!["sha256"]);
    }

    [Fact]
    public void AReadThatThrowsIsAnErrorOfTheObject()
    {
        var line = Hash(new ThrowingStream("abcdef"u8.ToArray(), 2, 1), "{'sha256':'?','holes':[]}");
        Assert.Null(line["content"]);
        Assert.StartsWith("IOException", (string?)line["errors"]!["read"], StringComparison.Ordinal);
    }

    [Fact]
    public void TimesAreCutToWhatTheReaderCanGive()
    {
        const string line = "{'path':'/a','mtime':'2001-02-03T04:05:06.123456789Z','atime':'2001-02-03T04:05:06.123456789Z','btime':'@-99999999999.000000000'}";
        var fixture = _made.Add("a", $"{{'open':'ok','cases':[],'right':[{{'path':'/a','field':'mtime','value':'2001-02-03T04:05:06.123456799Z'}}]}}",
            [TemporarySet.Volume, line]);

        var (expect, listing, _, _) = Judge.Prepare(new SelfTestFormat(), new SelfTestFormat().Gaps, fixture.Expect, fixture.ReadListing());

        Assert.Equal("2001-02-03T04:05:06.123456700Z", (string?)listing[1]["mtime"]);
        Assert.Equal("2001-02-03T04:05:06.123456700Z", (string?)expect["right"]![0]!["value"]);
        Assert.Equal("2001-02-03T04:05:06.000000000Z", (string?)listing[1]["atime"]);
        Assert.Equal("@-99999999999.000000000", (string?)listing[1]["btime"]);
        Assert.Equal("2001-02-03T04:05:06.123456700Z", Observation.Time(new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc).AddTicks(1234567)));
    }

    [Theory]
    [InlineData("1969-12-31T23:59:59.999999999Z", "1969-12-31T23:59:59.999999900Z")]
    [InlineData("1969-12-31T23:59:59.1000000000Z", "1970-01-01T00:00:00.000000000Z")]
    [InlineData("2026-12-13T15:20:35.1073741823Z", "2026-12-13T15:20:36.073741800Z")]
    [InlineData("2000-02-28T23:59:58.2123456789Z", "2000-02-29T00:00:00.123456700Z")]
    [InlineData("9999-12-31T23:59:59.1000000000Z", null)]
    [InlineData("2001-02-29T23:59:59.1000000000Z", null)]
    [InlineData("2001-02-28T23:59:59.0123456789Z", null)]
    [InlineData("@-99999999999.1073741823", null)]
    public void TenDigitsRepresentAnAdditiveNanosecondCount(string value, string? normalized)
    {
        var line = new JsonObject { ["path"] = "/a", ["btime"] = value };
        var (_, listing, _, _) = Judge.Prepare(new SelfTestFormat(), [],
            TemporarySet.Json("{'cases':[]}"), [TemporarySet.Json(TemporarySet.Volume), line]);
        Assert.Equal(normalized ?? value, (string?)listing[1]["btime"]);
    }

    [Fact]
    public void ReaderAndReferenceUseTheSameNanosecondCarry()
    {
        var fixture = _made.Add("carry", "{'open':'ok','cases':[]}",
            [TemporarySet.Volume, "{'path':'/a','ctime':'1970-01-01T00:00:00.000000000Z'}"]);
        var row = TemporarySet.Json("{'path':'/a','ctime':'1969-12-31T23:59:59.1000000001Z'}");
        var answer = new Answer(true, null, [TemporarySet.Json(TemporarySet.Volume), row], [], true, 1);
        Assert.Equal(Verdict.Right, Assert.Single(Judge.Of(new SelfTestFormat(), fixture, answer).Cases).Verdict);
    }

    [Fact]
    public void CarryPrecedesPrecisionInCorrectionsAndLenientLines()
    {
        var expect = TemporarySet.Json("""
            {'right':[{'path':'/a','field':'atime','value':'2001-01-01T00:00:00.1073741823Z'}],
             'cases':[{'id':'A','paths':['/a'],'lenient':[{'path':'/a','line':{'mtime':'2001-01-01T00:00:00.1073741823Z'}}]}]}
            """);
        var (prepared, _, _, _) = Judge.Prepare(new SelfTestFormat(),
            [new("atime", "seconds", TimeSpan.FromSeconds(1)), new("mtime", "milliseconds", TimeSpan.FromMilliseconds(1))],
            expect, [TemporarySet.Json(TemporarySet.Volume)]);
        Assert.Equal("2001-01-01T00:00:01.000000000Z", (string?)prepared["right"]![0]!["value"]);
        Assert.Equal("2001-01-01T00:00:01.073000000Z", (string?)prepared["cases"]![0]!["lenient"]![0]!["line"]!["mtime"]);
    }

    private JsonObject Hash(Stream stream, string content, long? size = null, string right = "")
    {
        var fixture = _made.Add("a", $"{{'open':'ok','cases':[],'right':[{right}]}}",
            [TemporarySet.Volume, $"{{'path':'/a','type':'file','size':{size ?? stream.Length},'content':{content}}}"]);
        var into = new Observation(new SelfTestFormat(), fixture, [], new StringWriter());
        var line = into.Add("/a");
        line["size"] = size ?? stream.Length;
        into.Content(line, () => stream);
        return line;
    }

    private static string Sha(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}

/// <summary>A disk with a bad part.</summary>
internal sealed class ThrowingStream(byte[] data, long bad, long length) : MemoryStream(data)
{
    // The other ways to read come here.
    public override int Read(byte[] buffer, int offset, int count) =>
        Position < bad + length && Position + count > bad ? throw new IOException("a bad sector") : base.Read(buffer, offset, count);
}
