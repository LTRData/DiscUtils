using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DiscUtils.Ext;

namespace LibraryTests.Ext;

public partial class HtreeTest
{
    private const int BatchBlock = 65536;

    [Theory]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(257)]
    [InlineData(513)]
    public void BatchEnumerationSortsEachWindowAndReadsRepeatedLeafOnce(int count)
    {
        var image = BatchImage(count);
        using var raw = new TraceStream(image, BatchBlock);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("b"));
        Assert.Equal(new[] { 0, 5, 7, 1 }, raw.Blocks);
        raw.Blocks.Clear();

        Assert.Equal("b", Path.GetFileName(Assert.Single(fs.GetFiles(""))));
        Assert.Equal(BatchReads(count), raw.Blocks);
        raw.Blocks.Clear();
        Assert.Single(fs.GetFiles(""));
        Assert.Empty(raw.Blocks);

        // The byte view builds and publishes its own listing.
        var entry = Assert.Single(fs.GetRawDirectoryEntries([]));
        Assert.Equal("b"u8.ToArray(), entry.GetNameBytes());
        Assert.Equal(11u, entry.Inode);
        Assert.Equal(BatchReads(count), raw.Blocks);
        raw.Blocks.Clear();
        Assert.Single(fs.GetRawDirectoryEntries([]));
        Assert.Empty(raw.Blocks);
    }

    [Fact]
    public void BatchEnumerationWithoutChecksumsKeepsSlotOrder()
    {
        var image = BatchImage(257, checksum: false);
        using var raw = new TraceStream(image, BatchBlock);
        using var fs = new ExtFileSystem(raw);
        Assert.Single(fs.GetFiles(""));
        Assert.Equal(new[] { 0, 5 }.Concat(Enumerable.Range(7, 257).Reverse()).Concat(new[] { 1 }), raw.Blocks);
    }

    [Theory]
    [InlineData(255)]
    [InlineData(256)]
    public void BatchEnumerationReplaysInHashOrderAcrossParents(int split)
    {
        var image = BatchImage(257, split);
        using var raw = new TraceStream(image, BatchBlock);
        using var fs = new ExtFileSystem(raw);
        using (var entries = fs.GetFiles("").GetEnumerator())
        {
            Assert.True(entries.MoveNext());
            Assert.Equal("b", Path.GetFileName(entries.Current));
        }

        // A 255-slot first parent needs its sibling before the first window can flush.
        var window = Enumerable.Range(8, 256);
        var expected = split == 255
            ? new[] { 0, 5, 6 }.Concat(window)
            : new[] { 0, 5 }.Concat(window).Concat(new[] { 6 });
        Assert.Equal(expected.Concat(new[] { 7, 1, 2 }), raw.Blocks);
        raw.Blocks.Clear();
        Assert.Equal(new[] { "b", "c" }, fs.GetFiles("").Select(Path.GetFileName));
        Assert.Empty(raw.Blocks);
        Assert.True(fs.FileExists("b"));
        Assert.True(fs.FileExists("c"));
    }

    [Fact]
    public void BatchEnumerationDoesNotAuthorizeMisroutedName()
    {
        var image = BatchImage(257, 256);
        // Place both names on the opposite side of the root split.
        var first = Data(image, 1, BatchBlock);
        var second = Data(image, 2, BatchBlock);
        first[8] = (byte)'c';
        second[8] = (byte)'b';
        DirectoryChecksumTest.Protect(first, Seed, 2, 17);
        DirectoryChecksumTest.Protect(second, Seed, 2, 17);
        using var raw = new TraceStream(image, BatchBlock);
        using var fs = new ExtFileSystem(raw);
        Assert.False(fs.FileExists("c"));
        Assert.Equal("c", Path.GetFileName(Assert.Single(fs.GetFiles(""))));
        Assert.False(fs.FileExists("c"));
        Assert.Throws<FileNotFoundException>(() => fs.GetUnixFileInfo("c"));
    }

    [Theory]
    [InlineData(8, 0x80000001u, "b", "c")]
    [InlineData(7, 0x7fffffffu, "c", "b")]
    public void BatchEnumerationPreservesInheritedBoundsAtFlush(int block, uint boundary, string selected, string other)
    {
        var image = BatchImage(257, 256);
        var node = Data(image, block, BatchBlock);
        var leaf = block == 8 ? 1u : 2u;
        Slots(node, 8, true, leaf, leaf);
        Put32(node, 16, boundary);
        Seal(node, 8);
        using var raw = new TraceStream(image, BatchBlock);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists(other));
        Assert.DoesNotContain(block, raw.Blocks);
        raw.Blocks.Clear();
        var error = Assert.Throws<IOException>(() => fs.GetFiles("").First());
        Assert.Contains($"block {block} (node): decreasing hash boundary", error.Message);
        Assert.DoesNotContain(1, raw.Blocks);
        Assert.DoesNotContain(2, raw.Blocks);
        Assert.Contains("decreasing", Assert.Throws<IOException>(() => fs.FileExists(selected)).Message);

        Put32(node, 16, 0x80000000);
        Seal(node, 8);
        Assert.Equal(2, fs.GetFiles("").Count());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BatchEnumerationRetainsNodeRolesAfterFlush(bool repeated)
    {
        var image = BatchImage(257, 256);
        // Block 8 was an interior node in the first window.
        Slots(Data(image, repeated ? 6 : 7, BatchBlock), 8, true, 8);
        using var raw = new TraceStream(image, BatchBlock);
        using var fs = new ExtFileSystem(raw);
        var error = Assert.Throws<IOException>(() => fs.GetRawDirectoryEntries([]).First());
        Assert.Contains(repeated ? "repeated node 8" : "node 8 used as leaf", error.Message);
        Assert.DoesNotContain(1, raw.Blocks);
        Assert.DoesNotContain(2, raw.Blocks);
    }

    [Fact]
    public void BatchEnumerationRetriesFromRootUntilComplete()
    {
        var image = BatchImage(513);
        var expected = BatchReads(513).ToArray();
        using var raw = new TraceStream(image, BatchBlock) { FailBlock = 8 };
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<EndOfStreamException>(() => fs.GetFiles("").First());
        Assert.Equal(expected.Take(2 + 256 + 1), raw.Blocks);

        // The last residual node fails after both full windows. No leaf is read.
        raw.Blocks.Clear();
        Data(image, 7, BatchBlock)[^1] ^= 1;
        var error = Assert.Throws<IOException>(() => fs.GetFiles("").ToArray());
        Assert.Contains("block 7 (node): checksum", error.Message);
        Assert.Equal(expected.Take(expected.Length - 1), raw.Blocks);
        Data(image, 7, BatchBlock)[^1] ^= 1;

        raw.Blocks.Clear();
        Data(image, 1, BatchBlock)[^1] ^= 1;
        Assert.Contains("checksum", Assert.Throws<IOException>(() => fs.GetFiles("").First()).Message);
        Assert.Equal(expected, raw.Blocks);
        Data(image, 1, BatchBlock)[^1] ^= 1;

        raw.Blocks.Clear();
        Assert.Equal("b", Path.GetFileName(Assert.Single(fs.GetFiles(""))));
        Assert.Equal(expected, raw.Blocks);
        raw.Blocks.Clear();
        Assert.Single(fs.GetFiles(""));
        Assert.Empty(raw.Blocks);

        using var reopened = new TraceStream(image, BatchBlock);
        using var other = new ExtFileSystem(reopened);
        Assert.Single(other.GetFiles(""));
        Assert.Equal(expected, reopened.Blocks);
    }

    /// <summary>Expected file-order runs for reversed pointers starting at logical block 7.</summary>
    private static IEnumerable<int> BatchReads(int count)
    {
        var nodes = count switch
        {
            255 or 256 => Enumerable.Range(7, count),
            257 => Enumerable.Range(8, 256).Concat(new[] { 7 }),
            513 => Enumerable.Range(264, 256).Concat(Enumerable.Range(8, 256)).Concat(new[] { 7 }),
            _ => throw new ArgumentOutOfRangeException(nameof(count))
        };
        return new[] { 0, 5 }.Concat(nodes).Concat(new[] { 1 });
    }

    /// <summary>
    /// Map each lower node to a distinct backing block so the seek trace exposes batch boundaries.
    /// The single indirect table at physical block 7 lies below the traced directory data.
    /// </summary>
    private static byte[] BatchImage(int count, int split = 0, bool checksum = true)
    {
        var image = DeepIndex(BatchBlock, checksum);
        var length = 7 + count;
        var blocks = First + length;
        Array.Resize(ref image, blocks * BatchBlock);
        var header = image.AsSpan(Block, Block);
        Put32(header, 4, (uint)blocks);
        Put32(header, 32, 1024);
        Put32(header, 36, 1024);
        SuperBlockChecksumTest.UpdateChecksum(header);

        var inode = image.AsSpan((5 * BatchBlock) + 128, 128);
        Put32(inode, 4, (uint)(length * BatchBlock));
        Put32(inode, 88, 7);
        var table = image.AsSpan(7 * BatchBlock, BatchBlock);
        for (var i = 7; i < length; i++)
        {
            if (i < 12)
            {
                Put32(inode, 40 + (4 * i), (uint)(First + i));
            }
            else
            {
                Put32(table, 4 * (i - 12), (uint)(First + i));
            }

            var node = Data(image, i, BatchBlock);
            Put16(node, 4, ushort.MaxValue);
            var position = length - 1 - i;
            var leaf = split == 0 || position < split ? 1u : 2u;
            Slots(node, 8, checksum, 0xf0000000u | leaf);
        }

        InodeChecksumTest.UpdateChecksum(inode, 2, Seed);
        var children = Enumerable.Range(7, count).Reverse().Select(i => (uint)i).ToArray();
        if (split == 0)
        {
            Slots(Data(image, 0, BatchBlock), 32, checksum, 5);
            Slots(Data(image, 5, BatchBlock), 8, checksum, children);
        }
        else
        {
            Slots(Data(image, 5, BatchBlock), 8, checksum, children.Take(split).ToArray());
            var second = Data(image, 6, BatchBlock);
            Slots(second, 8, checksum, children.Skip(split).ToArray());
            for (var i = 1; i < count - split; i++)
            {
                // Continue at the inherited root boundary, above the default key used by Slots.
                Put32(second, 8 + (8 * i), 0x80000001);
            }

            if (checksum)
            {
                Seal(second, 8);
            }
        }

        return image;
    }
}
