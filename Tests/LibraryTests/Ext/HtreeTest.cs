using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DiscUtils.Ext;

namespace LibraryTests.Ext;

public class HtreeTest
{
    private const int Block = 1024;
    private const int First = 8;
    private const uint Seed = 0x12345678;

    [Theory]
    [InlineData(1024, true, 1024)]
    [InlineData(4096, false, 4096)]
    [InlineData(65536, true, 65535)]
    [InlineData(65536, false, 0)]
    public void ReachedLeavesAreReadOnceInLogicalOrder(int size, bool checksum, int encoding)
    {
        var image = Image(size, checksum, true);
        var node = Data(image, 3, size);
        Put16(node, 4, encoding);
        if (checksum)
        {
            Seal(node, 8);
        }

        var original = (byte[])image.Clone();
        using var raw = new TraceStream(image, size);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("c"));
        Assert.Equal(new[] { 0, 3, 1, 2 }, raw.Blocks);
        Assert.Equal(new[] { "b", "c" }, fs.GetFileSystemEntries("").Select(Path.GetFileName));
        Assert.False(fs.Exists("a"));
        Assert.Single(fs.Root.GetFiles("b"));
        Assert.Equal(4, raw.Blocks.Count);
        Assert.Equal(original, image);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnreferencedLeafIsInvisibleEvenAfterLookup(bool listFirst)
    {
        var image = Image();
        var root = Data(image, 0);
        Put16(root, 34, 1);
        Put32(root, 36, 0xf0000001);
        Seal(root, 32);
        Data(image, 2).Clear();
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        if (listFirst)
        {
            Assert.Single(fs.GetFileSystemEntries(""));
        }

        Assert.False(fs.Exists("c"));
        Assert.True(fs.FileExists("b"));
        Assert.Equal("b", Path.GetFileName(Assert.Single(fs.GetFiles("", "*", SearchOption.AllDirectories))));
        Assert.Equal(new[] { 0, 1 }, raw.Blocks);
    }

