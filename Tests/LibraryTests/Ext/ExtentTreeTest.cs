using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DiscUtils.Ext;
#if NETCOREAPP
using LibraryTests.Helpers;
#endif

namespace LibraryTests.Ext;

/// <summary>Exercise extent lookup through the public reader on a small, independently encoded image.</summary>
public class ExtentTreeTest
{
    private const int Block = 1024;
    private const int Blocks = 32;
    private const int Table = 5 * Block;
    private const int DirectoryBlock = 22;
    private const int Data = 23;
    private const int Child = 26;
    private const int Inode = Table + 10 * 256;
    private const int Root = Inode + 40;
    private const int Capacity = (Block - 12) / 12;

    [Theory]
    [InlineData(128)]
    [InlineData(256)]
    [InlineData(1024)]
    public void FifthEntryCannotBorrowBytesFromTheRestOfTheInode(int inodeSize)
    {
        var image = CreateImage(inodeSize);
        var root = Table + 10 * inodeSize + 40;
        Header(image, root, 0, 5, 5);
        for (var i = 0; i < 5; i++)
        {
            Leaf(image, root + 12 + 12 * i, i, Data);
        }

        RejectRoot(image);
    }

    [Theory]
    [InlineData(0, 0)] // magic
    [InlineData(2, 5)] // entries exceed declared maximum
    [InlineData(2, 65535)]
    [InlineData(4, 0)]
    [InlineData(4, 5)] // excessive capacity, even with one live entry
    [InlineData(6, 6)]
    [InlineData(6, 65535)]
    public void RejectsInvalidRootHeader(int field, int value)
    {
        var image = CreateImage();
        Write16(image, Root + field, value);
        RejectRoot(image);
    }

    [Fact]
    public void EmptyLeafIsSparseButEmptyIndexIsInvalid()
    {
        var image = CreateImage();
        Header(image, Root, 0, 0, 4);
        using (var raw = new MemoryStream(image, writable: false))
        using (var fs = new ExtFileSystem(raw))
        using (var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read))
        {
            Assert.Equal(0, file.ReadByte());
            Assert.Empty(fs.PathToExtents("tree"));
        }

