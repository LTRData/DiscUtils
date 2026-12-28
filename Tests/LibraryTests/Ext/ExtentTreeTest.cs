using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Ext;
using DiscUtils.Streams;
#if NETCOREAPP
using LibraryTests.Helpers;
#endif

namespace LibraryTests.Ext;

/// <summary>Exercise extent lookup through the public reader on a small, independently encoded image.</summary>
public partial class ExtentTreeTest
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
    [InlineData(0, 1024, 4, false, 0u)]
    [InlineData(1, 1024, Capacity, false, 0u)]
    [InlineData(2, 2048, 169, true, 0u)]
    [InlineData(2, 4096, 2, true, 0x12345678u)]
    [InlineData(5, 1024, 1, true, 0xdeb79babu)] // Produces a zero inode checksum seed.
    public async Task ReadsChecksummedMultilevelTrees(int depth, int blockSize, int maxEntries, bool explicitSeed, uint seed)
    {
        var image = ResizeTestBlocks(Tree(depth), blockSize);
        for (var level = 0; level < depth; level++)
        {
            var offset = (Child + level) * blockSize;
            Write16(image, offset + 4, maxEntries);
            var tail = 12 + maxEntries * 12;
            if (tail + 4 < blockSize)
            {
                // Bytes after the tail are outside the checksum coverage.
                image[offset + blockSize - 1] = 0x7b;
            }
        }

        var inodeSeed = ProtectExtentTree(image, blockSize, explicitSeed, seed, Enumerable.Range(Child, depth).ToArray());
        if (seed == 0xdeb79babu)
        {
            Assert.Equal(0u, inodeSeed);
        }

        var original = (byte[])image.Clone();
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        await CheckReads(fs, 0, 2, [0x31, 0x32]);
        await CheckReads(fs, blockSize - 1, 2, [0]);
        var extent = Assert.Single(fs.PathToExtents("tree"));
        Assert.Equal(Data * (long)blockSize, extent.Start);
        Assert.Equal(blockSize, extent.Length);
        var range = Assert.Single(fs.PathToClusters("tree"));
        Assert.Equal(Data, range.Offset);
        Assert.Equal(1, range.Count);
        Assert.Equal(1, fs.GetAllocatedClustersCount("tree"));
        Assert.Equal(original, image);
    }

    [Theory]
    [InlineData(1, 1024, 0, 1020)] // Leaf checksum
    [InlineData(2, 2048, 0, 2040)] // Internal checksum before block-end padding
    [InlineData(2, 4096, 1, 4092)] // Leaf checksum in a pooled buffer
    [InlineData(2, 1024, 0, 24)] // Unused index slot is covered
    [InlineData(2, 1024, 1, 24)] // Unused leaf slot is covered
    [InlineData(2, 1024, 0, 16)] // Child pointer
    [InlineData(1, 1024, 0, 20)] // Leaf physical pointer
    public async Task InvalidExtentChecksumRejectsAllTraversals(int depth, int blockSize, int level, int field)
    {
        var image = ResizeTestBlocks(Tree(depth), blockSize);
        for (var index = 0; index < depth; index++)
        {
            Write16(image, (Child + index) * blockSize + 4, (blockSize - 12 - 4) / 12);
        }

        ProtectExtentTree(image, blockSize, false, 0, Enumerable.Range(Child, depth).ToArray());
        var offset = (Child + level) * blockSize + field;
        image[offset] ^= 1;
        var original = (byte[])image.Clone();
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("tree"));
        Assert.Equal(blockSize, fs.GetFileLength("tree"));
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        var bytes = new byte[] { 0xcc, 0xcc, 0xcc };

        void Check(IOException error)
        {
            Assert.Equal("Invalid ext extent block checksum", error.Message);
            Assert.Equal(0, file.Position);
            Assert.Equal(new byte[] { 0xcc, 0xcc, 0xcc }, bytes);
        }

        Check(Assert.Throws<IOException>(() => file.Read(bytes, 1, 1)));
        Check(await Assert.ThrowsAsync<IOException>(() => file.ReadAsync(bytes, 1, 1)));
#if NETCOREAPP
        Check(Assert.Throws<IOException>(() => file.Read(bytes.AsSpan(1, 1))));
        Check(await Assert.ThrowsAsync<IOException>(() => file.ReadAsync(bytes.AsMemory(1, 1)).AsTask()));
