using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using CorpusTests.SelfTests;
using DiscUtils.Streams;
using Xunit;

namespace CorpusTests.Ext4;

public sealed class SparseObservationTests
{
    private sealed class MappedStream(long size, IEnumerable<StreamExtent> runs)
        : BufferStream(new SparseMemoryBuffer(4096), FileAccess.ReadWrite)
    {
        internal int Maps { get; private set; }
        internal int Disposals { get; private set; }
        internal bool FailRead { get; init; }

        public override long Length => size;

        public override IEnumerable<StreamExtent> Extents
        {
            get
            {
                Maps++;
                return runs;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            FailRead ? throw new IOException("read failed") : base.Read(buffer, offset, count);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Disposals++;
            }

            base.Dispose(disposing);
        }
    }

    private static Observation Create(params ReadEvent[] skip)
    {
        using var made = new TemporarySet();
        var fixture = made.Add("sparse", "{'open':'ok','cases':[]}", [TemporarySet.Volume]);
        return new(new Ext4Format(), fixture, skip, TextWriter.Null) { Diagnostics = new() };
    }

    [Fact]
    public void EmptyAndAllHoleFilesPublishExplicitMasksOnlyWhenRequested()
    {
        var into = Create();
        foreach (var size in new[] { 0L, 3L })
        {
            var line = into.Add("/a");
            line["size"] = size;
            into.Content(line, () => SparseStream.FromStream(new MemoryStream(new byte[size]), Ownership.Dispose, []), Ext4Sparse.Holes);
            Assert.Equal(size == 0 ? "[]" : "[[0,3]]", line["content"]?["holes"]?.ToJsonString());
        }

        var generic = into.Add("/b");
        generic["size"] = 0L;
        into.Content(generic, () => new MemoryStream());
        Assert.False(generic["content"]!.AsObject().ContainsKey("holes"));
        Assert.Equal(2, into.Diagnostics!.For("seek").Returned);
        Assert.Equal(2, into.Diagnostics.Decisions["holesPublished"]);
    }

    [Fact]
    public void OpenFailureSkipsBothOperations()
    {
        var into = Create();
        var line = into.Add("/a");
        into.Content<SparseStream>(line, () => throw new IOException("refused"), Ext4Sparse.Holes);
        Assert.NotNull(line["errors"]?["open"]);
        Assert.False(into.Diagnostics!.Operations.ContainsKey("seek"));
        Assert.False(into.Diagnostics.Operations.ContainsKey("read"));
    }

    [Fact]
    public void AdjacentRunsAndLongGapsPreservePosition()
    {
        var into = Create();
        using var stream = new MappedStream(long.MaxValue, [new(1, 2), new(3, 1), new(1L << 42, 4)]) { Position = 3 };
        Assert.Equal("[[0,1],[4,4398046511100],[4398046511108,9223367638808264699]]",
            Ext4Sparse.Holes(into, stream, stream.Length).ToJsonString());
        Assert.Equal(3, stream.Position);
        Assert.Throws<InvalidDataException>(() => Ext4Sparse.Holes(into, stream, 1));
        Assert.Equal(1, stream.Maps);
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(4, 0)]
    [InlineData(4, -1)]
    [InlineData(3, 1)]
    [InlineData(4, 2)]
    [InlineData(long.MaxValue, 1)]
    [InlineData(4, long.MaxValue)]
    public void InvalidRunAfterGapRejectsEntireMap(long start, long length)
    {
        using var stream = new MappedStream(5, [new(2, 2), new(start, length)]);
        Assert.Throws<InvalidDataException>(() => Ext4Sparse.Holes(Create(), stream, 5));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(65535, 2)]
    [InlineData(65536, 2)]
    [InlineData(65537, 2)]
    [InlineData(65537, 1)]
    public void LimitCountsHolesIncludingTrailingGap(int count, int stride)
    {
        var into = Create();
        using var stream = new MappedStream(count * stride, Enumerable.Range(0, count).Select(i => new StreamExtent(i * stride, 1)));
        if (stride == 2 && count > 65536)
        {
            Assert.Throws<InvalidDataException>(() => Ext4Sparse.Holes(into, stream, stream.Length));
            Assert.Equal(1, into.Diagnostics!.Decisions["holeLimit"]);
            return;
        }

        var holes = Ext4Sparse.Holes(into, stream, stream.Length);
        Assert.Equal(stride == 1 ? 0 : count, holes.Count);
        Assert.True(holes.ToJsonString().Length < 1 << 20);
    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData(null, true, false)]
    [InlineData(null, false, true)]
    [InlineData(null, true, true)]
    [InlineData("open", false, false)]
    [InlineData("seek", false, false)]
    [InlineData("read", false, false)]
    public void MappingAndReadAreIndependent(string? skip, bool failMap, bool failRead)
    {
        IEnumerable<StreamExtent> Runs()
        {
            yield return new(1, 1);
            if (failMap)
            {
                throw new IOException("late mapping failure");
            }
        }

        var into = Create(skip is null ? [] : [new("hang", skip, "/a", "stalled")]);
        var line = into.Add("/a");
        line["size"] = 3L;
        MappedStream? opened = null;
        into.Content(line, () =>
        {
            opened = new(3, Runs()) { FailRead = failRead };
            opened.Write([1, 2, 3]);
            return opened;
        }, Ext4Sparse.Holes);

        if (skip == "open")
        {
            Assert.Null(opened);
            Assert.NotNull(line["errors"]?["open"]);
            Assert.Null(line["content"]);
            return;
        }

        Assert.NotNull(opened);
        Assert.Equal(1, opened.Disposals);
        Assert.Equal(skip == "seek" ? 0 : 1, opened.Maps);
        Assert.Equal(failMap || skip == "seek", line["errors"]?["seek"] is not null);
        Assert.Equal(failRead || skip == "read", line["errors"]?["read"] is not null);
        if (failRead || skip == "read")
        {
            Assert.Null(line["content"]);
        }
        else
        {
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(new byte[] { 1, 2, 3 })), (string?)line["content"]?["sha256"]);
            Assert.Equal(failMap || skip == "seek" ? null : "[[0,1],[2,1]]", line["content"]?["holes"]?.ToJsonString());
        }
    }
}
