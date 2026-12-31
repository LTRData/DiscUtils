using DiscUtils;
using DiscUtils.HfsPlus;
using DiscUtils.Streams;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LibraryTests.HfsPlus;

public sealed class ForkExtentTests
{
    private const int Block = 512;

    private static Context CreateContext(Stream stream)
        => new()
        {
            RawStream = stream,
            VolumeHeader = new VolumeHeader { BlockSize = Block, TotalBlocks = (uint)(stream.Length / Block) }
        };

    private static ForkData Parse(long size, uint blocks, params (uint Start, uint Count)[] extents)
    {
        var bytes = new byte[80];
        BinaryPrimitives.WriteInt64BigEndian(bytes, size);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(12), blocks);
        for (var i = 0; i < extents.Length; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16 + (8 * i)), extents[i].Start);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20 + (8 * i)), extents[i].Count);
        }

        var fork = new ForkData();
        fork.ReadFrom(bytes);
        return fork;
    }

    [Fact]
    public void EmptyAndLargeForks()
    {
        using var disk = new ZeroStream(5L << 30);
        var context = CreateContext(disk);
        var id = new CatalogNodeId(30);
        Assert.Empty(new FileBuffer(context, Parse(0, 0), id).EnumerateAllocationExtents());
        var shortFork = new FileBuffer(context, Parse(7, 1, (10, 1)), id);
        Assert.Equal(7, Assert.Single(shortFork.EnumerateAllocationExtents()).Length);
        const uint blocks = 1U << 22;
        var fork = Parse((1L << 31) + 17, blocks + 1, (100, blocks), (10, 1));
        var ranges = new FileBuffer(context, fork, id).EnumerateAllocationExtents().ToArray();
        Assert.Equal(new long[] { 51200, 5120 }, ranges.Select(static r => r.Start));
        Assert.Equal(new long[] { 1L << 31, 17 }, ranges.Select(static r => r.Length));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OverflowUsesForkAndLogicalBlock(bool resource)
    {
        var bytes = new byte[64 * Block];
        bytes[(17 * Block) - 1] = 71;
        bytes[30 * Block] = 72;
        bytes[(30 * Block) + 1] = 73;
        using var raw = new MemoryStream(bytes, writable: false);
        var context = CreateContext(raw);
        using var tree = new MemoryStream(OverflowTree(resource), writable: false);
        context.ExtentsOverflow = new BTree<ExtentKey>(new StreamBuffer(tree, Ownership.None));
        var fork = Parse((8 * Block) + 2, 9, (2, 1), (4, 1), (6, 1), (8, 1),
            (10, 1), (12, 1), (14, 1), (16, 1));
        var buffer = new FileBuffer(context, fork, new CatalogNodeId(30), resource);
        var ranges = buffer.EnumerateAllocationExtents().ToArray();
        Assert.Equal(new long[] { 2, 4, 6, 8, 10, 12, 14, 16, 30 }, ranges.Select(static r => r.Start / Block));
        Assert.Equal(new long[] { 512, 512, 512, 512, 512, 512, 512, 512, 2 }, ranges.Select(static r => r.Length));
        var data = new byte[4];
        const int start = (8 * Block) - 1;
        Assert.Equal(3, buffer.Read(start, data, 0, 4));
        Assert.Equal(new byte[] { 71, 72, 73, 0 }, data);
        Array.Clear(data, 0, data.Length);
        Assert.Equal(3, buffer.Read(start, data.AsSpan()));
        Assert.Equal(new byte[] { 71, 72, 73, 0 }, data);
        Array.Clear(data, 0, data.Length);
        Assert.Equal(3, await buffer.ReadAsync(start, data, CancellationToken.None));
        Assert.Equal(new byte[] { 71, 72, 73, 0 }, data);
        Assert.Equal(0, buffer.Read(buffer.Capacity, data, 0, 4));
        Assert.True(raw.CanRead);
    }

    // TN1150 header node followed by one leaf keyed by CNID 30, fork type and start block 8.
    private static byte[] OverflowTree(bool resource)
    {
        var data = new byte[2 * Block];
        var leaf = Tree(data, 1);
        leaf[15] = 10;
        leaf[16] = resource ? (byte)255 : (byte)0;
        leaf[21] = 30;
        leaf[25] = 8;
        leaf[29] = 30;
        leaf[33] = 1;
        leaf[509] = 90;
        return data;
    }

    [Fact]
    public void RejectsEmptyOverflowRecord()
    {
        using var disk = new ZeroStream(64 * Block);
        var context = CreateContext(disk);
        var bytes = OverflowTree(false);
        bytes[Block + 33] = 0;
        using var tree = new MemoryStream(bytes, writable: false);
        context.ExtentsOverflow = new BTree<ExtentKey>(new StreamBuffer(tree, Ownership.None));
        var fork = Parse(9 * Block, 9, (2, 1), (4, 1), (6, 1), (8, 1),
            (10, 1), (12, 1), (14, 1), (16, 1));
        var buffer = new FileBuffer(context, fork, new CatalogNodeId(30));
        Assert.Throws<IOException>(() => buffer.EnumerateAllocationExtents().ToArray());
        Assert.Equal(0, buffer.Read(0, Array.Empty<byte>(), 0, 0));
        Assert.Equal(1, buffer.Read(0, new byte[1], 0, 1));
    }

    [Fact]
    public void RejectsMissingAndInvalidCoverage()
    {
        using var raw = new ZeroStream(64 * Block);
        var context = CreateContext(raw);
        foreach (var fork in new[] { Parse(513, 1, (4, 1)), Parse(512, 1, (64, 1)),
            Parse(512, 1, (1, 0)), Parse(512, 1, (4, 2)), Parse(-1, 1, (4, 1)) })
        {
            var buffer = new FileBuffer(context, fork, new CatalogNodeId(30));
            Assert.Throws<IOException>(() => buffer.EnumerateAllocationExtents().ToArray());
        }
    }

    [Fact]
    public async Task MapsAndReadsAcrossTheDataForkBoundary()
    {
        using var disk = Volume(0);
        using var fs = new HfsPlusFileSystem(disk);
        IAllocationExtentsFileSystem allocations = fs;
        var ranges = allocations.PathToExtents("f").ToArray();
        Assert.Equal(new long[] { 10 * Block, 20 * Block }, ranges.Select(static r => r.Start));
        Assert.Equal(new long[] { Block, 2 }, ranges.Select(static r => r.Length));
        using var file = fs.OpenFile("f", FileMode.Open, FileAccess.Read);
        var data = new byte[4];
        file.Position = Block - 1;
        Assert.Equal(3, file.Read(data, 0, 4));
        Assert.Equal(new byte[] { 1, 2, 3, 0 }, data);
        Assert.Equal(0, file.Read(data, 0, 1));
        file.Seek(-3, SeekOrigin.End);
        Array.Clear(data, 0, data.Length);
        Assert.Equal(3, await file.ReadAsync(data, 0, 4));
        Assert.Equal(new byte[] { 1, 2, 3, 0 }, data);
        Assert.Equal(Block + 2, file.Position);
        Assert.False(fs.CanWrite);
    }

    [Fact]
    public void ReportsCompressedStorageWithoutDecodingIt()
    {
        using var disk = Volume(4);
        using var fs = new HfsPlusFileSystem(disk);
        Assert.Equal(new long[] { 30 * Block, 40 * Block }, fs.PathToExtents("f").Select(static r => r.Start));
        using var inlineDisk = Volume(9);
        using var inline = new HfsPlusFileSystem(inlineDisk);
        Assert.Empty(inline.PathToExtents("f"));
    }

    // Minimal TN1150 reader fixture. Only the volume header and records used
    // for lookup are populated. Resource bytes are deliberately not a codec input.
    private static MemoryStream Volume(byte compression)
    {
        var bytes = new byte[64 * Block];
        var header = bytes.AsSpan(1024);
        header[0] = 0x48;
        header[1] = 0x2b;
        header[3] = 4;
        header[42] = 2;
        header[47] = 64;
        Fork(header[192..], 4);
        Fork(header[272..], 6);
        Fork(header[352..], 8);
        Tree(bytes.AsSpan(4 * Block), 0);
        var catalog = Tree(bytes.AsSpan(6 * Block), 3);
        // Folder "v" (CNID 2), root thread and file "f" (CNID 30).
        var folder = CatalogRecord(catalog, 0, 14, 1, 'v');
        folder[1] = 1;
        folder[11] = 2;
        folder[42] = 0x40;
        var thread = CatalogRecord(catalog, 1, 112, 2, default);
        thread[1] = 3;
        thread[7] = 1;
        thread[9] = 1;
        thread[11] = (byte)'v';
        var file = CatalogRecord(catalog, 2, 132, 2, 'f');
        file[1] = 2;
        file[11] = 30;
        file[42] = 0x80;
        Fork(file[88..], 10);
        Fork(file[168..], 30);
        BinaryPrimitives.WriteUInt16BigEndian(catalog[504..], 390);
        bytes[(11 * Block) - 1] = 1;
        bytes[20 * Block] = 2;
        bytes[(20 * Block) + 1] = 3;

        var attributes = Tree(bytes.AsSpan(8 * Block), compression == 0 ? 0 : 1);
        if (compression != 0)
        {
            var key = attributes[14..];
            const string name = "com.apple.decmpfs";
            var size = 14 + (2 * name.Length);
            key[1] = (byte)(size - 2);
            key[7] = 30;
            key[13] = (byte)name.Length;
            Encoding.BigEndianUnicode.GetBytes(name).CopyTo(key[14..]);
            key[size + 3] = 16;
            key[size + 15] = 16;
            key[size + 20] = compression;
            attributes[509] = (byte)(14 + size + 32);
        }

        return new MemoryStream(bytes, writable: false);
    }

    private static void Fork(Span<byte> fork, byte start)
    {
        BinaryPrimitives.WriteInt64BigEndian(fork, start < 10 ? 1024 : 514);
        fork[15] = 2;
        fork[19] = start;
        fork[23] = start < 10 ? (byte)2 : (byte)1;
        if (start >= 10)
        {
            fork[27] = (byte)(start + 10);
            fork[31] = 1;
        }
    }

    // Each synthetic tree consists of a header node and at most one leaf.
    private static Span<byte> Tree(Span<byte> header, int records)
    {
        header[8] = 1;
        header[11] = 3;
        header[19] = records == 0 ? (byte)0 : (byte)1;
        header[32] = 2;
        header[511] = 14;
        header[509] = 120;
        header[507] = 248;
        var leaf = header.Slice(Block, Block);
        leaf[8] = 255;
        leaf[9] = 1;
        leaf[11] = (byte)records;
        leaf[511] = 14;
        return leaf;
    }

    private static Span<byte> CatalogRecord(Span<byte> leaf, int index, ushort start, byte parent, char name)
    {
        BinaryPrimitives.WriteUInt16BigEndian(leaf[(510 - (2 * index))..], start);
        var key = leaf[start..];
        key[1] = name == default ? (byte)6 : (byte)8;
        key[5] = parent;
        if (name != default)
        {
            key[7] = 1;
            key[9] = (byte)name;
        }

        return key[(key[1] + 2)..];
    }
}
