using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DiscUtils.Streams;
using DiscUtils.Vhdx;
using Xunit;

namespace CorpusTests.SelfTests;

public sealed class FixtureDisksTests
{
    // Count every close attempt, including repeated calls after the stream has already closed.
    private sealed class ImageStream(byte[] content, IOException? readError = null, IOException? closeError = null)
        : MemoryStream(content, writable: false)
    {
        public int Closes { get; private set; }

        public override int Read(Span<byte> buffer) =>
            readError is null ? base.Read(buffer) : throw readError;

        public override int Read(byte[] buffer, int offset, int count) =>
            readError is null ? base.Read(buffer, offset, count) : throw readError;

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                Closes++;
                if (closeError is not null)
                {
                    throw closeError;
                }
            }
        }
    }

    private static byte[] DynamicImage()
    {
        using var file = new MemoryStream();
        using var layer = DiskImageFile.InitializeDynamic(file, Ownership.None, 16L << 20);
        return file.ToArray();
    }

    [Fact]
    public void RepeatedFilesKeepIndependentOwnersInManifestOrder()
    {
        var bytes = DynamicImage();
        var streams = new List<ImageStream>();
        ImageStream OpenFile(string file)
        {
            var stream = new ImageStream(bytes);
            streams.Add(stream);
            return stream;
        }

        FixtureImage[] images = [new("a", "image"), new("b", "pv"), new("a", "pv")];
        using var disks = FixtureDisks.Open(images, OpenFile);
        Assert.Equal(3, streams.Count);
        Assert.Same(disks.All[0], disks.Image);
        Assert.Equal(disks.All.Skip(1), disks.Of("pv"));
        Assert.All(streams, stream => Assert.Equal(0, stream.Closes));
        Assert.All(disks.All, disk =>
        {
            Assert.False(disk.CanWrite);
            Assert.Equal(0, disk.Content.ReadByte());
        });
        disks.Dispose();
        disks.Dispose();
        Assert.All(streams, stream => Assert.Equal(1, stream.Closes));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailureStopsAcquisitionAndPreservesTheOpeningError(bool failOnRead)
    {
        var error = new IOException("opening the second file");
        var bytes = DynamicImage();
        var first = new ImageStream(bytes);
        // Pass the VHDX length preflight so the injected read failure is actually reached.
        using var second = new ImageStream(bytes, error);
        FixtureImage[] images = [new("a", "image"), new("b", "journal"), new("c", "pv")];
        var caught = Assert.Throws<IOException>(() => FixtureDisks.Open(images, file => file switch
        {
            "a" => first,
            "b" => failOnRead ? second : throw error,
            _ => throw new InvalidOperationException()
        }));

        Assert.Same(error, caught);
        Assert.Equal(1, first.Closes);
        Assert.Equal(failOnRead ? 1 : 0, second.Closes);
        if (failOnRead)
        {
            Assert.Contains("ImageStream.Read", caught.StackTrace, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RollbackAttemptsEveryCloseAndReportsOpeningFailureFirst(bool multiple)
    {
        var bytes = DynamicImage();
        var read = new IOException("read");
        var pending = new IOException("pending close");
        var prior = new IOException("first close");
        var first = new ImageStream(bytes, closeError: prior);
        var second = new ImageStream(bytes);
        var last = new ImageStream(bytes, read, multiple ? pending : null);
        FixtureImage[] images = [new("a", "image"), new("b", "pv"), new("c", "pv")];
        var error = Assert.Throws<AggregateException>(() => FixtureDisks.Open(images, file => file switch
        {
            "a" => first,
            "b" => second,
            _ => last
        }));

        Exception[] expected = multiple ? [read, pending, prior] : [read, prior];
        Assert.Equal(expected, error.InnerExceptions);
        Assert.Equal(1, last.Closes);
        Assert.Equal(1, first.Closes);
        Assert.Equal(1, second.Closes);
    }

    [Fact]
    public void RejectionAfterLayerConstructionClosesTheStream()
    {
        using var parent = new MemoryStream();
        using var child = new MemoryStream();
        using var layer = DiskImageFile.InitializeDynamic(parent, Ownership.None, 16L << 20);
        using var disk = Disk.InitializeDifferencing(child, Ownership.None, layer, Ownership.None,
            Path.GetFullPath("parent.vhdx"), "parent.vhdx", DateTime.UnixEpoch);

        var stream = new ImageStream(child.ToArray());
        Assert.Throws<NotSupportedException>(() => FixtureDisks.Open([new("child", "image")], _ => stream));
        Assert.Equal(1, stream.Closes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedImageCanBeReopenedImmediatelyAndReplaced(bool compressed)
    {
        using var made = new TemporarySet();
        made.Manifest("fixture", images: "disk");
        var fixture = made.Set().Load("fixture");
        var path = Path.Combine(made.Folder, compressed ? "disk.zst" : "disk");
        byte[] Pack(byte[] bytes) => compressed ? SeekableZstdStreamTests.Seekable(bytes) : bytes;
        var bad = Pack(new byte[4096]);
        File.WriteAllBytes(path, bad);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            // A truncated header can be rejected before attempting to read it.
            Assert.ThrowsAny<IOException>(() => FixtureDisks.Open(fixture));
            using var reopened = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
            Assert.Equal(bad.Length, reopened.Length);
        }

        var good = Pack(DynamicImage());
        File.WriteAllBytes(path, good);
        using (var disks = FixtureDisks.Open(fixture))
        {
            Assert.Equal(0, disks.Image.Content.ReadByte());
        }

        Assert.True(good.AsSpan().SequenceEqual(File.ReadAllBytes(path)));
    }
}