        Header(image, Root, 1, 0, 4);
        RejectRoot(image);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)] // superblock
    [InlineData(Blocks)]
    [InlineData(0x10000001A)] // low word alone names a valid child
    [InlineData(0xFFFFFFFFFFFF)]
    public void ChecksEveryRootIndexAgainstFilesystemEvenWithTrailingBytes(long address)
    {
        var image = Tree(2);
        Header(image, Root, 2, 2, 4);
        Index(image, Root + 24, 1, address);
        RejectRoot(image);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(2, 0)] // empty internal node
    [InlineData(2, Capacity + 1)]
    [InlineData(2, 65535)]
    [InlineData(4, 0)]
    [InlineData(4, Capacity + 1)]
    [InlineData(6, 2)] // no depth progress
    [InlineData(6, 0)] // skipped a level
    [InlineData(6, 65535)]
    [InlineData(12, 1)] // first key differs from the parent
    [InlineData(16, 0)] // invalid child
    [InlineData(16, Blocks)]
    [InlineData(20, 1)] // high bits of the child address
    public async Task RejectsInvalidExternalIndex(int field, int value)
    {
        var image = Tree(2);
        Write16(image, Child * Block + field, value);
        await RejectTraversal(image);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(4, Capacity + 1)]
    [InlineData(12, 1)]
    public async Task RejectsInvalidExternalLeaf(int field, int value)
    {
        var image = Tree(1);
        Write16(image, Child * Block + field, value);
        await RejectTraversal(image);
    }

    [Fact]
    public async Task RejectsDuplicateIndexKeys()
    {
        var image = Tree(2);
        Header(image, Child * Block, 1, 2, Capacity);
        Index(image, Child * Block + 24, 0, Child + 2);
        await RejectTraversal(image);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    public async Task ReadsValidTreeThroughAllLookups(int depth)
    {
        var image = Tree(depth);
        // Smaller positive capacities are legal. An external leaf can use the last filesystem block.
        if (depth > 0)
        {
            Index(image, depth == 1 ? Root + 12 : (Child + depth - 2) * Block + 12, 0, Blocks - 1);
            Header(image, (Blocks - 1) * Block, 0, 1, 1);
            Leaf(image, (Blocks - 1) * Block + 12, 0, Data);
        }

        Write16(image, Root + 4, 1);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        var bytes = new byte[2];
        Assert.Equal(2, file.Read(bytes, 0, 2));
        Assert.Equal(new byte[] { 0x31, 0x32 }, bytes);
        file.Position = 0;
#if NETCOREAPP
        bytes = new byte[2];
        Assert.Equal(2, file.Read(bytes.AsSpan()));
        Assert.Equal(new byte[] { 0x31, 0x32 }, bytes);
        file.Position = 0;
        bytes = new byte[2];
        Assert.Equal(2, await file.ReadAsync(bytes.AsMemory()));
#else
        bytes = new byte[2];
        Assert.Equal(2, await file.ReadAsync(bytes, 0, 2));
#endif
        Assert.Equal(new byte[] { 0x31, 0x32 }, bytes);
        Assert.Equal(2, file.Position);
        var extent = Assert.Single(fs.PathToExtents("tree"));
        Assert.Equal(Data * Block, extent.Start);
        Assert.Equal(Block, extent.Length);
        // Only the first range exercises lookup. Iterator completion is a separate defect.
        var range = fs.PathToClusters("tree").First();
        Assert.Equal(Data, range.Offset);
        Assert.Equal(1, range.Count);
    }

    [Fact]
    public void SelectsTheCorrectBranchAtAnIndexBoundary()
    {
        var image = Tree(2);
        Write32(image, Inode + 4, 2 * Block);
        Header(image, Child * Block, 1, 2, Capacity);
        Index(image, Child * Block + 24, 1, Child + 2);
        Header(image, (Child + 2) * Block, 0, 1, Capacity);
        Leaf(image, (Child + 2) * Block + 12, 1, Data + 1);
        image[(Data + 1) * Block - 1] = 0x41;
        image[(Data + 1) * Block] = 0x42;
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        file.Position = Block - 1;
        var bytes = new byte[2];
        Assert.Equal(2, file.Read(bytes, 0, 2));
        Assert.Equal(new byte[] { 0x41, 0x42 }, bytes);
        Assert.Equal(new long[] { Data * Block, (Data + 1) * Block }, fs.PathToExtents("tree").Select(e => e.Start));
        Assert.Equal(Data + 1, fs.PathToClusters("tree").Skip(1).First().Offset);
    }

#if NETCOREAPP
    internal const string GroupName = "ext-extent-tree";

    internal static IsolatedScenarioGroup Group { get; } = new(GroupName, typeof(ExtFileSystem).Assembly,
    [
        new("self", "rejected", () => RejectCycle(2), true),
        new("ancestor", "rejected", () => RejectCycle(3), true)
    ]);

    [Theory]
    [InlineData("self")]
    [InlineData("ancestor")]
    public void CyclicIndexesAreRejectedInAChild(string scenario) => ChildProcessRunner.RunScenario(Group, scenario);

    private static async Task<string> RejectCycle(int depth)
    {
        var image = Tree(depth);
        Index(image, (Child + depth - 2) * Block + 12, 0, Child);
        await RejectTraversal(image);
        return "rejected";
    }
#endif

    private static void RejectRoot(byte[] image)
    {
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.GetUnixFileInfo("tree"));
        Assert.Throws<IOException>(() => fs.GetUnixFileInfo("tree"));
        Assert.Equal(1, fs.GetFileLength("ok"));
    }

    private static async Task RejectTraversal(byte[] image)
    {
        var original = (byte[])image.Clone();
        using var raw = new MemoryStream(image, writable: false);
        using (var fs = new ExtFileSystem(raw))
        using (var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read))
        {
            var bytes = new byte[] { 0xCC };
            Assert.Throws<IOException>(() => file.Read(bytes, 0, 1));
#if NETCOREAPP
            Assert.Throws<IOException>(() => file.Read(bytes.AsSpan()));
            await Assert.ThrowsAsync<IOException>(() => file.ReadAsync(bytes.AsMemory()).AsTask());
#else
            await Assert.ThrowsAsync<IOException>(() => file.ReadAsync(bytes, 0, 1));
#endif
            Assert.Equal(0, file.Position);
            Assert.Equal(0xCC, bytes[0]);
            Assert.Throws<IOException>(() => fs.PathToExtents("tree").First());
            Assert.Throws<IOException>(() => fs.PathToClusters("tree").First());
            using var sibling = fs.OpenFile("ok", FileMode.Open, FileAccess.Read);
            Assert.Equal(0x55, sibling.ReadByte());
        }

        Assert.True(raw.CanRead);
        using var reopened = new ExtFileSystem(raw);
        using var retry = reopened.OpenFile("tree", FileMode.Open, FileAccess.Read);
        Assert.Throws<IOException>(() => retry.ReadByte());
        Assert.Equal(original, image);
    }

    /// <summary>A chain of index nodes ending in one initialized block, with optional branches added by individual tests.</summary>
    private static byte[] Tree(int depth)
    {
        var image = CreateImage();
        for (var level = 0; level <= depth; level++)
        {
            var offset = level == 0 ? Root : (Child + level - 1) * Block;
            Header(image, offset, depth - level, 1, level == 0 ? 4 : Capacity);
            if (level < depth) { Index(image, offset + 12, 0, Child + level); }
            else { Leaf(image, offset + 12, 0, Data); }
        }

        return image;
    }

    /// <summary>Minimal one-group image. Inode 11 has the extent tree, inode 12 is an independent legacy file.</summary>
    private static byte[] CreateImage(int inodeSize = 256)
    {
        var image = new byte[(Blocks + 1) * Block]; // one block outside s_blocks_count
        Write32(image, Block, 16);
        Write32(image, Block + 4, Blocks);
        Write32(image, Block + 20, 1);
        Write32(image, Block + 32, 8192);
        Write32(image, Block + 36, 8192);
        Write32(image, Block + 40, 16);
        Write16(image, Block + 56, 0xEF53);
        Write32(image, Block + 76, 1);
        Write16(image, Block + 88, inodeSize);
        Write32(image, Block + 96, 0x42); // FILETYPE | EXTENTS
        Write32(image, 2 * Block + 8, Table / Block);
        var directory = Table + inodeSize;
        Write16(image, directory, 0x41ED);
        Write32(image, directory + 4, Block);
        Write32(image, directory + 40, DirectoryBlock);
        var entry = DirectoryBlock * Block;
        Write32(image, entry, 11);
        Write16(image, entry + 4, 12);
        image[entry + 6] = 4;
        image[entry + 7] = 1;
        "tree"u8.CopyTo(image.AsSpan(entry + 8));
        Write32(image, entry + 12, 12);
        Write16(image, entry + 16, Block - 12);
        image[entry + 18] = 2;
        image[entry + 19] = 1;
        "ok"u8.CopyTo(image.AsSpan(entry + 20));
        var inode = Table + 10 * inodeSize;
        Write16(image, inode, 0x81A4);
        Write32(image, inode + 4, Block);
        Write32(image, inode + 32, 0x80000); // EXTENTS_FL
        Header(image, inode + 40, 0, 1, 4);
        Leaf(image, inode + 52, 0, Data);
        Write16(image, inode + inodeSize, 0x81A4);
        Write32(image, inode + inodeSize + 4, 1);
        Write32(image, inode + inodeSize + 40, Data + 2);
        image[(Data + 2) * Block] = 0x55;
        image[Data * Block] = 0x31;
        image[Data * Block + 1] = 0x32;
        return image;
    }

    private static void Header(byte[] image, int offset, int depth, int entries, int max)
    {
        Write16(image, offset, 0xF30A);
        Write16(image, offset + 2, entries);
        Write16(image, offset + 4, max);
        Write16(image, offset + 6, depth);
    }

    private static void Leaf(byte[] image, int offset, int logical, int physical)
    {
        Write32(image, offset, logical);
        Write16(image, offset + 4, 1);
        Write32(image, offset + 8, physical);
    }

    private static void Index(byte[] image, int offset, int logical, long child)
    {
        Write32(image, offset, logical);
        Write32(image, offset + 4, (uint)child);
        Write16(image, offset + 8, (int)(child >> 32));
    }

    private static void Write16(byte[] image, int offset, int value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(offset), checked((ushort)value));

    private static void Write32(byte[] image, int offset, long value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(offset), checked((uint)value));
}