    [Theory]
    [InlineData(0, 1020)]
    [InlineData(0, 1016)]
    [InlineData(0, 36)]
    [InlineData(3, 1023)]
    [InlineData(3, 1017)]
    [InlineData(3, 12)]
    [InlineData(2, 1022)]
    [InlineData(2, 1000)]
    public void DamagedReachableBlockNeverPublishesPartialResults(int block, int offset)
    {
        var image = Image(node: true);
        var data = Data(image, block);
        data[offset] ^= 1;
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.GetFileSystemEntries("").First());
        Assert.Throws<IOException>(() => fs.FileExists("b"));
        Assert.Throws<IOException>(() => fs.Exists("missing"));
        data[offset] ^= 1;
        Assert.Equal(2, fs.GetFiles("").Count());
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 4)]
    [InlineData(0, 6)]
    [InlineData(0, 8)]
    [InlineData(0, 12)]
    [InlineData(0, 16)]
    [InlineData(0, 18)]
    [InlineData(0, 21)]
    [InlineData(0, 24)]
    [InlineData(0, 29)]
    [InlineData(0, 31)]
    [InlineData(0, 32)]
    [InlineData(0, 34)]
    [InlineData(3, 0)]
    [InlineData(3, 4)]
    [InlineData(3, 6)]
    [InlineData(3, 7)]
    [InlineData(3, 8)]
    public void MatchingChecksumCannotAuthorizeInvalidHeader(int block, int offset)
    {
        var image = Image(node: true);
        var data = Data(image, block);
        data[offset] ^= 1;
        if (offset == 12)
        {
            data[offset] = 0;
        }

        Seal(data, block == 0 ? 32 : 8);
        Reject(image);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void CountAndCapacityCheckedBeforeSlicing(int block)
    {
        foreach (var field in new[] { 0, 2 })
        {
            var image = Image(node: true);
            Put16(Data(image, block), (block == 0 ? 32 : 8) + field, ushort.MaxValue);
            Reject(image);
        }
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(16)]
    [InlineData(18)]
    public void LegacyFallbackRestartsOnce(int reason)
    {
        var image = Image(checksum: false, node: reason == 16);
        var root = Data(image, 0);
        switch (reason)
        {
            case 4:
                root[28] = 3;
                break;
            case 5:
                root[28] = 6;
                break;
            case 6:
                root[31] = 1;
                break;
            case 7:
                root[30] = 2;
                break;
            case 9:
                Put16(root, 32, 500);
                break;
            case 10:
                Put16(root, 34, 0);
                break;
            case 16:
                Put32(Data(image, 3), 12, 3);
                break;
            case 18:
                Put32(root, 48, 2);
                break;
        }

        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(2, fs.GetFiles("").Count());
        Assert.Equal(reason == 16 ? new[] { 0, 3, 0, 1, 2, 3 } : new[] { 0, 0, 1, 2 }, raw.Blocks);
        Assert.True(fs.FileExists("b"));
    }

    [Theory]
    [InlineData(8, 0)]
    [InlineData(8, 4)]
    [InlineData(12, 0)]
    public void LegacyHeaderUsesDeclaredInfoLengthAndBoundedPadding(int length, int padding)
    {
        var image = Image(checksum: false);
        var root = Data(image, 0);
        Put16(root, 16, Block - 12 - padding);
        root[24] = 1;
        root[29] = (byte)length;
        root[31] = 0xfe;
        Slots(root, 24 + length, false, 1);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.Single(fs.GetFileSystemEntries(""));
        Assert.Equal(new[] { 0, 1 }, raw.Blocks);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void InvalidLegacyRootCannotBeRecovered(int fault)
    {
        var image = Image(checksum: false);
        var root = Data(image, 0);
        Put16(root, 16, Block - 16);
        switch (fault)
        {
            case 0:
                root[^1] = 1;
                break;
            case 1:
                Put16(root, 16, Block - 20);
                break;
            case 2:
                root[29] = 7;
                break;
            case 3:
                Put16(root, 34, 124);
                break;
        }

        Reject(image);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InvalidChildDoesNotTriggerRecovery(bool checksum)
    {
        var image = Image(checksum: checksum);
        var root = Data(image, 0);
        Slots(root, 32, checksum, 1, 3);
        Reject(image);
        Slots(root, 32, checksum, 1, 2);
        Data(image, 2).Clear();
        Reject(image);
    }

    [Fact]
    public void FullUnusedLeafDoesNotExposeDescendants()
    {
        var image = Image(checksum: false, node: true);
        Data(image, 0)[30] = 0;
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.Empty(fs.GetFileSystemEntries(""));
        Assert.Equal(new[] { 0, 3 }, raw.Blocks);
    }

    [Fact]
    public void RetryAfterLateIoErrorStartsAtRoot()
    {
        var image = Image();
        using var raw = new TraceStream(image, Block) { FailBlock = 2 };
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<EndOfStreamException>(() => fs.GetFileSystemEntries("").First());
        Assert.Equal(2, fs.GetFileSystemEntries("").Count());
        Assert.Equal(new[] { 0, 1, 2, 0, 1, 2 }, raw.Blocks);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FullRootAndNodeAcceptContinuedBoundaries(bool checksum)
    {
        var image = Image(checksum: checksum, node: true);
        var root = Data(image, 0);
        var node = Data(image, 3);
        Slots(node, 8, checksum, Enumerable.Repeat(1u, checksum ? 126 : 127).ToArray());
        using (var raw = new MemoryStream(image, writable: false))
        using (var fs = new ExtFileSystem(raw))
        {
            Assert.True(fs.FileExists("b"));
            Assert.False(fs.FileExists("c"));
        }

        root[30] = 0;
        Slots(root, 32, checksum, Enumerable.Repeat(2u, checksum ? 123 : 124).ToArray());
        using var reopened = new MemoryStream(image, writable: false);
        using var second = new ExtFileSystem(reopened);
        Assert.True(second.FileExists("c"));
        Assert.False(second.FileExists("b"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IndexRequiresCompatibleDirectoryFeatureForChecksums(bool checksum)
    {
        var image = Image(checksum: checksum);
        var header = image.AsSpan(Block, Block);
        Put32(header, 92, 0);
        if (checksum)
        {
            SuperBlockChecksumTest.UpdateChecksum(header);
            Reject(image);
        }
        else
        {
            Slots(Data(image, 0), 32, false, 1);
            using var raw = new MemoryStream(image, writable: false);
            using var fs = new ExtFileSystem(raw);
            Assert.Equal(2, fs.GetFiles("").Count());
        }
    }

    [Fact]
    public void LegacyGroupChecksumsDoNotRequireIndexTail()
    {
        var image = Image(checksum: false);
        var header = image.AsSpan(Block, Block);
        Put32(header, 100, 0x10);
        GroupDescriptorChecksumTest.UpdateLegacyChecksum(image.AsSpan(2 * Block, 32), header.Slice(104, 16), 0);
        Slots(Data(image, 0), 32, false, 1);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Single(fs.GetFiles(""));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IndexUsesDirectoryIdentityAndEffectiveSeed(bool explicitZero)
    {
        var image = Image();
        var header = image.AsSpan(Block, Block);
        Put32(header, 96, explicitZero ? 0x2002u : 2u);
        Put32(header, 0x270, 0);
        "0123456789ABCDEF"u8.CopyTo(header[104..]);
        var seed = explicitZero ? 0 : SuperBlockChecksumTest.ReferenceCrc32C(uint.MaxValue, header.Slice(104, 16));
        SuperBlockChecksumTest.UpdateChecksum(header);
        GroupDescriptorChecksumTest.UpdateMetadataChecksum(image.AsSpan(2 * Block, 32), 0, seed);
        InodeChecksumTest.UpdateChecksum(RootInode(image), 2, seed);
        for (var i = 1; i <= 2; i++)
        {
            DirectoryChecksumTest.Protect(Data(image, i), seed, 2, 17);
        }

        var root = Data(image, 0);
        root[100] = 42;
        Seal(root, 32, seed);
        root[100] ^= 1;
        using (var raw = new MemoryStream(image, writable: false))
        using (var fs = new ExtFileSystem(raw))
        {
            Assert.Equal(2, fs.GetFileSystemEntries("").Count());
        }

        Seal(root, 32, seed, 3);
        Reject(image);
        Seal(root, 32, seed, 2, 18);
        Reject(image);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InteriorBlocksCannotHaveMultipleRolesOrParents(bool repeated)
    {
        var image = Image(checksum: false, node: true);
        Slots(Data(image, 0), 32, false, 3, repeated ? 3u : 2u);
        Reject(image);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DuplicateNamesAcrossNodesRemainInvalid(bool checksum)
    {
        var image = Image(checksum: checksum, node: true);
        var inode = RootInode(image);
        Put32(inode, 4, 5 * Block);
        Put32(inode, 56, First + 4);
        InodeChecksumTest.UpdateChecksum(inode, 2, Seed);
        Slots(Data(image, 0), 32, checksum, 3, 4);
        Slots(Data(image, 3), 8, checksum, 1);
        var second = Data(image, 4);
        Put16(second, 4, Block);
        Slots(second, 8, checksum, 1, 2);
        using (var raw = new MemoryStream(image, writable: false))
        using (var fs = new ExtFileSystem(raw))
        {
            Assert.Equal(2, fs.GetFiles("").Count());
        }

        Data(image, 1).CopyTo(Data(image, 2));
        Reject(image);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void ChecksummedCyclesNeverFallBack(int target)
    {
        var image = Image(node: true);
        Slots(Data(image, 3), 8, true, (uint)target);
        Reject(image);
    }

    [Fact]
    public void ChecksummedIndexCannotUseLegacyRecovery()
    {
        var image = Image();
        var root = Data(image, 0);
        root[30] = 2;
        Seal(root, 32);
        Reject(image);
        root[30] = 0;
        Put32(root, 48, 2);
        Seal(root, 32);
        Reject(image);
        Put32(root, 48, 6);
        Put16(root, 16, Block - 16);
        Seal(root, 32);
        Reject(image);
    }

    [Fact]
    public void SparseDirectoryReadsOnlySelectedBlocks()
    {
        var image = Image(4096, false);
        var inode = image.AsSpan((5 * 4096) + 128, 128);
        Put32(inode, 4, 0x80000000);
        using (var raw = new TraceStream(image, 4096))
        using (var fs = new ExtFileSystem(raw))
        {
            Assert.Equal(2, fs.GetFiles("").Count());
            Assert.Equal(new[] { 0, 1, 2 }, raw.Blocks);
        }

        Put32(inode, 4, (3 * 4096) - 1);
        Reject(image);
        Put32(inode, 4, 0);
        Reject(image);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HolesAndUnwrittenLeavesCannotFormEmptyDirectories(bool unwritten)
    {
        var image = Image(65536, false);
        var inode = image.AsSpan((5 * 65536) + 128, 128);
        if (unwritten)
        {
            Put32(image, Block + 96, 0x40);
            Put32(inode, 32, 0x81000);
            var extent = inode.Slice(40, 60);
            extent.Clear();
            Put16(extent, 0, 0xf30a);
            Put16(extent, 2, 2);
            Put16(extent, 4, 4);
            Put16(extent, 16, 2);
            Put32(extent, 20, First);
            Put32(extent, 24, 2);
            Put16(extent, 28, 0x8001);
            Put32(extent, 32, First + 2);
        }
        else
        {
            Put32(inode, 48, 0);
        }

        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Contains("leaf in inode 2 at block 2",
            Assert.Throws<IOException>(() => fs.GetFileSystemEntries("").ToArray()).Message);
    }

    [Fact]
    public void FailedFallbackDiscardsNamesAndPreservesRetry()
    {
        var image = Image(checksum: false);
        Data(image, 0)[28] = 4;
        var last = Data(image, 2);
        Put16(last, 4, 0);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.FileExists("b"));
        Assert.Equal(new[] { 0, 0, 1, 2 }, raw.Blocks);
        Put16(last, 4, Block - 12);
        Assert.True(fs.FileExists("b"));
        Assert.Equal(2, fs.GetFiles("").Count());
        Assert.Equal(new[] { 0, 0, 1, 2, 0, 0, 1, 2 }, raw.Blocks);
    }

    [Fact]
    public void InvalidChildIndexFailsOnlyOnDescent()
    {
        var image = DirectoryChecksumTest.Image(directory: true);
        var child = image.AsSpan((5 * Block) + (11 * 128), 128);
        Put32(child, 4, Block);
        Put32(child, 32, 0x1000);
        Put32(child, 40, First + 3);
        InodeChecksumTest.UpdateChecksum(child, 12, Seed);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal("c", fs.Root.GetDirectories("*", SearchOption.AllDirectories).First().Name);
        Assert.DoesNotContain(3, raw.Blocks);
        using var iterator = fs.GetDirectories("", "*", SearchOption.AllDirectories).GetEnumerator();
        Assert.True(iterator.MoveNext());
        Assert.Equal("c", Path.GetFileName(iterator.Current));
        Assert.Contains("inode 12", Assert.Throws<IOException>(() => iterator.MoveNext()).Message);
        Assert.True(fs.FileExists("a"));
        Assert.Equal(3, fs.GetFileSystemEntries("").Count());
    }

    private static Span<byte> RootInode(byte[] image) => image.AsSpan((5 * Block) + 128, 128);

    private static void Reject(byte[] image)
    {
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.GetFileSystemEntries("").First());
        Assert.Throws<IOException>(() => fs.Exists("b"));
    }

    private sealed class TraceStream(byte[] image, int size) : MemoryStream(image, writable: false)
    {
        internal List<int> Blocks { get; } = new();
        internal int FailBlock { get; set; } = -1;

        public override long Position
        {
            get => base.Position;
            set
            {
                if (value >= First * size)
                {
                    var block = (int)(value / size) - First;
                    Blocks.Add(block);
                    if (block == FailBlock)
                    {
                        FailBlock = -1;
                        throw new EndOfStreamException();
                    }
                }

                base.Position = value;
            }
        }
    }

    private static Span<byte> Data(byte[] image, int block, int size = Block)
        => image.AsSpan((First + block) * size, size);

    private static void Put16(Span<byte> data, int offset, int value)
        => BinaryPrimitives.WriteUInt16LittleEndian(data[offset..], (ushort)value);

    private static void Put32(Span<byte> data, int offset, uint value)
        => BinaryPrimitives.WriteUInt32LittleEndian(data[offset..], value);

    /// <summary>Replace the first leaf with a root, optionally pointing through a fourth block.</summary>
    private static byte[] Image(int size = Block, bool checksum = true, bool node = false)
    {
        var image = DirectoryChecksumTest.Image(size);
        var inode = image.AsSpan((5 * size) + 128, 128);
        Put32(inode, 32, 0x1000);
        if (!checksum)
        {
            Put32(image, Block + 96, 0);
            Put32(image, Block + 100, 0);
        }

        var root = Data(image, 0, size);
        root.Clear();
        Put32(root, 0, 2);
        Put16(root, 4, 12);
        root[6] = 1;
        root[8] = (byte)'.';
        Put32(root, 12, 2);
        Put16(root, 16, size - 12);
        root[18] = 2;
        root[20] = (byte)'.';
        root[21] = (byte)'.';
        root[28] = 1;
        root[29] = 8;
        if (node)
        {
            Put32(inode, 4, (uint)(4 * size));
            Put32(inode, 52, First + 3);
            root[30] = 1;
            Slots(root, 32, checksum, 3);
            var interior = Data(image, 3, size);
            Put16(interior, 4, size == 65536 ? ushort.MaxValue : size);
            Slots(interior, 8, checksum, 2, 1, 1);
        }
        else
        {
            Slots(root, 32, checksum, 2, 1, 1);
        }

        InodeChecksumTest.UpdateChecksum(inode, 2, Seed);
        return image;
    }

    private static void Slots(Span<byte> block, int offset, bool checksum, params uint[] children)
    {
        Put16(block, offset, (block.Length - offset - (checksum ? 8 : 0)) / 8);
        Put16(block, offset + 2, children.Length);
        for (var i = 0; i < children.Length; i++)
        {
            if (i != 0)
            {
                Put32(block, offset + (8 * i), 5);
            }

            Put32(block, offset + (8 * i) + 4, children[i]);
        }

        if (checksum)
        {
            Put32(block, block.Length - 8, 0xde00000c);
            Seal(block, offset);
        }
    }

    /// <summary>Assemble only the used prefix and the actual tail, leaving the CRC field zero.</summary>
    private static void Seal(Span<byte> block, int offset, uint metadataSeed = Seed, uint owner = 2, uint generation = 17)
    {
        var length = offset + (8 * BinaryPrimitives.ReadUInt16LittleEndian(block[(offset + 2)..]));
        var input = new byte[length + 8];
        block[..length].CopyTo(input);
        block[^8..^4].CopyTo(input.AsSpan(length));
        var seed = DirectoryChecksumTest.OwnerSeed(metadataSeed, owner, generation);
        Put32(block, block.Length - 4, SuperBlockChecksumTest.ReferenceCrc32C(seed, input));
    }
}