#endif
        Check(Assert.Throws<IOException>(() => fs.PathToExtents("tree").ToArray()));
        Check(Assert.Throws<IOException>(() => fs.PathToClusters("tree").ToArray()));
        Check(Assert.Throws<IOException>(() => fs.GetAllocatedClustersCount("tree")));
        Assert.Equal(new byte[] { 0x55 }, fs.ReadAllBytes("ok"));
        Assert.Equal(original, image);
        Assert.True(raw.CanRead);

        // A later read can retry the same external block, using freshly read bytes.
        image[offset] ^= 1;
        await CheckReads(fs, 0, 2, [0x31, 0x32]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void LogicalCoverageClipsInitializedRunsWithoutReadingPayload(int depth)
    {
        var image = Tree(depth);
        var leaf = depth == 0 ? Root : (Child + depth - 1) * Block;
        Header(image, leaf, 0, 3, depth == 0 ? 4 : Capacity);
        Leaf(image, leaf + 24, 2, 28);
        Write16(image, leaf + 28, 0x8001);
        Leaf(image, leaf + 36, 3, 24);
        Write32(image, Inode + 4, (3 * Block) + 3);
        image.AsSpan(Data * Block, Block).Clear();
        image.AsSpan(28 * Block, Block).Fill(0xee);
        image[24 * Block] = 0x71;
        using var raw = new TracedImage(image);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        using var exact = fs.OpenRawFile(["tree"u8.ToArray()]);
        var expected = new StreamExtent[] { new(0, Block), new(3 * Block, 3) };
        file.Position = 17;
        raw.Visited.Clear();
        Assert.Empty(file.GetExtentsInRange(1, 0));
        Assert.Empty(file.GetExtentsInRange(1, -1));
        Assert.Empty(file.GetExtentsInRange(file.Length, 1));
        Assert.Empty(file.GetExtentsInRange(long.MaxValue, long.MaxValue));
        Assert.Empty(file.GetExtentsInRange(long.MinValue, long.MaxValue));
        Assert.Empty(raw.Visited);
        Assert.Equal(expected, file.Extents);
        Assert.Equal(expected, exact.Extents);
        Assert.Equal(new StreamExtent[] { new(Data * Block, Block), new(28 * Block, Block), new(24 * Block, 3) },
            fs.PathToExtents("tree"));
        Assert.Equal(new long[] { Data, 28, 24 }, fs.PathToClusters("tree").Select(range => range.Offset));
        Assert.Equal(3, fs.GetAllocatedClustersCount("tree"));
        Assert.Equal(new StreamExtent(0, 1), Assert.Single(file.GetExtentsInRange(-1, 2)));
        Assert.Empty(file.GetExtentsInRange(Block, 2 * Block));
        Assert.Equal(new StreamExtent[] { new(Block - 1, 1), new(3 * Block, 1) },
            file.GetExtentsInRange(Block - 1, (2 * Block) + 2));
        Assert.Equal(new StreamExtent((3 * Block) + 1, 2),
            Assert.Single(exact.GetExtentsInRange((3 * Block) + 1, long.MaxValue)));
        Assert.Equal(17, file.Position);
        Assert.DoesNotContain(Data, raw.Visited);
        Assert.DoesNotContain(24, raw.Visited);
        Assert.DoesNotContain(28, raw.Visited);

        using var destination = new MemoryStream();
        var pump = new StreamPump(file, destination, 512);
        pump.Run();
        Assert.Equal(Block + 3, pump.BytesRead);
        var bytes = new byte[file.Length];
        bytes[3 * Block] = 0x71;
        Assert.Equal(bytes, destination.ToArray());
    }

    [Fact]
    public async Task ChecksumFailureIsScopedToVisitedSubtrees()
    {
        var image = Tree(1);
        Header(image, Root, 1, 2, 4);
        Index(image, Root + 24, 1, Child + 1);
        Header(image, (Child + 1) * Block, 0, 1, Capacity);
        Leaf(image, (Child + 1) * Block + 12, 1, Data + 1);
        Write32(image, Inode + 4, 2 * Block);
        image[(Data + 1) * Block - 1] = 0xab;
        image[(Data + 1) * Block] = 0x72;
        ProtectExtentTree(image, Block, true, 0x12345678, Child, Child + 1);
        image[(Child + 2) * Block - 4] ^= 1;
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);

        await CheckReads(fs, 0, 2, [0x31, 0x32]);
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        var prefix = new StreamExtent(0, Block);
        Assert.Equal(prefix, Assert.Single(file.GetExtentsInRange(0, Block)));
        Assert.Equal(prefix, file.Extents.First());
        using var logical = file.Extents.GetEnumerator();
        Assert.True(logical.MoveNext());
        Assert.Equal(prefix, logical.Current);
        Assert.Equal("Invalid ext extent block checksum", Assert.Throws<IOException>(() => logical.MoveNext()).Message);
        Assert.Equal(prefix, Assert.Single(file.GetExtentsInRange(0, Block)));
        var bytes = new byte[] { 0xcc, 0xcc };
        file.Position = Block - 1;
        Assert.Equal("Invalid ext extent block checksum", Assert.Throws<IOException>(() => file.Read(bytes, 0, 2)).Message);
        Assert.Equal(new byte[] { 0xab, 0xcc }, bytes);
        Assert.Equal(Block - 1, file.Position);
        file.Position = Block;
        Assert.Equal("Invalid ext extent block checksum", (await Assert.ThrowsAsync<IOException>(() => file.ReadAsync(bytes, 0, 2))).Message);
        Assert.Equal(Block, file.Position);

        using var ranges = fs.PathToClusters("tree").GetEnumerator();
        Assert.True(ranges.MoveNext());
        Assert.Equal(Data, ranges.Current.Offset);
        Assert.Equal("Invalid ext extent block checksum", Assert.Throws<IOException>(() => ranges.MoveNext()).Message);
        Assert.Equal(new byte[] { 0x55 }, fs.ReadAllBytes("ok"));
    }

    [Fact]
    public async Task UnwrittenExternalExtentRequiresValidChecksum()
    {
        var image = Tree(1);
        Write16(image, Child * Block + 16, 0x8001);
        ProtectExtentTree(image, Block, false, 0, Child);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        await CheckReads(fs, 0, 2, [0, 0]);
        Assert.Equal(1, fs.GetAllocatedClustersCount("tree"));

        image[(Child + 1) * Block - 4] ^= 1;
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        var bytes = new byte[] { 0xcc };
        Assert.Equal("Invalid ext extent block checksum",
            (await Assert.ThrowsAsync<IOException>(() => file.ReadAsync(bytes, 0, 1))).Message);
        Assert.Equal(0xcc, bytes[0]);
        Assert.Equal(0, file.Position);
        Assert.Equal("Invalid ext extent block checksum",
            Assert.Throws<IOException>(() => fs.GetAllocatedClustersCount("tree")).Message);
    }

    [Fact]
    public void ChangedInodeGenerationInvalidatesExternalChecksum()
    {
        const uint seed = 0x12345678;
        var image = Tree(1);
        ProtectExtentTree(image, Block, true, seed, Child);
        Write32(image, Inode + 100, 0x12345679);
        InodeChecksumTest.UpdateChecksum(image.AsSpan(Inode, 256), 11, seed);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(Block, fs.GetFileLength("tree"));
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        Assert.Equal("Invalid ext extent block checksum", Assert.Throws<IOException>(() => file.ReadByte()).Message);
        Assert.Equal("Invalid ext extent block checksum",
            Assert.Throws<IOException>(() => fs.PathToExtents("tree").ToArray()).Message);
    }

    [Fact]
    public async Task ChecksumFreeExternalNodesIgnoreTailBytes()
    {
        var image = Tree(2);
        Write32(image, (Child + 1) * Block - 4, uint.MaxValue);
        Write32(image, (Child + 2) * Block - 4, uint.MaxValue);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        await CheckReads(fs, 0, 2, [0x31, 0x32]);
        Assert.Equal(Data, Assert.Single(fs.PathToClusters("tree")).Offset);
    }

    /// <summary>Scale the existing small test image while retaining contiguous inode table bytes.</summary>
    private static byte[] ResizeTestBlocks(byte[] source, int blockSize)
    {
        if (blockSize == Block)
        {
            return source;
        }

        var image = new byte[(Blocks + 1) * blockSize];
        source.AsSpan(Block, Block).CopyTo(image.AsSpan(Block));
        source.AsSpan(2 * Block, 32).CopyTo(image.AsSpan(blockSize));
        source.AsSpan(Table, 16 * 256).CopyTo(image.AsSpan(5 * blockSize));
        for (var block = DirectoryBlock; block <= Blocks; block++)
        {
            source.AsSpan(block * Block, Block).CopyTo(image.AsSpan(block * blockSize));
        }

        var logSize = blockSize == 2048 ? 1 : 2;
        Write32(image, Block + 20, 0);
        Write32(image, Block + 24, logSize);
        Write32(image, Block + 28, logSize);
        Write32(image, 5 * blockSize + 256 + 4, blockSize);
        Write32(image, 5 * blockSize + 10 * 256 + 4, blockSize);
        Write16(image, DirectoryBlock * blockSize + 16, blockSize - 12);
        return image;
    }

    /// <summary>Checksum the selected external nodes, their owning inode, and the synthetic image's enclosing metadata.</summary>
    private static uint ProtectExtentTree(byte[] image, int blockSize, bool explicitSeed, uint seed, params int[] externalBlocks)
    {
        var header = image.AsSpan(Block, Block);
        "0123456789ABCDEF"u8.CopyTo(header[104..]);
        Write32(image, Block + 96, explicitSeed ? 0x2042 : 0x42);
        Write32(image, Block + 100, 0x400);
        Write32(image, Block + 0x270, seed);
        header[0x175] = 1;
        SuperBlockChecksumTest.UpdateChecksum(header);
        var metadataSeed = explicitSeed ? seed : SuperBlockChecksumTest.ReferenceCrc32C(uint.MaxValue, header.Slice(104, 16));
        GroupDescriptorChecksumTest.UpdateMetadataChecksum(image.AsSpan(Math.Max(2048, blockSize), 32), 0, metadataSeed);
        var table = 5 * blockSize;
        Write32(image, table + 10 * 256 + 100, 0x12345678);
        foreach (var number in new uint[] { 2, 11, 12 })
        {
            InodeChecksumTest.UpdateChecksum(image.AsSpan(table + ((int)number - 1) * 256, 256), number, metadataSeed);
        }

        Write16(image, DirectoryBlock * blockSize + 16, blockSize - 24);
        DirectoryChecksumTest.Protect(image.AsSpan(DirectoryBlock * blockSize, blockSize), metadataSeed, 2, 0);

        var identity = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(identity, 11);
        BinaryPrimitives.WriteUInt32LittleEndian(identity.AsSpan(4), 0x12345678);
        var inodeSeed = SuperBlockChecksumTest.ReferenceCrc32C(metadataSeed, identity);
        foreach (var block in externalBlocks)
        {
            var node = image.AsSpan(block * blockSize, blockSize);
            var offset = 12 + BinaryPrimitives.ReadUInt16LittleEndian(node[4..]) * 12;
            var checksum = SuperBlockChecksumTest.ReferenceCrc32C(inodeSeed, node[..offset]);
            BinaryPrimitives.WriteUInt32LittleEndian(node[offset..], checksum);
        }

        return inodeSeed;
    }

    [Fact]
    public async Task ZeroLengthIsInvalidInBothRootAndExternalLeaf()
    {
        var root = Tree(0);
        Write16(root, Root + 16, 0);
        RejectRoot(root);

        var external = Tree(1);
        Write16(external, Child * Block + 16, 0);
        await RejectTraversal(external);
    }

    [Theory]
    [InlineData(1, 1, false)]
    [InlineData(0x7fff, 32767, false)]
    [InlineData(0x8000, 32768, false)]
    [InlineData(0x8001, 1, true)]
    [InlineData(0xffff, 32767, true)]
    public async Task LengthEncodingControlsDataAndPhysicalRange(int encoded, int blocks, bool unwritten)
    {
        // Sparse backing keeps the maximum-length control small. The five groups share
        // a contiguous data area with their inode tables placed after the test range.
        var image = Tree(0);
        const int groups = 5;
        const int totalBlocks = groups * 8192 + 1;
        Write32(image, Block + 92, 0x200); // SPARSE_SUPER2 without backups inside the data run.
        Write32(image, Block, groups * 16);
        Write32(image, Block + 4, totalBlocks);
        for (var group = 1; group < groups; group++)
        {
            Write32(image, 2 * Block + group * 32 + 8, 33000 + group * 4);
        }

        var length = blocks * Block;
        Write32(image, Inode + 4, length);
        Write16(image, Root + 16, encoded);
        using var raw = new DiscUtils.Streams.SparseMemoryStream();
        raw.SetLength(totalBlocks * Block);
        raw.Write(image, 0, image.Length);
        raw.Position = Data * Block + length - 1;
        raw.WriteByte(0x78);
        using var fs = new ExtFileSystem(raw);
        await CheckReads(fs, 0, 2, unwritten ? [0, 0] : [0x31, 0x32]);
        await CheckReads(fs, length - 1, 3, unwritten ? [0] : [0x78]);
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        if (unwritten)
        {
            Assert.Empty(file.Extents);
        }
        else
        {
            Assert.Equal(new StreamExtent(0, length), Assert.Single(file.Extents));
        }
        var range = fs.PathToClusters("tree").First();
        Assert.Equal(Data, range.Offset);
        Assert.Equal(blocks, range.Count);
        var extent = Assert.Single(fs.PathToExtents("tree"));
        Assert.Equal(Data * Block, extent.Start);
        Assert.Equal(length, extent.Length);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task UnwrittenRunBetweenInitializedExtentsRemainsAllocated(int depth)
    {
        var image = Tree(depth);
        var leaf = depth == 0 ? Root : (Child + depth - 1) * Block;
        Header(image, leaf, 0, 3, depth == 0 ? 4 : Capacity);
        Leaf(image, leaf + 24, 1, 28);
        Write16(image, leaf + 28, 0x8002);
        Leaf(image, leaf + 36, 3, 24);
        Write32(image, Inode + 4, 3 * Block + 3);
        image[(Data + 1) * Block - 1] = 0xAB;
        image.AsSpan(28 * Block, 2 * Block).Fill(0xCD);
        image.AsSpan(24 * Block, 3).Fill(0xEF);
        var original = (byte[])image.Clone();
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        await CheckReads(fs, Block - 1, 3, [0xAB, 0, 0]);
        await CheckReads(fs, Block + 5, 1, [0]);
        await CheckReads(fs, 2 * Block - 1, 2, [0, 0]);
        await CheckReads(fs, 3 * Block - 2, 4, [0, 0, 0xEF, 0xEF]);
        var expected = new byte[2 * Block + 4];
        expected[0] = 0xAB;
        expected.AsSpan(expected.Length - 3).Fill(0xEF);
        await CheckReads(fs, Block - 1, expected.Length + 2, expected);
        var physical = fs.PathToExtents("tree").ToArray();
        Assert.Equal(new long[] { Data * Block, 28 * Block, 24 * Block }, physical.Select(e => e.Start));
        Assert.Equal(new long[] { Block, 2 * Block, 3 }, physical.Select(e => e.Length));
        // Full iteration is isolated in the allocation scenarios below.
        var ranges = fs.PathToClusters("tree").Take(3).ToArray();
        Assert.Equal(new long[] { Data, 28, 24 }, ranges.Select(r => r.Offset));
        Assert.Equal(new long[] { 1, 2, 1 }, ranges.Select(r => r.Count));
        Assert.Equal(original, image);
    }

    [Fact]
    public async Task UnwrittenRunDoesNotExtendIntoTrailingHole()
    {
        var image = Tree(0);
        Write16(image, Root + 16, 0x8001);
        Write32(image, Inode + 4, 3 * Block);
        image.AsSpan(Data * Block, 2 * Block).Fill(0xCD);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        await CheckReads(fs, Block - 1, 3, [0, 0, 0]);
        await CheckReads(fs, 3 * Block - 1, 1, [0]);
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        Assert.Empty(file.Extents);
        using var destination = new MemoryStream();
        var pump = new StreamPump(file, destination, 512);
        pump.Run();
        Assert.Equal(0, pump.BytesRead);
        Assert.Equal(new byte[file.Length], destination.ToArray());
        Assert.Equal(Block, Assert.Single(fs.PathToExtents("tree")).Length);
        Assert.Equal(1, fs.PathToClusters("tree").First().Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task ByteRunsRespectHolesAndPartialFinalExtent(int depth)
    {
        var image = Tree(depth);
        var leaf = depth == 0 ? Root : (Child + depth - 1) * Block;
        for (var level = 0; level < depth; level++)
        {
            var node = level == 0 ? Root : (Child + level - 1) * Block;
            Write32(image, node + 12, 1);
        }

        Header(image, leaf, 0, 3, depth == 0 ? 4 : Capacity);
        Leaf(image, leaf + 12, 1, Data);
        Leaf(image, leaf + 24, 4, 29);
        Leaf(image, leaf + 36, 5, 24);
        Write32(image, Inode + 4, (5 * Block) + 3);
        image.AsSpan(Data * Block, Block).Fill(0x31);
        image.AsSpan(29 * Block, Block).Fill(0x72);
        image.AsSpan(24 * Block, Block).Fill(0x93);
        var original = (byte[])image.Clone();
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        Assert.Equal(new StreamExtent[] { new(Block, Block), new(4 * Block, Block), new(5 * Block, 3) }, file.Extents);
        await CheckReads(fs, Block - 1, 2, [0, 0x31]);
        await CheckReads(fs, 2 * Block, 1, [0]);
        await CheckReads(fs, (2 * Block) + 7, 3, [0, 0, 0]);
        await CheckReads(fs, (4 * Block) - 1, 2, [0, 0x72]);
        await CheckReads(fs, (5 * Block) - 1, 6, [0x72, 0x93, 0x93, 0x93]);
        var expected = new byte[(2 * Block) + 2];
        expected[0] = 0x31;
        expected[expected.Length - 1] = 0x72;
        await CheckReads(fs, (2 * Block) - 1, expected.Length, expected);
        var ranges = fs.PathToExtents("tree").ToArray();
        Assert.Equal(new long[] { Data * Block, 29 * Block, 24 * Block }, ranges.Select(r => r.Start));
        Assert.Equal(new long[] { Block, Block, 3 }, ranges.Select(r => r.Length));
        Assert.Equal(original, image);
    }

    [Fact]
    public async Task ByteRunsBoundGapAcrossSiblingLeaves()
    {
        var image = Tree(1);
        Header(image, Root, 1, 2, 4);
        Index(image, Root + 24, 3, Child + 1);
        Header(image, (Child + 1) * Block, 0, 1, Capacity);
        Leaf(image, ((Child + 1) * Block) + 12, 3, 29);
        Write32(image, Inode + 4, (4 * Block) + 5);
        image[29 * Block] = 0x88;
        image[(30 * Block) - 1] = 0x99;
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        await CheckReads(fs, (3 * Block) - 1, 2, [0, 0x88]);
        await CheckReads(fs, (4 * Block) - 1, 9, [0x99, 0, 0, 0, 0, 0]);
        await CheckReads(fs, (4 * Block) + 4, 2, [0]);
        await CheckReads(fs, (4 * Block) + 5, 1, []);
        await CheckReads(fs, long.MaxValue, 2, []);
        await CheckReads(fs, Block, 0, []);
        Assert.Equal(new long[] { Data * Block, 29 * Block }, fs.PathToExtents("tree").Select(r => r.Start));
    }

    [Fact]
    public async Task ByteRunsClearOnlyTheRequestedSlice()
    {
        var image = Tree(0);
        Write32(image, Inode + 4, 2 * Block);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        var bytes = Enumerable.Repeat((byte)0xCC, Block + 2).ToArray();
        file.Position = Block;
        Assert.Equal(1, file.Read(bytes, 1, 1));
        Assert.Equal(Block + 1, file.Position);
        var expected = Enumerable.Repeat((byte)0xCC, bytes.Length).ToArray();
        expected[1] = 0;
        Assert.Equal(expected, bytes);

        file.Position = -1;
        Assert.Throws<ArgumentOutOfRangeException>(() => file.Read(bytes, 1, 1));
#if NETCOREAPP
        Assert.Throws<ArgumentOutOfRangeException>(() => file.Read(bytes.AsSpan(1, 1)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => file.ReadAsync(bytes.AsMemory(1, 1)).AsTask());
#endif
        Assert.Equal(-1, file.Position);
        Assert.Equal(expected, bytes);
        file.Position = 0;
        Assert.Equal(1, await file.ReadAsync(bytes, 1, 1));
        Assert.Equal(0x31, bytes[1]);
    }

    [Fact]
    public async Task ByteRunsRejectOutOfBoundsMappingBeforeReading()
    {
        var image = Tree(1);
        Write32(image, (Child * Block) + 20, Blocks);
        await RejectTraversal(image);
    }

#if NETCOREAPP
    [Fact]
    public void WideByteRunsCompleteInAChild() => ChildProcessRunner.RunScenario(Group, "wide");

    private static async Task<string> CheckWideByteRuns()
    {
        // A maximum initialized extent occupies 2 GiB at 64 KiB per block.
        // Place it after a 4 GiB hole without allocating either interval in memory.
        const int size = 65536;
        const int blocks = 65536;
        const long start = 1L << 32;
        const long length = 1L << 31;
        var image = Tree(0);
        Write32(image, Block, size / 256);
        Write32(image, Block + 40, size / 256);
        Write32(image, Block + 4, blocks);
        Write32(image, Block + 20, 0);
        Write32(image, Block + 24, 6);
        Write32(image, Block + 28, 6);
        Write32(image, Block + 32, blocks);
        Write32(image, Block + 36, blocks);
        Write32(image, Table + 256 + 4, size);
        Write16(image, (DirectoryBlock * Block) + 16, size - 12);
        Write32(image, Inode + 4, length);
        Write32(image, Inode + 108, 1);
        Write32(image, Root + 12, start / size);
        Write16(image, Root + 16, 0x8000);
        using var raw = new DiscUtils.Streams.SparseMemoryStream();
        raw.SetLength((long)blocks * size);
        raw.Position = Block;
        raw.Write(image, Block, Block);
        raw.Position = size;
        raw.Write(image, 2 * Block, 32);
        raw.Position = 5 * size;
        raw.Write(image, Table, 4 * Block);
        raw.Position = DirectoryBlock * size;
        raw.Write(image, DirectoryBlock * Block, Block);
        raw.Position = Data * size;
        raw.WriteByte(0x42);
        raw.Position = (Data * size) + length - 1;
        raw.WriteByte(0x76);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        Assert.Equal(new StreamExtent(start, length), Assert.Single(file.Extents));
        Assert.Equal(new StreamExtent(start + length - 1, 1),
            Assert.Single(file.GetExtentsInRange(start + length - 1, long.MaxValue)));
        await CheckReads(fs, start - 1, 2, [0, 0x42]);
        await CheckReads(fs, start + length - 1, 2, [0x76]);
        var range = Assert.Single(fs.PathToExtents("tree"));
        Assert.Equal(Data * size, range.Start);
        Assert.Equal(length, range.Length);
        return "complete";
    }
#endif

    /// <summary>Each overload gets an independent nonzero buffer. Check both guard bytes and the unread tail at EOF.</summary>
    private static async Task CheckReads(ExtFileSystem fs, long position, int count, byte[] expected)
    {
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        var actual = new byte[count + 2];
        var guarded = Enumerable.Repeat((byte)0xCC, actual.Length).ToArray();
        expected.CopyTo(guarded, 1);

        void Reset()
        {
            actual.AsSpan().Fill(0xCC);
            file.Position = position;
        }

        void Verify(int read)
        {
            Assert.Equal(expected.Length, read);
            Assert.Equal(position + read, file.Position);
            Assert.Equal(guarded, actual);
        }

        Reset();
        Verify(file.Read(actual, 1, count));
        Reset();
        Verify(await file.ReadAsync(actual, 1, count));
#if NETCOREAPP
        Reset();
        Verify(file.Read(actual.AsSpan(1, count)));
        Reset();
        Verify(await file.ReadAsync(actual.AsMemory(1, count)));
#endif
    }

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
    public void RejectsInvalidRootHeader(int field, int value)
    {
        var image = CreateImage();
        Write16(image, Root + field, value);
        RejectRoot(image);
    }

    [Theory]
    [InlineData(6, Block)]
    [InlineData(32, Block)]
    [InlineData(6, 0)]
    public async Task UnsupportedDepthPreservesMetadataButRefusesMapping(int depth, int size)
    {
        var image = Tree(1);
        Write16(image, Root + 6, depth);
        Write32(image, Inode + 4, size);
        using var raw = new TracedImage(image);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(size, fs.GetFileLength("tree"));
        Assert.Equal(11, fs.GetUnixFileInfo("tree").Inode);
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        var bytes = new byte[] { 0xcc };
        Assert.Equal(0, file.Read(bytes, 0, 0));
        file.Position = size;
        Assert.Equal(0, await file.ReadAsync(bytes, 0, 1));
        Assert.Empty(file.GetExtentsInRange(size, 1));
        if (size == 0)
        {
            Assert.Empty(file.Extents);
        }
        else
        {
            Assert.Throws<IOException>(() => file.Extents.First());
            file.Position = 0;
            Assert.Equal("Invalid extent tree depth", Assert.Throws<IOException>(() => file.ReadByte()).Message);
            await Assert.ThrowsAsync<IOException>(() => file.ReadAsync(bytes, 0, 1));
            Assert.Equal(0, file.Position);
        }

        Assert.Equal(0xcc, bytes[0]);
        using var clusters = fs.PathToClusters("tree").GetEnumerator();
        using var extents = fs.PathToExtents("tree").GetEnumerator();
        Assert.Throws<IOException>(() => clusters.MoveNext());
        Assert.Throws<IOException>(() => extents.MoveNext());
        Assert.Throws<IOException>(() => fs.GetAllocatedClustersCount("tree"));
        Assert.DoesNotContain(Child, raw.Visited);
        Assert.Equal(1, fs.GetFileLength("ok"));
    }

    [Theory]
    [InlineData(33, Child)]
    [InlineData(65535, Child)]
    [InlineData(6, Blocks)]
    public void DeepRootStillRequiresValidHeaderAndPointers(int depth, int address)
    {
        var image = Tree(1);
        Write16(image, Root + 6, depth);
        Index(image, Root + 12, 0, address);
        RejectRoot(image);
    }

    [Theory]
    [InlineData(0, uint.MaxValue, 0x8001, Data, 0)]
    [InlineData(Block, uint.MaxValue - 1, 2, Data, 0)]
    [InlineData(Block, 1u, 1, Data, 1)]
    [InlineData(Block, 2u, 0x8002, Blocks - 1, 0)]
    [InlineData(1, 1u, 1, 1, 0)]
    public void ResidentLeafChecksUnclippedRangesAtInodeLoad(int size, uint logical, int encoded, int physical, int high)
    {
        var image = Tree(0);
        Write32(image, Inode + 4, size);
        Header(image, Root, 0, 2, 4);
        Write32(image, Root + 24, logical);
        Write16(image, Root + 28, encoded);
        Write16(image, Root + 30, high);
        Write32(image, Root + 32, physical);
        using var raw = new TracedImage(image);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("tree"));
        Assert.Contains(fs.GetFileSystemEntries(""), path => path.EndsWith("tree", StringComparison.Ordinal));
        Assert.Equal("Invalid allocation extent range", Assert.Throws<IOException>(() => fs.GetUnixFileInfo("tree")).Message);
        Assert.Throws<IOException>(() => fs.OpenFile("tree", FileMode.Open, FileAccess.Read));
        Assert.Throws<IOException>(() => fs.GetFileLength("tree"));
        Assert.DoesNotContain(Data, raw.Visited);
    }

    private static byte[] ReservationImage(int groups, int survivors, out int tableBlock)
    {
        tableBlock = 5000;
        var image = Tree(0);
        Array.Resize(ref image, ((groups * 32) + 1) * Block);
        Array.Copy(image, Table, image, tableBlock * Block, 4 * Block);
        Array.Clear(image, Table, 4 * Block);
        Write32(image, Block, groups * 16);
        Write32(image, Block + 4, (groups * 32) + 1);
        Write32(image, Block + 32, 32);
        Write32(image, Block + 36, 32);
        Write32(image, Block + 92, 0x200); // SPARSE_SUPER2 without backups
        Write32(image, Block + 96, 0x242); // FLEX_BG, EXTENTS, FILETYPE
        image[Block + 372] = 9;

        // One prefix and 21 triples fill the sample. Groups 1..10 extend all
        // three runs. Group 11 extends 1, 2 or 3 before placement reverses.
        for (var group = 0; group < groups; group++)
        {
            var slot = (2 * Block) + (group * 32);
            // Keep the remaining sampled claims apart so they cannot join
            // each other. Later groups still exercise adjacent reservations.
            var scattered = group <= 20 ? 3000 + (group * 10) : 6000 + ((groups - group) * 7);
            var spacing = group <= 20 ? 2 : 1;
            var joins = group <= 10 ? 3 : group == 11 ? 34 - survivors : 0;
            Write32(image, slot, joins >= 1 ? 1000 + group : scattered);
            Write32(image, slot + 4, joins >= 2 ? 2000 + group : scattered + spacing);
            Write32(image, slot + 8, joins >= 3 ? tableBlock + (4 * group) : scattered + (2 * spacing));
        }

        return image;
    }

    [Theory]
    [InlineData(255, 32)]
    [InlineData(256, 31)]
    [InlineData(256, 32)]
    [InlineData(256, 33)]
    [InlineData(257, 32)]
    public void ReservedRangesSurviveSamplingAndFinalDrain(int groups, int survivors)
    {
        var image = ReservationImage(groups, survivors, out var tableBlock);
        // Probe both ends of a sampled run, the last three reservations and adjacent gaps.
        foreach (var block in new[] { 999, 1000, 1011, 1012, 6006, 6007, 6008, 6009, 6012, 6013 })
        {
            Write32(image, Root - Table + (tableBlock * Block) + 20, block);
            using var raw = new MemoryStream(image, writable: false);
            using var fs = new ExtFileSystem(raw);
            if (block is >= 1000 and <= 1011 or >= 6007 and <= 6012)
            {
                Assert.Contains("reserved metadata", Assert.Throws<IOException>(() => fs.GetFileLength("tree")).Message);
                Assert.Throws<IOException>(() => fs.GetFileInfoNoFollow("tree"));
            }
            else
            {
                Assert.Equal(Block, fs.GetFileLength("tree"));
            }

            Assert.Equal(1, fs.GetFileLength("ok"));
        }
    }

    [Theory]
    [InlineData(255, 32, 1005)]
    [InlineData(256, 31, 1005)]
    [InlineData(256, 32, 2005)]
    [InlineData(256, 33, 1005)]
    [InlineData(257, 32, 5002)]
    [InlineData(257, 32, 2)]
    public void ReservedBitmapCollisionAfterSampleRemainsLocal(int groups, int survivors, int address)
    {
        var image = ReservationImage(groups, survivors, out _);
        var last = groups - 1;
        Write32(image, (2 * Block) + (last * 32), address);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            Assert.False(fs.IsBlockAllocated(31));
            var position = raw.Position;
            var error = Assert.Throws<IOException>(() => fs.IsBlockAllocated((last * 32) + 1));
            Assert.Contains("block bitmap location", error.Message);
            Assert.Equal(position, raw.Position);
            Assert.False(fs.IsInodeAllocated((last * 16) + 1));
            if (address == 1005)
            {
                Assert.Throws<IOException>(() => fs.IsBlockAllocated((5 * 32) + 1));
            }
            else if (address == 2005)
            {
                Assert.Throws<IOException>(() => fs.IsInodeAllocated((5 * 16) + 1));
            }
        }
    }

    [Theory]
    [InlineData(false, 6007L)]
    [InlineData(true, (long)uint.MaxValue)]
    public void ReservedBitmapStillRequiresValidPlacement(bool flex, long address)
    {
        var image = ReservationImage(256, 32, out _);
        if (!flex)
        {
            Write32(image, Block + 96, 0x42);
            image[Block + 372] = 0;
        }

        Write32(image, (2 * Block) + (255 * 32), address);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var position = raw.Position;
        Assert.Contains("block bitmap location", Assert.Throws<IOException>(() => fs.IsBlockAllocated(8161)).Message);
        Assert.Equal(position, raw.Position);
    }

    [Theory]
    [InlineData(6007, true, false)]
    [InlineData(6008, false, true)]
    [InlineData(6006, false, false)]
    public void ReservedBitmapLocationsStillExcludeMmp(int mmp, bool blockConflict, bool inodeConflict)
    {
        var image = ReservationImage(256, 32, out _);
        image[Block + 97] |= 1;
        Write32(image, Block + 360, mmp);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            Assert.False(fs.IsBlockAllocated(31));
            Assert.False(fs.IsInodeAllocated(12));
            if (blockConflict)
            {
                Assert.Contains("block bitmap location", Assert.Throws<IOException>(() => fs.IsBlockAllocated(8161)).Message);
            }
            else
            {
                Assert.False(fs.IsBlockAllocated(8161));
            }

            if (inodeConflict)
            {
                Assert.Contains("inode bitmap location", Assert.Throws<IOException>(() => fs.IsInodeAllocated(4081)).Message);
            }
            else
            {
                Assert.False(fs.IsInodeAllocated(4081));
            }
        }
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(3, 3)]
    [InlineData(4, 6)]
    [InlineData(5, 1)]
    [InlineData(8, 2)]
    [InlineData(12, 1)]
    [InlineData(13, 1)]
    public void ReservedPreallocationFailsBeforeClipping(int physical, int length)
    {
        var image = Tree(0);
        Write32(image, 2 * Block, 12);
        Write32(image, 2 * Block + 4, 13);
        Write32(image, Inode + 4, 0);
        Write32(image, Inode + 28, length * 2);
        Write16(image, Root + 16, 0x8000 + length);
        Write32(image, Root + 20, physical);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("tree"));
        Assert.Contains("reserved metadata", Assert.Throws<IOException>(() => fs.GetFileInfoNoFollow("tree")).Message);
        Assert.Throws<IOException>(() => fs.OpenFile("tree", FileMode.Open, FileAccess.Read));
        Assert.Equal(1, fs.GetFileLength("ok"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReservedExtentCheckedInContainingNode(bool index)
    {
        var image = Tree(1);
        Write32(image, index ? Root + 16 : Child * Block + 20, Table / Block);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        if (index)
        {
            Assert.Contains("reserved metadata", Assert.Throws<IOException>(() => fs.GetFileLength("tree")).Message);
            return;
        }

        Assert.Equal(Block, fs.GetFileLength("tree"));
        Assert.Contains("reserved metadata", Assert.Throws<IOException>(() => fs.ReadAllBytes("tree")).Message);
        Assert.Throws<IOException>(() => fs.PathToExtents("tree").First());
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(1, Blocks - 2)]
    [InlineData(0, 9)]
    public void LegalPreallocationMayReachBothExclusiveLimits(int size, int physical)
    {
        var image = Tree(0);
        Write32(image, Inode + 4, size);
        Write32(image, Root + 12, uint.MaxValue - 2);
        Write16(image, Root + 16, 0x8002);
        Write32(image, Root + 20, physical);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(new byte[size], fs.ReadAllBytes("tree"));
        Assert.Empty(fs.PathToClusters("tree"));
        Assert.Empty(fs.PathToExtents("tree"));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public void IncreasingStartsCannotHideLocalOverlap(int depth, bool unwritten)
    {
        var image = Tree(depth);
        var leaf = depth == 0 ? Root : Child * Block;
        Header(image, leaf, 0, 2, depth == 0 ? 4 : Capacity);
        Write16(image, leaf + 16, unwritten ? 0x8002 : 2);
        Leaf(image, leaf + 24, 1, Data + 2);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        if (depth == 0)
        {
            Assert.Throws<IOException>(() => fs.GetFileLength("tree"));
        }
        else
        {
            Assert.Equal(Block, fs.GetFileLength("tree"));
            Assert.Throws<IOException>(() => fs.GetAllocatedClustersCount("tree"));
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task InvalidLaterRecordPreventsPublicationFromWholeExternalLeaf(bool checksum, bool damageChecksum, bool overflow)
    {
        var image = Tree(1);
        const int leaf = Child * Block;
        Header(image, leaf, 0, 2, Capacity);
        Leaf(image, leaf + 24, 2, overflow ? Data + 1 : Blocks);
        if (overflow)
        {
            Write32(image, leaf + 24, uint.MaxValue);
        }

        if (checksum)
        {
            ProtectExtentTree(image, Block, true, 0x12345678, Child);
            if (damageChecksum)
            {
                image[leaf + 36] ^= 1;
            }
        }

        using var raw = new TracedImage(image);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        Assert.DoesNotContain(Child, raw.Visited);
        var bytes = new byte[] { 0xcc };
        var expected = damageChecksum ? "Invalid ext extent block checksum" : "Invalid allocation extent range";
#if NETCOREAPP
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            file.ReadAsync(bytes.AsMemory(), new CancellationToken(true)).AsTask());
        Assert.DoesNotContain(Child, raw.Visited);
        Assert.Throws<IOException>(() => file.Read(bytes.AsSpan()));
        await Assert.ThrowsAsync<IOException>(() => file.ReadAsync(bytes.AsMemory()).AsTask());
#endif
        Assert.Equal(expected, Assert.Throws<IOException>(() => file.GetExtentsInRange(0, 1).First()).Message);
        Assert.Equal(expected, Assert.Throws<IOException>(() => file.Read(bytes, 0, 1)).Message);
        Assert.Equal(expected, (await Assert.ThrowsAsync<IOException>(() => file.ReadAsync(bytes, 0, 1))).Message);
        Assert.Equal(0xcc, bytes[0]);
        Assert.Equal(0, file.Position);
        Assert.Throws<IOException>(() => fs.PathToClusters("tree").First());
        Assert.Throws<IOException>(() => fs.PathToExtents("tree").First());
        Assert.Throws<IOException>(() => fs.GetAllocatedClustersCount("tree"));
        Assert.Contains(Child, raw.Visited);
        Assert.DoesNotContain(Data, raw.Visited);
        Assert.Equal(new byte[] { 0x55 }, fs.ReadAllBytes("ok"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidExternalLeafCannotSupplySyntheticZeroes(bool unwritten)
    {
        var image = Tree(1);
        const int leaf = Child * Block;
        Write32(image, Inode + 4, 2 * Block);
        Header(image, leaf, 0, 2, Capacity);
        Leaf(image, leaf + 24, 2, Blocks);
        if (unwritten)
        {
            Write16(image, leaf + 16, 0x8002);
        }

        // Block one is a gap or unwritten. The invalid record starts exactly at EOF.
        using var raw = new TracedImage(image);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        var bytes = new byte[] { 0xcc };
        file.Position = Block;
        Assert.Throws<IOException>(() => file.Read(bytes, 0, 1));
        await Assert.ThrowsAsync<IOException>(() => file.ReadAsync(bytes, 0, 1));
        Assert.Equal(Block, file.Position);
        Assert.Equal(0xcc, bytes[0]);
        Assert.DoesNotContain(Data + 1, raw.Visited);
    }

    [Fact]
    public void InvalidExternalLeafCannotPublishDirectoryEntries()
    {
        var image = CreateImage();
        const int directory = Table + 256;
        const int leaf = Child * Block;
        Write32(image, directory + 32, 0x80000);
        Header(image, directory + 40, 1, 1, 4);
        Index(image, directory + 52, 0, Child);
        Header(image, leaf, 0, 2, Capacity);
        Leaf(image, leaf + 12, 0, DirectoryBlock);
        Leaf(image, leaf + 24, 1, Blocks);
        using var raw = new TracedImage(image);
        using (var fs = new ExtFileSystem(raw))
        {
            Assert.DoesNotContain(Child, raw.Visited);
            Assert.Throws<IOException>(() => fs.GetFileSystemEntries("").ToArray());
            Assert.Throws<IOException>(() => fs.GetFileLength("tree"));
            Assert.Contains(Child, raw.Visited);
            Assert.DoesNotContain(DirectoryBlock, raw.Visited);
        }

        // A valid off-EOF allocation allows the same directory block on a fresh mount.
        Write32(image, leaf + 32, Blocks - 1);
        using var reopened = new ExtFileSystem(raw);
        Assert.Equal(Block, reopened.GetFileLength("tree"));
        Assert.Contains(DirectoryBlock, raw.Visited);
    }

    /// <summary>Record block selections on the raw stream, including seeks before async reads.</summary>
    private sealed class TracedImage(byte[] image) : MemoryStream(image, writable: false)
    {
        internal HashSet<int> Visited { get; } = new();

        public override long Position
        {
            get => base.Position;
            set
            {
                Visited.Add((int)(value / Block));
                base.Position = value;
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ByteRunsLeavePendingZeroesUntouchedOnLaterFailure(bool unwritten)
    {
        var image = Tree(1);
        Write32(image, Inode + 4, 4 * Block);
        Header(image, Root, 1, 2, 4);
        Index(image, Root + 24, 3, Child + 1);
        if (unwritten)
        {
            Header(image, Child * Block, 0, 2, Capacity);
            Leaf(image, (Child * Block) + 24, 1, 18);
            Write16(image, (Child * Block) + 28, 0x8001);
            image[18 * Block] = 0xee;
        }

        using var raw = new TracedImage(image);
        using var fs = new ExtFileSystem(raw);
        await CheckReads(fs, Block, 2 * Block, new byte[2 * Block]);
        Assert.DoesNotContain(Child + 1, raw.Visited);

        var expected = new byte[4 * Block];
        expected[0] = 0x31;
        expected[1] = 0x32;
        await CheckByteRunFailure(fs, raw, expected.Length, expected.Take(Block).ToArray(), "Invalid extent header magic",
            Child, Data, Child + 1);

        Header(image, (Child + 1) * Block, 0, 1, Capacity);
        Leaf(image, ((Child + 1) * Block) + 12, 3, 19);
        image[19 * Block] = 0x52;
        expected[3 * Block] = 0x52;
        await CheckReads(fs, 1, expected.Length, expected.Skip(1).ToArray());
        using var reopened = new ExtFileSystem(new MemoryStream(image, writable: false));
        await CheckReads(reopened, 0, expected.Length, expected);
    }

    [Fact]
    public async Task ByteRunsValidateInheritedKeyAfterCopyingLastByte()
    {
        var image = Tree(2);
        Header(image, Root, 2, 2, 4);
        Index(image, Root + 24, 1, Child + 2);
        Header(image, Child * Block, 1, 2, Capacity);
        Index(image, (Child * Block) + 24, 1, Child + 3);
        using var raw = new TracedImage(image);
        using var fs = new ExtFileSystem(raw);
        await CheckByteRunFailure(fs, raw, 1, [0x31], "Extent index exceeds its parent range",
            Child, Child + 1, Data);

        Write16(image, (Child * Block) + 2, 1);
        await CheckReads(fs, 0, 1, [0x31]);
        using var reopened = new ExtFileSystem(new MemoryStream(image, writable: false));
        await CheckReads(reopened, 0, 1, [0x31]);
    }

    [Fact]
    public async Task ByteRunsResumeDataAfterLeadingGapAndAdjacentUnwrittenBlocks()
    {
        var image = Tree(0);
        const int length = (5 * Block) + 3;
        Write32(image, Inode + 4, length);
        Header(image, Root, 0, 4, 4);
        Leaf(image, Root + 12, 1, 18);
        Write16(image, Root + 16, 0x8001);
        Leaf(image, Root + 24, 2, 19);
        Write16(image, Root + 28, 0x8001);
        Leaf(image, Root + 36, 3, Data);
        Leaf(image, Root + 48, 4, Data + 1);
        image[18 * Block] = 0xee;
        image[19 * Block] = 0xff;
        image[(Data + 1) * Block] = 0x53;
        using var fs = new ExtFileSystem(new MemoryStream(image, writable: false));
        var expected = new byte[length];
        expected[3 * Block] = 0x31;
        expected[(3 * Block) + 1] = 0x32;
        expected[4 * Block] = 0x53;
        await CheckReads(fs, 0, length + 1, expected);
        await CheckReads(fs, (3 * Block) - 1, 2, [0, 0x31]);
    }

    private static async Task CheckByteRunFailure(ExtFileSystem fs, TracedImage raw, int count,
        byte[] prefix, string message, params int[] blocks)
    {
        using var file = fs.OpenRawFile(["tree"u8.ToArray()]);
        var bytes = new byte[count + 2];
        var expected = Enumerable.Repeat((byte)0xcc, bytes.Length).ToArray();
        prefix.CopyTo(expected, 1);

        void Reset()
        {
            raw.Visited.Clear();
            bytes.AsSpan().Fill(0xcc);
        }

        void Verify(IOException error)
        {
            Assert.Contains(message, error.Message);
            Assert.Equal(0, file.Position);
            Assert.Equal(expected, bytes);
            Assert.True(raw.Visited.SetEquals(blocks));
        }

        Reset();
        Verify(Assert.Throws<IOException>(() => file.Read(bytes, 1, count)));
        Reset();
        Verify(await Assert.ThrowsAsync<IOException>(() => file.ReadAsync(bytes, 1, count)));
#if NETCOREAPP
        Reset();
        Verify(Assert.Throws<IOException>(() => file.Read(bytes.AsSpan(1, count))));
        Reset();
        Verify(await Assert.ThrowsAsync<IOException>(() => file.ReadAsync(bytes.AsMemory(1, count)).AsTask()));
#endif
    }

    [Theory]
    [InlineData(2, 0)]
    [InlineData(5, 0)]
    [InlineData(5, 2)]
    [InlineData(5, 3)]
    public async Task IndexWalkChecksUnselectedEdgesAgainstEveryActiveIndex(int depth, int target)
    {
        var image = Tree(depth);
        var lastIndex = (Child + depth - 2) * Block;
        // The extra key lies beyond EOF, but the entire containing node must be valid.
        Header(image, lastIndex, 1, 2, Capacity);
        Index(image, lastIndex + 24, 1, Child + target);
        using var raw = new TracedImage(image);
        using var fs = new ExtFileSystem(raw);
        await CheckByteRunFailure(fs, raw, 1, [], "Cyclic extent index", Enumerable.Range(Child, depth - 1).ToArray());

        Write16(image, lastIndex + 2, 1);
        await CheckReads(fs, 0, 1, [0x31]);
        using var reopened = new ExtFileSystem(raw);
        await CheckReads(reopened, 0, 1, [0x31]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IndexWalkReplacesAncestryWhenResumingAtSibling(bool cycle)
    {
        var image = Tree(3);
        Write32(image, Inode + 4, 2 * Block);
        Header(image, Root, 3, 2, 4);
        const int right = Child + 3;
        Index(image, Root + 24, 1, right);
        Header(image, right * Block, 2, 2, Capacity);
        Index(image, (right * Block) + 12, 1, right + 1);
        // Only the current index is active here. The old branch's second slot is stale.
        Index(image, (right * Block) + 24, 2, cycle ? right : Child + 1);
        Header(image, (right + 1) * Block, 1, 1, Capacity);
        Index(image, ((right + 1) * Block) + 12, 1, right + 2);
        Header(image, (right + 2) * Block, 0, 1, Capacity);
        Leaf(image, ((right + 2) * Block) + 12, 1, Data + 1);

        using var raw = new TracedImage(image);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenRawFile(["tree"u8.ToArray()]);
        raw.Visited.Clear();
        Assert.Equal(new StreamExtent(0, Block), file.Extents.First());
        Assert.DoesNotContain(right, raw.Visited);
        using (var walk = file.Extents.GetEnumerator())
        {
            Assert.True(walk.MoveNext());
            raw.Visited.Clear();
            if (cycle)
            {
                Assert.Equal("Cyclic extent index", Assert.Throws<IOException>(() => walk.MoveNext()).Message);
                Assert.True(raw.Visited.SetEquals([right]));
            }
            else
            {
                Assert.True(walk.MoveNext());
                Assert.Equal(new StreamExtent(Block, Block), walk.Current);
                Assert.False(walk.MoveNext());
                Assert.True(raw.Visited.SetEquals(Enumerable.Range(right, 3)));
            }
        }

        Write16(image, (right * Block) + 2, 1);
        Assert.Equal(2, file.Extents.Count());
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 0)]
    public async Task IndexWalkRequiresExpectedChildDepthOnEveryRead(int depth, int wrongDepth)
    {
        var image = Tree(depth);
        using var raw = new TracedImage(image);
        using var fs = new ExtFileSystem(raw);
        await CheckReads(fs, 0, 1, [0x31]);
        Write16(image, (Child * Block) + 6, wrongDepth);
        await CheckByteRunFailure(fs, raw, 1, [], "Invalid extent tree depth", Child);
        Write16(image, (Child * Block) + 6, depth - 1);
        await CheckReads(fs, 0, 1, [0x31]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    public void LeafCursorKeepsLogicalWalksIndependent(int depth)
    {
        var image = Tree(depth);
        var leaf = depth == 0 ? Root : (Child + depth - 1) * Block;
        Write32(image, Inode + 4, (4 * Block) + 1);
        for (var level = 0; level < depth; level++)
        {
            var node = level == 0 ? Root : (Child + level - 1) * Block;
            Write32(image, node + 12, 1);
        }

        Header(image, leaf, 0, 3, depth == 0 ? 4 : Capacity);
        Leaf(image, leaf + 12, 1, Data);
        Leaf(image, leaf + 24, 3, Data + 1);
        Leaf(image, leaf + 36, 4, 18);
        using var raw = new TracedImage(image);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenRawFile(["tree"u8.ToArray()]);
        raw.Visited.Clear();
        Assert.Empty(file.GetExtentsInRange(0, Block));
        Assert.Equal(0, file.ReadByte());
        Assert.Empty(raw.Visited);

        var expected = new StreamExtent[] { new(Block, Block), new(3 * Block, Block), new(4 * Block, 1) };
        var sequence = file.Extents;
        using var first = sequence.GetEnumerator();
        using (var second = sequence.GetEnumerator())
        {
            Assert.Empty(raw.Visited);
            Assert.True(first.MoveNext());
            Assert.Equal(expected[0], first.Current);
            Assert.True(first.MoveNext());
            Assert.Equal(expected[1], first.Current);
            Assert.True(second.MoveNext());
            Assert.Equal(expected[0], second.Current);
            Assert.Equal(expected[1], first.Current);
        }

        Assert.Equal(expected, sequence);
        Assert.True(first.MoveNext());
        Assert.Equal(expected[2], first.Current);
        Assert.False(first.MoveNext());
        Assert.False(first.MoveNext());
        Assert.Equal(1, file.Position);
    }

#if NETCOREAPP
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    public async Task LeafCursorRetainsDecodedEntriesAcrossSuspension(int depth)
    {
        var image = Tree(depth);
        var leaf = depth == 0 ? Root : (Child + depth - 1) * Block;
        Write32(image, Inode + 4, 4 * Block);
        Header(image, leaf, 0, 2, depth == 0 ? 4 : Capacity);
        Leaf(image, leaf + 24, 2, Data + 1);
        image[(Data + 1) * Block] = 0x52;
        using var raw = new PausedPayloadImage(image);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        var bytes = Enumerable.Repeat((byte)0xcc, 4 * Block).ToArray();
        var read = file.ReadAsync(bytes.AsMemory());
        Assert.False(read.IsCompleted);
        Assert.Equal(Data * Block, raw.Position);
        Assert.Equal(0xcc, bytes[0]);
        Assert.Equal(0, file.Position);

        // Only a new external walk should observe the changed on-disk pointer.
        Write32(image, leaf + 32, Blocks);
        raw.Resume();
        Assert.Equal(bytes.Length, await read);
        Assert.Equal(0x31, bytes[0]);
        Assert.Equal(0x52, bytes[2 * Block]);
        Assert.All(bytes[Block..(2 * Block)], value => Assert.Equal(0, value));
        Assert.All(bytes[(3 * Block)..], value => Assert.Equal(0, value));

        file.Position = 2 * Block;
        if (depth != 0)
        {
            Assert.Throws<IOException>(() => file.ReadByte());
            Assert.Equal(2 * Block, file.Position);
        }

        Write32(image, leaf + 32, Data);
        Assert.Equal(depth == 0 ? 0x52 : 0x31, file.ReadByte());
        using var reopened = new ExtFileSystem(new MemoryStream(image, writable: false));
        await CheckReads(reopened, 2 * Block, 1, [0x31]);
    }

    private sealed class PausedPayloadImage(byte[] image) : MemoryStream(image, writable: false)
    {
        private readonly TaskCompletionSource<bool> _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Resume() => _resume.SetResult(true);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await _resume.Task.ConfigureAwait(false);
            return await base.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
    }
#endif

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task LeafIterationPreservesMixedRunsAtEveryDepth(int depth)
    {
        var image = Tree(depth);
        const int length = (4 * Block) + 2;
        Write32(image, Inode + 4, length);
        var leaf = depth == 0 ? Root : (Child + depth - 1) * Block;
        Header(image, leaf, 0, 4, depth == 0 ? 4 : Capacity);
        Leaf(image, leaf + 12, 0, Data);
        Leaf(image, leaf + 24, 1, Data + 1);
        Leaf(image, leaf + 36, 3, 18);
        Write16(image, leaf + 40, 0x8001);
        Leaf(image, leaf + 48, 4, 19);
        image[(Data + 1) * Block] = 0x42;
        image[18 * Block] = 0xee;
        image[19 * Block] = 0x43;

        using var raw = new TracedImage(image);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenRawFile(["tree"u8.ToArray()]);
        file.Position = 17;
        raw.Visited.Clear();
        var logical = new StreamExtent[] { new(0, Block), new(Block, Block), new(4 * Block, 2) };
        Assert.Equal(logical, file.Extents);
        Assert.Equal(depth, raw.Visited.Count);
        Assert.Equal(new StreamExtent[] { new(Block - 1, 1), new(Block, Block), new(4 * Block, 2) },
            file.GetExtentsInRange(Block - 1, long.MaxValue));
        Assert.Empty(file.GetExtentsInRange(2 * Block, 2 * Block));
        Assert.Equal(17, file.Position);
        Assert.Equal(new StreamExtent[] { new(Data * Block, Block), new((Data + 1) * Block, Block),
            new(18 * Block, Block), new(19 * Block, 2) }, fs.PathToExtents("tree"));
        Assert.Equal(new long[] { Data, Data + 1, 18, 19 }, fs.PathToClusters("tree").Select(c => c.Offset));
        Assert.Equal(4, fs.GetAllocatedClustersCount("tree"));

        var expected = new byte[length];
        expected[0] = 0x31;
        expected[1] = 0x32;
        expected[Block] = 0x42;
        expected[4 * Block] = 0x43;
        await CheckReads(fs, 0, length + 1, expected);
        Assert.DoesNotContain(18, raw.Visited);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LeafIterationRejectsOnlyVisitedEmptyChildren(bool right)
    {
        var image = Tree(1);
        Write32(image, Inode + 4, 2 * Block);
        Header(image, Root, 1, 2, 4);
        Index(image, Root + 24, 1, Child + 1);
        Header(image, (Child + 1) * Block, 0, 1, Capacity);
        Leaf(image, ((Child + 1) * Block) + 12, 1, Data + 1);
        var damaged = right ? Child + 1 : Child;
        var count = (damaged * Block) + 2;
        Write16(image, count, 0);
        using var raw = new TracedImage(image);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        raw.Visited.Clear();
        Assert.Single(file.GetExtentsInRange(right ? 0 : Block, Block));
        Assert.DoesNotContain(damaged, raw.Visited);
        var sequence = file.Extents;
        using var walk = sequence.GetEnumerator();
        if (right)
        {
            Assert.True(walk.MoveNext());
            Assert.Equal(new StreamExtent(0, Block), walk.Current);
            Assert.DoesNotContain(damaged, raw.Visited);
        }

        Assert.Contains("Empty indexed extent leaf", Assert.Throws<IOException>(() => walk.MoveNext()).Message);
        Assert.Throws<IOException>(() => fs.GetAllocatedClustersCount("tree"));
        Write16(image, count, 1);
        Assert.Equal(new StreamExtent[] { new(0, Block), new(Block, Block) }, sequence);
        Assert.Equal(2, fs.GetAllocatedClustersCount("tree"));
    }

    [Fact]
    public void LeafIterationKeepsSuspendedEntriesIndependentOfFreshValidation()
    {
        var image = Tree(1);
        Write32(image, Inode + 4, 2 * Block);
        Header(image, Child * Block, 0, 2, Capacity);
        var second = (Child * Block) + 24;
        Leaf(image, second, 1, Data + 1);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var sequence = fs.PathToExtents("tree");
        using var original = sequence.GetEnumerator();
        Assert.True(original.MoveNext());
        Write32(image, second + 8, Blocks);
        Assert.Throws<IOException>(() => sequence.First());
        Write32(image, second + 8, 18);
        using var repaired = sequence.GetEnumerator();
        Assert.True(repaired.MoveNext());
        Assert.True(original.MoveNext());
        Assert.Equal(new StreamExtent((Data + 1) * Block, Block), original.Current);
        Assert.True(repaired.MoveNext());
        Assert.Equal(new StreamExtent(18 * Block, Block), repaired.Current);
        Assert.False(original.MoveNext());
        Assert.False(repaired.MoveNext());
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

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(Block, 1)]
    [InlineData(Block + 1, 2)]
    public void AllocationClipsPreallocationAtFileSize(int size, int expected)
    {
        var image = Tree(0);
        Write32(image, Inode + 4, size);
        Write16(image, Root + 16, 0x8003);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        Assert.Empty(file.Extents);
        if (expected == 0)
        {
            Assert.Empty(fs.PathToClusters("tree"));
        }
        else
        {
            var first = fs.PathToClusters("tree").First();
            Assert.Equal(Data, first.Offset);
            Assert.Equal(expected, first.Count);
        }
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(Blocks - 1, 2)]
    [InlineData(Blocks, 1)]
    public void AllocationRejectsInvalidPhysicalRunBeforeClipping(int physical, int length)
    {
        var image = Tree(0);
        Write32(image, Root + 20, physical);
        Write16(image, Root + 16, length);
        RejectAllocation(image);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void AllocationRejectsOverlapAcrossLeafOrIndexKeys(int depth)
    {
        var image = Tree(depth);
        Header(image, Root, depth, 2, 4);
        Write16(image, (depth == 0 ? Root : Child * Block) + 16, 2);
        if (depth == 0)
        {
            Leaf(image, Root + 24, 1, Data + 2);
        }
        else
        {
            Index(image, Root + 24, 1, Child + 1);
            Header(image, (Child + 1) * Block, 0, 1, Capacity);
            Leaf(image, (Child + 1) * Block + 12, 1, Data + 2);
        }

        RejectAllocation(image);
    }

    [Theory]
    [InlineData(1, 1, 19)]
    [InlineData(2, 1, 19)]
    [InlineData(1, 2, 19)]
    [InlineData(2, 2, 20)]
    [InlineData(2, 0x8002, 19)]
    public async Task InheritedBoundaryProtectsOnlyTheCrossingRun(int depth, int encoded, int rightData)
    {
        // The left branch maps 0, skips 1, then claims block 2 and possibly 3.
        // Only the root supplies the limit, even with an intermediate index.
        var image = Tree(depth);
        Write32(image, Inode + 4, 4 * Block);
        Header(image, Root, depth, 2, 4);
        var left = (Child + depth - 1) * Block;
        Header(image, left, 0, 2, Capacity);
        Leaf(image, left + 24, 2, 18);
        Write16(image, left + 28, encoded);
        var right = Child + depth;
        Index(image, Root + 24, 3, right);
        if (depth == 2)
        {
            Header(image, right * Block, 1, 1, Capacity);
            Index(image, (right * Block) + 12, 3, right + 1);
            right++;
        }

        Header(image, right * Block, 0, 1, Capacity);
        Leaf(image, (right * Block) + 12, 3, rightData);
        image[(Data + 1) * Block - 1] = 0x44;
        image[18 * Block] = 0x66;
        image[rightData * Block] = 0x77;
        using var raw = new TracedImage(image);
        using var fs = new ExtFileSystem(raw);
        await CheckReads(fs, 3 * Block, 1, [0x77]);
        Assert.DoesNotContain(Child, raw.Visited);
        raw.Visited.Clear();
        await CheckReads(fs, Block - 1, 2, [0x44, 0]);
        Assert.Equal(Data, fs.PathToClusters("tree").First().Offset);
        Assert.DoesNotContain(Child + depth, raw.Visited);
        if (encoded == 1)
        {
            await CheckReads(fs, 2 * Block, 1, [0x66]);
            Assert.Equal(3, fs.GetAllocatedClustersCount("tree"));
            return;
        }

        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        file.Position = Block - 1;
        using var logical = file.Extents.GetEnumerator();
        Assert.True(logical.MoveNext());
        Assert.Equal(new StreamExtent(0, Block), logical.Current);
        Assert.Throws<IOException>(() => logical.MoveNext());
        Assert.Throws<IOException>(() => file.GetExtentsInRange(2 * Block, 1).First());
        Assert.Equal(Block - 1, file.Position);
        Assert.DoesNotContain(Child + depth, raw.Visited);
        raw.Visited.Clear();
        Assert.Equal(new StreamExtent(3 * Block, 1), Assert.Single(file.GetExtentsInRange(3 * Block, 1)));
        Assert.DoesNotContain(Child, raw.Visited);
        raw.Visited.Clear();
        var bytes = Enumerable.Repeat((byte)0xcc, Block + 2).ToArray();
        var expected = (byte[])bytes.Clone();
        expected[0] = 0x44;
        Assert.Throws<IOException>(() => file.Read(bytes, 0, bytes.Length));
        Assert.Equal(expected, bytes);
        Assert.Equal(Block - 1, file.Position);
        file.Position = 2 * Block;
        await Assert.ThrowsAsync<IOException>(() => file.ReadAsync(bytes, 1, 1));
        Assert.Equal(expected, bytes);
        Assert.Equal(2 * Block, file.Position);
        using var clusters = fs.PathToClusters("tree").GetEnumerator();
        using var extents = fs.PathToExtents("tree").GetEnumerator();
        Assert.True(clusters.MoveNext());
        Assert.True(extents.MoveNext());
        Assert.Equal(Data, clusters.Current.Offset);
        Assert.Equal(Data * Block, extents.Current.Start);
        Assert.Throws<IOException>(() => clusters.MoveNext());
        Assert.Throws<IOException>(() => extents.MoveNext());
        Assert.Throws<IOException>(() => fs.GetAllocatedClustersCount("tree"));
        Assert.DoesNotContain(18, raw.Visited);
        Assert.DoesNotContain(Child + depth, raw.Visited);
        await CheckReads(fs, 3 * Block, 1, [0x77]);
    }

    private static void RejectAllocation(byte[] image)
    {
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.PathToClusters("tree").First());
        Assert.Throws<IOException>(() => fs.PathToClusters("tree").First());
        Assert.Equal(new byte[] { 0x55 }, fs.ReadAllBytes("ok"));
    }

#if NETCOREAPP
    [Theory]
    [InlineData("embedded")]
    [InlineData("count")]
    [InlineData("fragmented")]
    [InlineData("sparse")]
    public void AllocationCompletesInAChild(string scenario) => ChildProcessRunner.RunScenario(Group, scenario);

    private static Task<string> CheckEmbeddedAllocation(bool countFirst)
    {
        var path = Path.Combine("bar", "blah.txt");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var raw = Helpers.Helpers.LoadTestDataFileFromGZipFile("Ext", "data.ext4.dat.gz");
            using var fs = new ExtFileSystem(raw);
            Assert.Equal(12, fs.GetFileLength(path));
            Assert.Equal(Block, fs.ClusterSize);
            if (countFirst)
            {
                Assert.Equal(1, fs.GetAllocatedClustersCount(path));
            }

            // debugfs reports inode 16 and logical block zero at physical block 38.
            using var ranges = fs.PathToClusters(path).GetEnumerator();
            Assert.True(ranges.MoveNext());
            Assert.Equal(38, ranges.Current.Offset);
            Assert.Equal(1, ranges.Current.Count);
            Assert.False(ranges.MoveNext());
            Assert.Equal(1, fs.GetAllocatedClustersCount(path));
            Assert.Equal(38, Assert.Single(fs.PathToClusters(path)).Offset);
            var extent = Assert.Single(fs.PathToExtents(path));
            Assert.Equal(38912, extent.Start);
            Assert.Equal(12, extent.Length);
        }

        return Task.FromResult("complete");
    }

    private static Task<string> CheckFragmentedAllocation()
    {
        var image = Tree(2);
        Write32(image, Inode + 4, (9 * Block) + 1);
        Write32(image, Root + 12, 2);
        Header(image, Child * Block, 1, 2, Capacity);
        Index(image, (Child * Block) + 12, 2, Child + 1);
        Index(image, (Child * Block) + 24, 7, Child + 2);
        var first = (Child + 1) * Block;
        Header(image, first, 0, 2, Capacity);
        Leaf(image, first + 12, 2, Data);
        Leaf(image, first + 24, 4, 29);
        Write16(image, first + 28, 0x8002);
        var second = (Child + 2) * Block;
        Header(image, second, 0, 2, Capacity);
        Leaf(image, second + 12, 7, Data + 1);
        Leaf(image, second + 24, 10, Blocks - 1);
        var original = (byte[])image.Clone();
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var ranges = fs.PathToClusters("tree").ToArray();
        Assert.Equal(new long[] { Data, 29, Data + 1 }, ranges.Select(r => r.Offset));
        Assert.Equal(new long[] { 1, 2, 1 }, ranges.Select(r => r.Count));
        Assert.Equal(4, fs.GetAllocatedClustersCount("tree"));
        Assert.Equal(original, image);
        return Task.FromResult("complete");
    }

    private static Task<string> CheckSparseAllocation()
    {
        const long size = (long)uint.MaxValue * Block;
        var image = Tree(0);
        Write32(image, Block + 100, 8); // HUGE_FILE
        Write32(image, Inode + 4, size & uint.MaxValue);
        Write32(image, Inode + 108, size >> 32);
        Header(image, Root, 0, 0, 4);
        using (var raw = new MemoryStream(image, writable: false))
        using (var fs = new ExtFileSystem(raw))
        {
            Assert.Empty(fs.PathToClusters("tree"));
            Assert.Equal(0, fs.GetAllocatedClustersCount("tree"));
            using var file = fs.OpenRawFile(["tree"u8.ToArray()]);
            Assert.Empty(file.Extents);
        }

        Header(image, Root, 0, 1, 4);
        Write32(image, Root + 12, uint.MaxValue - 1);
        Write32(image, Root + 20, Blocks - 1);
        using (var raw = new MemoryStream(image, writable: false))
        using (var fs = new ExtFileSystem(raw))
        {
            using var file = fs.OpenRawFile(["tree"u8.ToArray()]);
            Assert.Equal(new StreamExtent(size - Block, Block), Assert.Single(file.Extents));
            Assert.Empty(file.GetExtentsInRange(0, size - Block));
            Assert.Equal(Blocks - 1, Assert.Single(fs.PathToClusters("tree")).Offset);
            Assert.Equal(1, fs.GetAllocatedClustersCount("tree"));
        }

        Write16(image, Root + 16, 2);
        Write32(image, Root + 20, Data);
        RejectAllocation(image);
        Write16(image, Root + 16, 1);
        Write32(image, Inode + 4, (size + 1) & uint.MaxValue);
        RejectAllocation(image);
        Write32(image, Inode + 108, uint.MaxValue);
        RejectAllocation(image);
        return Task.FromResult("complete");
    }

    internal const string GroupName = "ext-extent-tree";

    internal static IsolatedScenarioGroup Group { get; } = new(GroupName, typeof(ExtFileSystem).Assembly,
    [
        new("wide", "complete", CheckWideByteRuns, true),
        new("embedded", "complete", () => CheckEmbeddedAllocation(false), true),
        new("count", "complete", () => CheckEmbeddedAllocation(true), true),
        new("fragmented", "complete", CheckFragmentedAllocation, true),
        new("sparse", "complete", CheckSparseAllocation, true),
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
            Assert.Throws<IOException>(() => file.Extents.First());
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
        Write32(image, Block + 84, 11); // s_first_ino
        Write16(image, Block + 88, inodeSize);
        Write32(image, Block + 96, 0x42); // FILETYPE | EXTENTS
        Write32(image, 2 * Block + 8, Table / Block);
        var directory = Table + inodeSize;
        Write16(image, directory, 0x41ED);
        Write16(image, directory + 26, 2);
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
        Write16(image, inode + 26, 1);
        Write32(image, inode + 4, Block);
        Write32(image, inode + 32, 0x80000); // EXTENTS_FL
        Header(image, inode + 40, 0, 1, 4);
        Leaf(image, inode + 52, 0, Data);
        Write16(image, inode + inodeSize, 0x81A4);
        Write16(image, inode + inodeSize + 26, 1);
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