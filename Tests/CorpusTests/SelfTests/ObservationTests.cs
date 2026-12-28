using System;
using System.Collections.Generic;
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
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    public void AShortZeroPrefixDoesNotProveTheHole(int available)
    {
        var stream = new SampleStream(new byte[available], fragment: 1);
        var line = Hash(stream, "{'sha256':'?','holes':[[0,4]]}", size: 4);

        Assert.Null(line["errors"]);
        Assert.Equal($"the stream ends early in a hole at {available} (read {available} of 4 bytes)", (string?)line["content"]!["sha256"]);
        Assert.False(stream.CanRead);
    }

    [Fact]
    public void AShortSampleStillReportsItsFirstNonzeroByte()
    {
        var line = Hash(new SampleStream([0, 0, 3], fragment: 1), "{'sha256':'?','holes':[[0,4]]}", size: 4);
        Assert.Equal("the byte at 2 in a hole is not zero", (string?)line["content"]!["sha256"]);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(65535, 65535)]
    [InlineData(65536, 65536)]
    [InlineData(65537, 131072)]
    [InlineData(150000, 131072)]
    public void FragmentedSamplesStopAtTheLogicalEnd(int size, int expectedBytes)
    {
        var data = new byte[size + 1];
        data[size] = 1;
        var stream = new SampleStream(data, fragment: 37);
        var line = Hash(stream, "{'sha256':'?','holes':[[0,9223372036854775807]]}", size);

        Assert.Equal(Sha(""), (string?)line["content"]!["sha256"]);
        Assert.Equal(expectedBytes, stream.BytesRead);
        Assert.Equal<long>(size > 65536 ? [0, size - 65536L] : [0], stream.Starts);
    }

    [Fact]
    public void AShortLastWindowReportsTheAbsoluteOffset()
    {
        var line = Hash(new MemoryStream(new byte[149999]), "{'sha256':'?','holes':[[0,150000]]}", size: 150000);
        Assert.Equal("the stream ends early in a hole at 149999 (read 65535 of 65536 bytes)", (string?)line["content"]!["sha256"]);
    }

    [Fact]
    public void EmptyAndPastEndSamplesDoNotSeek()
    {
        var stream = new SampleStream([0]);
        var line = Hash(stream, "{'sha256':'?','holes':[[0,0],[0,1],[1,1],[2,1]]}");
        Assert.Equal(Sha(""), (string?)line["content"]!["sha256"]);
        Assert.Equal([0L], stream.Starts);
        Assert.Equal(0, stream.EmptyReads);
    }

    [Theory]
    [InlineData(63, true)]
    [InlineData(64, false)]
    public void OnlyTheFirst64NonemptyHolesAreSampled(int index, bool detected)
    {
        var data = new byte[65];
        data[index] = 1;
        var holes = string.Join(',', Enumerable.Range(0, data.Length).Select(i => $"[{i},1]"));
        var line = Hash(new MemoryStream(data), $"{{'sha256':'?','holes':[[0,0],{holes}]}}");
        Assert.Equal(detected ? "the byte at 63 in a hole is not zero" : Sha(""), (string?)line["content"]!["sha256"]);
    }

    [Fact]
    public void AShortSampleDoesNotInvalidateAnAlternateUndefinedRange()
    {
        var line = Hash(new MemoryStream([0, 0]), "{'sha256':'?','holes':[[0,4]]}", size: 4,
            right: "{'path':'/a','field':'content','value':{'sha256':'?','holes':[[0,2]],'ranges':[{'offset':2,'length':2,'kind':'undefined'}]}}");

        Assert.Null(line["errors"]);
        Assert.Equal(["the stream ends early in a hole at 2 (read 2 of 4 bytes)", Sha("")],
            line["content"]!["by_holes"]!.AsArray().Select(h => (string)h!["sha256"]!));
    }

    [Theory]
    [InlineData("[[-1,1]]")]
    [InlineData("[[0,-1]]")]
    [InlineData("[[0]]")]
    [InlineData("[[0,1,2]]")]
    public void InvalidHolePairsFailBeforeReading(string holes)
    {
        using var stream = new SampleStream([0]);
        Assert.Throws<InvalidDataException>(() => Hash(stream, $"{{'sha256':'?','holes':{holes}}}"));
        Assert.Empty(stream.Starts);
    }

    [Fact]
    public void AFailedHoleReadIsAnOperationError()
    {
        var line = Hash(new ThrowingStream([0, 0], 1, 1), "{'sha256':'?','holes':[[0,2]]}");
        Assert.StartsWith("IOException", (string?)line["errors"]!["read"], StringComparison.Ordinal);
        Assert.Null(line["content"]);
    }

    [Theory]
    [InlineData(false, "NotSupportedException")]
    [InlineData(true, "IOException")]
    public void AFailedOrInaccurateSeekCannotCertifyZeros(bool seekable, string error)
    {
        var line = Hash(new BadSeekStream(seekable), "{'sha256':'?','holes':[[0,2]]}");
        Assert.StartsWith(error, (string?)line["errors"]!["read"], StringComparison.Ordinal);
        Assert.Null(line["content"]);
    }

    private sealed class BadSeekStream(bool seekable) : MemoryStream(new byte[3])
    {
        public override bool CanSeek => seekable;

        public override long Position
        {
            get => base.Position;
            set => base.Position = CanSeek ? value + 1 : throw new NotSupportedException();
        }
    }

    // Record requested window starts independently of the number of reads needed to fill each window.
    private sealed class SampleStream(byte[] data, int fragment = int.MaxValue) : MemoryStream(data)
    {
        public List<long> Starts { get; } = [];
        public int BytesRead { get; private set; }
        public int EmptyReads { get; private set; }

        public override long Position
        {
            get => base.Position;
            set
            {
                Starts.Add(value);
                base.Position = value;
            }
        }

        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty)
            {
                EmptyReads++;
            }

            var read = base.Read(buffer[..Math.Min(fragment, buffer.Length)]);
            BytesRead += read;
            return read;
        }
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
