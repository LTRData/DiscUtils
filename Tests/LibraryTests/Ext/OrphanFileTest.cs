using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.Ext;

namespace LibraryTests.Ext;

/// <summary>Orphan metadata is verified on open, independently of namespace access and recovery.</summary>
public class OrphanFileTest
{
    private const int Block = 1024;
    private const int Table = 4 * Block;
    private const int Inode = Table + (11 * 256);
    private const int Map = Inode + 40;
    private const int Data = 27;
    private const uint Seed = 0xaf155dfd;
    private const uint Generation = 0x1234000c;

    [Fact]
    public void EncryptedOrphanFileCannotSupplyInternalMetadata()
    {
        var image = Image();
        image[Inode + 33] |= 8;
        RefreshInode(image);
        Reject(image, "Invalid ext encrypted internal inode 12");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void OnlyTheFileFeatureRequiresValidation(bool file, bool present)
    {
        var image = Image();
        Put32(image, Block + 92, file ? 0x1000u : 0);
        Put32(image, Block + 100, present ? 0x10400u : 0x400u);
        Put32(image, Block + 232, uint.MaxValue);
        RefreshHeader(image);
        image[Data * Block] ^= 1;
        if (file)
        {
            Reject(image, "Invalid ext orphan block checksum");
            image[Data * Block] ^= 1;
        }

        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Contains("other", fs.GetFileSystemEntries("").Select(Path.GetFileName));
        Assert.Throws<IOException>(() => fs.GetUnixFileInfo("other"));
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("alias"));
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    [InlineData(17u)]
    [InlineData(uint.MaxValue)]
    public void OrphanNumberMustBeWithinSpecialInodeRange(uint number)
    {
        var image = Image();
        Put32(image, Block + 640, number);
        RefreshHeader(image);
        Reject(image, "Invalid ext orphan inode number");
    }

    [Theory]
    [InlineData(12u)]
    [InlineData(16u)]
    public void DirectAccessIncludesReservedAndLastInodes(uint number)
    {
        var image = Image(checksum: false);
        Array.Copy(image, Inode, image, Table + (((int)number - 1) * 256), 256);
        Put32(image, Block + 640, number);
        Put32(image, Block + 84, 17);
        Open(image);
        image[((Data + 1) * Block) - 8] ^= 1;
        Reject(image, "Invalid ext orphan block magic");
    }

    [Fact]
    public void RootCollisionStillRequiresValidOrphanBlocks()
    {
        var image = Image();
        Put32(image, Block + 640, 2);
        RefreshHeader(image);
        Reject(image, "Invalid ext orphan block magic");
    }

    [Fact]
    public void InodeValidationPrecedesTailReads()
    {
        var image = Image();
        Put16(image, Inode + 26, 0);
        Reject(image, "Invalid ext inode checksum");
        RefreshInode(image);
        Reject(image, "Invalid ext link count");
        Put16(image, Inode + 26, 1);
        Put16(image, Inode, 0x21a4);
        RefreshInode(image);
        Reject(image, "Invalid ext orphan inode type");
        Put16(image, Inode, 0x41ed);
        RefreshInode(image);
        Open(image);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(Block - 1)]
    [InlineData(Block)]
    [InlineData(Block + 1)]
    public void OnlyCompleteBlocksAreRead(int size)
    {
        var image = Image();
        Put32(image, Inode + 4, (uint)size);
        Put32(image, Map + 4, Data + 1);
        RefreshInode(image);
        using var raw = new BoundedImage(image, (Data + (size / Block)) * Block);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(size >= Block ? (Data + 1) * Block : Inode + 256, raw.Position);
        Assert.True(raw.CanRead);
    }

    [Theory]
    [InlineData((512 * Block) - 1)]
    [InlineData(512 * Block)]
    [InlineData((512 * Block) + 1)]
    [InlineData(513 * Block)]
    public void LimitIsAppliedToBytesBeforeRounding(int size)
    {
        var image = Image(checksum: false);
        Array.Resize(ref image, 600 * Block);
        Put32(image, Block + 4, 600);
        Put32(image, Inode + 4, (uint)size);
        ExtentRoot(image, 1);
        Leaf(image, Map + 12, 0, 513, Data);
        for (var i = 0; i < size / Block && i < 512; i++)
        {
            Put32(image, ((Data + i + 1) * Block) - 8, 0x0b10ca04);
        }

        if (size > 512 * Block)
        {
            Reject(image, "Invalid ext orphan file size");
        }
        else
        {
            Open(image);
            image[((Data + (size / Block)) * Block) - 8] ^= 1;
            Reject(image, "Invalid ext orphan block magic");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChecksumsCoverSlotsAndPhysicalLocation(bool explicitSeed)
    {
        var image = Image(explicitSeed: explicitSeed);
        var seed = explicitSeed ? Seed : SuperBlockChecksumTest.ReferenceCrc32C(uint.MaxValue, image.AsSpan(Block + 104, 16));
        var data = image.AsSpan(Data * Block, Block);
        // Full, duplicated and out-of-range slot values are not dereferenced during structural validation.
        data[..^8].Fill(0xff);
        Protect(data, Data, seed);
        Open(image);
        data[^9] ^= 1;
        Reject(image, "Invalid ext orphan block checksum");
        data[^9] ^= 1;
        data.CopyTo(image.AsSpan((Data + 1) * Block));
        Put32(image, Map, Data + 1);
        RefreshInode(image, seed);
        Reject(image, "Invalid ext orphan block checksum");
        Protect(image.AsSpan((Data + 1) * Block, Block), Data + 1, seed);
        Open(image);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void EveryBlockRequiresMagicAndApplicableChecksum(int index)
    {
        foreach (var checksum in new[] { false, true })
        {
            var image = Image(checksum);
            Put32(image, Inode + 4, 3 * Block);
            for (var i = 0; i < 3; i++)
            {
                Put32(image, Map + (i * 4), (uint)(Data + i));
                Protect(image.AsSpan((Data + i) * Block, Block), (uint)(Data + i), Seed);
            }

            RefreshInode(image);
            var end = (Data + index + 1) * Block;
            image[end - 8] ^= 1;
            Reject(image, "Invalid ext orphan block magic");
            image[end - 8] ^= 1;
            image[end - 1] ^= 1;
            if (checksum)
            {
                Reject(image, "Invalid ext orphan block checksum");
                image[end - 1] ^= 1;
            }

            Open(image);
            Put32(image, Map + (index * 4), 0);
            RefreshInode(image);
            Reject(image, "Invalid ext orphan file hole");
        }
    }

    [Fact]
    public void UnwrittenMetadataUsesStoredBlocksAcrossFragmentedRuns()
    {
        var image = Image();
        Put32(image, Inode + 4, 4 * Block);
        ExtentRoot(image, 3);
        Leaf(image, Map + 12, 0, 1, Data);
        Leaf(image, Map + 24, 1, 0x8002, Data + 3);
        Leaf(image, Map + 36, 3, 1, Data + 1);
        RefreshInode(image);
        RefreshHeader(image);
        foreach (var p in new[] { Data + 3, Data + 4, Data + 1 })
        {
            Protect(image.AsSpan(p * Block, Block), (uint)p, Seed);
        }

        Open(image);
        image[(Data + 4) * Block] ^= 1;
        Reject(image, "Invalid ext orphan block checksum");
        image[(Data + 4) * Block] ^= 1;
        Put16(image, Map + 28, 0x8001);
        RefreshInode(image);
        Reject(image, "Invalid ext orphan file hole");
    }

    [Fact]
    public void ExternalMapRequiresItsOwnChecksumBeforeData()
    {
        var image = Image();
        ExtentRoot(image, 1);
        Put16(image, Map + 6, 1);
        Put32(image, Map + 16, 28);
        RefreshHeader(image);
        RefreshInode(image);
        const int node = 28 * Block;
        Put16(image, node, 0xf30a);
        Put16(image, node + 2, 1);
        Put16(image, node + 4, 84);
        Leaf(image, node + 12, 0, 1, Data);
        Reject(image, "Invalid ext extent block checksum");
        var input = new byte[8 + Block - 4];
        Put32(input, 0, 12);
        Put32(input, 4, Generation);
        Array.Copy(image, node, input, 8, Block - 4);
        Put32(image, node + Block - 4, SuperBlockChecksumTest.ReferenceCrc32C(Seed, input));
        Open(image);
    }

    [Fact]
    public void LegacyMappingReachesDoubleIndirectBlocks()
    {
        var image = Image(checksum: false);
        Array.Resize(ref image, 320 * Block);
        Put32(image, Block + 4, 320);
        Put32(image, Inode + 4, 269 * Block);
        Put32(image, Map + 48, 300);
        Put32(image, Map + 52, 301);
        Put32(image, 301 * Block, 302);
        for (var i = 0; i < 269; i++)
        {
            var pointer = i switch
            {
                < 12 => Map + (i * 4),
                < 268 => (300 * Block) + ((i - 12) * 4),
                _ => 302 * Block
            };
            Put32(image, pointer, (uint)(Data + i));
            Put32(image, ((Data + i + 1) * Block) - 8, 0x0b10ca04);
        }

        Open(image);
        Put32(image, 302 * Block, 320);
        Reject(image, "Invalid ext block pointer");
        Put32(image, 301 * Block, 0);
        Reject(image, "Invalid ext orphan file hole");
    }

    [Fact]
    public void BigallocChecksumUsesAllPhysicalBlockBits()
    {
        const int size = 4096;
        const long blocks = 5L << 30;
        const long physical = (1L << 32) + 65536;
        var header = SpaceAccountingTests.Header(2, blocks, 1 << 30, 32);
        Put32(header, 28, 17);
        Put32(header, 36, 32768);
        Put32(header, 92, 0x1000);
        Put32(header, 96, 0x20c0);
        Put32(header, 100, 0x600);
        Put16(header, 254, 64);
        header[0x175] = 1;
        Put32(header, 0x270, Seed);
        Put32(header, 640, 12);
        SuperBlockChecksumTest.UpdateChecksum(header);
        var descriptors = new byte[5 * 64];
        for (var i = 0; i < 5; i++)
        {
            var descriptor = descriptors.AsSpan(i * 64, 64);
            var first = (ulong)i << 30;
            for (var field = 0; field < 3; field++)
            {
                var location = first + 2 + (uint)field;
                BinaryPrimitives.WriteUInt32LittleEndian(descriptor[(4 * field)..], unchecked((uint)location));
                BinaryPrimitives.WriteUInt32LittleEndian(descriptor[(32 + (4 * field))..], (uint)(location >> 32));
            }

            GroupDescriptorChecksumTest.UpdateMetadataChecksum(descriptor, (uint)i, Seed);
        }

        using var raw = SpaceAccountingTests.CreateImage(header, descriptors, size, blocks);
        var table = new byte[size];
        Put16(table, 128, 0x41ed);
        Put32(table, 128 + 4, size);
        Put16(table, 128 + 26, 2);
        InodeChecksumTest.UpdateChecksum(table.AsSpan(128, 128), 2, Seed);
        const int inode = 11 * 128;
        Put16(table, inode, 0x81a4);
        Put16(table, inode + 26, 1);
        Put32(table, inode + 4, size);
        Put32(table, inode + 32, 0x80000);
        Put32(table, inode + 100, Generation);
        Put16(table, inode + 40, 0xf30a);
        Put16(table, inode + 42, 1);
        Put16(table, inode + 44, 4);
        Leaf(table, inode + 52, 0, 1, 65536);
        Put16(table, inode + 58, 1);
        InodeChecksumTest.UpdateChecksum(table.AsSpan(inode, 128), 12, Seed);
        raw.Position = 4 * size;
        raw.Write(table, 0, size);
        var data = new byte[size];
        Protect(data, 65536, Seed);
        raw.Position = physical * size;
        raw.Write(data, 0, size);
        Assert.StartsWith("Invalid ext orphan block checksum", Assert.Throws<IOException>(() => new ExtFileSystem(raw)).Message);
        Protect(data, physical, Seed);
        raw.Position = physical * size;
        raw.Write(data, 0, size);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(blocks, fs.TotalClusters);
    }

    [Fact]
    public void JournalAndRootErrorsStillPrecedeOrphanValidation()
    {
        var image = Image(checksum: false);
        Put32(image, Block + 92, 0x1004);
        Put32(image, Block + 96, 0x2006);
        Put32(image, Block + 224, 8);
        const int journal = Table + (7 * 256);
        Array.Copy(image, Inode, image, journal, 256);
        Put32(image, journal + 40, 32);
        image[((Data + 1) * Block) - 8] ^= 1;
        Reject(image, "Invalid ext block pointer");
        Put32(image, journal + 40, 31); // Zero journal contents must not mask required metadata errors.
        Put32(image, Table + 256 + 4, 0);
        Put16(image, Table + 256, 0x81a4);
        Reject(image, "Invalid ext type for inode 2");
        Put16(image, Table + 256, 0x41ed);
        Reject(image, "Zero directory size for ext root inode 2");
        Put32(image, Table + 256 + 4, Block);
        Reject(image, "Invalid ext orphan block magic");
        image[((Data + 1) * Block) - 8] ^= 1;
        Open(image);
    }

    [Fact]
    public void ShortBlockFailsWithoutTakingOwnership()
    {
        var image = Image();
        using var raw = new BoundedImage(image, ((Data + 1) * Block) - 1);
        Assert.Throws<EndOfStreamException>(() => new ExtFileSystem(raw));
        Assert.True(raw.CanRead);
        Open(image);
    }

    [Fact]
    public void NonLinuxCreatorStillRequiresBlockChecksum()
    {
        var image = Image();
        Put32(image, Block + 72, 1);
        RefreshHeader(image);
        image[Inode + 124] ^= 1;
        Open(image);
        image[Data * Block] ^= 1;
        Reject(image, "Invalid ext orphan block checksum");
    }

    [Fact]
    public void SymlinkCannotSupplyAnOrphanMap()
    {
        var image = Image();
        Put16(image, Inode, 0xa1ff);
        Put32(image, Inode + 4, 4);
        Put32(image, Inode + 28, 0);
        "file"u8.CopyTo(image.AsSpan(Map));
        RefreshInode(image);
        Reject(image, "Invalid ext orphan inode type");
    }

    [Fact]
    public void HighSizeAndInvalidTreeDepthFailBeforeOrphanData()
    {
        var image = Image();
        Put32(image, Inode + 108, 1);
        RefreshInode(image);
        Reject(image, "Invalid ext orphan file size");
        Put32(image, Inode + 108, 0);
        ExtentRoot(image, 1);
        Put16(image, Map + 6, 6);
        Put32(image, Map + 16, 28);
        RefreshInode(image);
        RefreshHeader(image);
        Reject(image, "Invalid extent tree depth");
    }

    [Fact]
    public void OrphanInodeCanBeInTheSecondGroup()
    {
        var image = Image(checksum: false);
        Put32(image, Block + 32, 16);
        Put32(image, Block + 36, 16);
        Put32(image, Block + 40, 8);
        Put32(image, (2 * Block) + 32, 18);
        Put32(image, (2 * Block) + 36, 19);
        Put32(image, (2 * Block) + 40, 21);
        const int second = (21 * Block) + (3 * 256);
        Array.Copy(image, Inode, image, second, 256);
        image.AsSpan(Inode, 256).Clear();
        Open(image);
        Put32(image, second + 40, 0);
        Reject(image, "Invalid ext orphan file hole");
    }

    [Fact]
    public void NumericAllocationIsIndependentOfTheOrphanIdentity()
    {
        var image = Image(checksum: false);
        using var raw = new MemoryStream(image, writable: false);
        using (var fs = new ExtFileSystem(raw))
        {
            Assert.False(fs.IsInodeAllocated(12));
            Assert.Throws<IOException>(() => fs.GetUnixFileInfo("other"));
        }

        image[(20 * Block) + 1] = 8;
        using var reopened = new ExtFileSystem(raw);
        Assert.True(reopened.IsInodeAllocated(12));
        Assert.Throws<IOException>(() => reopened.GetUnixFileInfo("other"));
    }

    [Fact]
    public void InlineOrphanDataCannotBeTreatedAsBlockPointers()
    {
        var image = Image();
        Put32(image, Inode + 32, 0x10000000);
        RefreshInode(image);
        using var raw = new MemoryStream(image, writable: false);
        Assert.Throws<NotSupportedException>(() => new ExtFileSystem(raw));
    }

    [Fact]
    public void ChecksumFailureStopsBeforeLaterBlocks()
    {
        var image = Image();
        Put32(image, Inode + 4, 2 * Block);
        Put32(image, Map + 4, Data + 1);
        RefreshInode(image);
        Put32(image, ((Data + 1) * Block) - 4, 0);
        using var raw = new BoundedImage(image, (Data + 1) * Block);
        Assert.Equal("Invalid ext orphan block checksum in inode 12 at block 0",
            Assert.Throws<IOException>(() => new ExtFileSystem(raw)).Message);
    }

    [Theory]
    [InlineData(0u, 0xcc18c3feu)]
    [InlineData(811u, 0x5cb5d89au)]
    public void StoredTailMatchesIndependentFixture(uint entry, uint checksum)
    {
        // DEFAULT and INV-STATE-013 use inode 12, generation zero and physical block 1297.
        var data = new byte[4096];
        Put32(data, 0, entry);
        Protect(data, 1297, Seed, 0);
        Assert.Equal(checksum, BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4092)));
    }

    private static byte[] Image(bool checksum = true, bool explicitSeed = true)
    {
        var image = InodeChecksumTest.CreateImage(256, 32, explicitSeed, Seed, checksum);
        Put32(image, Block + 92, 0x1000);
        Put32(image, Block + 640, 12);
        Put32(image, Inode + 4, Block);
        Put32(image, Map, Data);
        var seed = explicitSeed ? Seed : SuperBlockChecksumTest.ReferenceCrc32C(uint.MaxValue, image.AsSpan(Block + 104, 16));
        Protect(image.AsSpan(Data * Block, Block), Data, seed);
        RefreshInode(image, seed);
        RefreshHeader(image);
        return image;
    }

    private static void ExtentRoot(byte[] image, int entries)
    {
        Put32(image, Block + 96, 0x2042);
        Put32(image, Inode + 32, 0x80000);
        image.AsSpan(Map, 60).Clear();
        Put16(image, Map, 0xf30a);
        Put16(image, Map + 2, entries);
        Put16(image, Map + 4, 4);
    }

    private static void Leaf(byte[] image, int offset, int logical, int length, int physical)
    {
        Put32(image, offset, (uint)logical);
        Put16(image, offset + 4, length);
        Put32(image, offset + 8, (uint)physical);
    }

    // One contiguous reference input, independent of the reader's incremental CRC.
    private static void Protect(Span<byte> data, ulong physical, uint seed, uint generation = Generation)
    {
        var input = new byte[16 + data.Length - 8];
        Put32(input, 0, 12);
        Put32(input, 4, generation);
        BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(8), physical);
        data[..^8].CopyTo(input.AsSpan(16));
        BinaryPrimitives.WriteUInt32LittleEndian(data[^8..], 0x0b10ca04);
        BinaryPrimitives.WriteUInt32LittleEndian(data[^4..], SuperBlockChecksumTest.ReferenceCrc32C(seed, input));
    }

    private static void RefreshHeader(byte[] image)
        => SuperBlockChecksumTest.UpdateChecksum(image.AsSpan(Block, Block));

    private static void RefreshInode(byte[] image, uint seed = Seed)
        => InodeChecksumTest.UpdateChecksum(image.AsSpan(Inode, 256), 12, seed);

    private static void Put16(byte[] image, int offset, int value)
        => BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(offset), (ushort)value);

    private static void Put32(byte[] image, int offset, uint value)
        => BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(offset), value);

    private static void Open(byte[] image)
    {
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.Size > 0);
    }

    private static void Reject(byte[] image, string reason)
    {
        var original = (byte[])image.Clone();
        using var raw = new MemoryStream(image, writable: false);
        var error = Assert.Throws<IOException>(() => new ExtFileSystem(raw));
        Assert.StartsWith(reason, error.Message);
        Assert.True(raw.CanRead);
        DiscUtils.Ext.Formats.Register();
        var info = FileSystemManager.DetectFileSystems(raw).Single(info => info.Name == "ext");
        Assert.Equal(error.Message, Assert.Throws<IOException>(() => info.Open(raw)).Message);
        Assert.Equal(original, image);
    }

    private sealed class BoundedImage(byte[] image, int limit) : MemoryStream(image, 0, limit, writable: false)
    {
        public override long Length { get; } = image.Length;
    }
}