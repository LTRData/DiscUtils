using System;
using System.Buffers.Binary;
using System.IO;
using DiscUtils.Ext;

namespace LibraryTests.Ext;

public class AllocationBitmapTest
{
    private const int Block = 1024;
    private const int Groups = 3;
    private const int InodesPerGroup = 16;
    private const int DescriptorOffset = 2 * Block;
    private const int MetadataChecksum = 0x400;
    private const int GdtChecksum = 0x10;

    [Theory]
    [InlineData(32, MetadataChecksum, false, 0u)]
    [InlineData(64, MetadataChecksum, true, 0u)]
    [InlineData(1024, MetadataChecksum, true, 0x12345678u)]
    [InlineData(32, GdtChecksum, false, 0u)]
    [InlineData(64, GdtChecksum, true, 0x12345678u)]
    [InlineData(64, MetadataChecksum | GdtChecksum, true, 0x12345678u)]
    [InlineData(64, 0, false, 0u)]
    public void ReadsInitializedAllocationBits(int size, int features, bool explicitSeed, uint seed)
    {
        var image = Image(size, features, explicitSeed, seed);
        var original = (byte[])image.Clone();
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.IsBlockAllocated(0)); // Boot block before first_data_block.
        Assert.True(fs.IsBlockAllocated(1));
        Assert.True(fs.IsBlockAllocated(2));
        Assert.True(fs.IsBlockAllocated(8));
        Assert.True(fs.IsBlockAllocated(20)); // Allocated without asserting file ownership.
        Assert.False(fs.IsBlockAllocated(21));
        Assert.True(fs.IsInodeAllocated(1));
        Assert.True(fs.IsInodeAllocated(11));
        Assert.False(fs.IsInodeAllocated(12));
        Assert.True(fs.IsInodeAllocated(17));
        Assert.False(fs.IsInodeAllocated(18));
        Assert.Throws<ArgumentOutOfRangeException>(() => fs.IsBlockAllocated(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => fs.IsBlockAllocated(fs.TotalClusters));
        Assert.Throws<ArgumentOutOfRangeException>(() => fs.IsInodeAllocated(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => fs.IsInodeAllocated(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => fs.IsInodeAllocated(Groups * InodesPerGroup + 1));
        Assert.Equal(original, image);
    }

    [Theory]
    [InlineData(32, false)]
    [InlineData(64, false)]
    [InlineData(32, true)]
    [InlineData(64, true)]
    public void CorruptBitmapFailsOnlyWhenConsumed(int size, bool inode)
    {
        var image = Image(size, MetadataChecksum, false, 0);
        var offset = (inode ? 7 : 6) * Block;
        image[offset] ^= 0x80;
        var original = (byte[])image.Clone();
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        if (inode)
        {
            Assert.True(fs.IsBlockAllocated(20));
            Assert.Contains("inode bitmap checksum", Assert.Throws<IOException>(() => fs.IsInodeAllocated(11)).Message);
            Assert.Contains("inode bitmap checksum", Assert.Throws<IOException>(() => fs.IsInodeAllocated(12)).Message);
        }
        else
        {
            Assert.True(fs.IsInodeAllocated(11));
            Assert.Contains("block bitmap checksum", Assert.Throws<IOException>(() => fs.IsBlockAllocated(20)).Message);
            Assert.Contains("block bitmap checksum", Assert.Throws<IOException>(() => fs.IsBlockAllocated(21)).Message);
        }

        Assert.True(fs.IsInodeAllocated(17));
        Assert.Equal(original, image);
        image[offset] ^= 0x80;
        Assert.True(inode ? fs.IsInodeAllocated(11) : fs.IsBlockAllocated(20));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedQueriesReadAndVerifyTheNominalPrefixAgain(bool inode)
    {
        var image = Image(64, MetadataChecksum, false, 0);
        var offset = (inode ? 7 : 6) * Block;
        var end = offset + (inode ? 2 : 16);
        using var raw = new MemoryStream((byte[])image.Clone());
        using var fs = new ExtFileSystem(raw);
        bool Query() => inode ? fs.IsInodeAllocated(11) : fs.IsBlockAllocated(20);

        Assert.True(Query());
        Assert.Equal(end, raw.Position);
        raw.Position = offset;
        raw.WriteByte((byte)(image[offset] ^ 0x80)); // Unrelated bit in the checked prefix.
        Assert.Contains("bitmap checksum", Assert.Throws<IOException>(() => Query()).Message);
        Assert.Equal(end, raw.Position);
        raw.Position = offset;
        raw.WriteByte(image[offset]);
        raw.Position = end;
        raw.WriteByte(0); // Padding is outside the checksum.
        Assert.True(Query());
        Assert.Equal(end, raw.Position);

        raw.SetLength(end - 1);
        Assert.ThrowsAny<IOException>(() => Query());
        Assert.Equal(end - 1, raw.Position);
        raw.Write(image, end - 1, image.Length - end + 1);
        Assert.True(Query());
        Assert.True(fs.IsInodeAllocated(17));
        Assert.False(fs.IsBlockAllocated(150));
        Assert.True(Query());
        using var reopened = new ExtFileSystem(raw);
        Assert.True(inode ? reopened.IsInodeAllocated(11) : reopened.IsBlockAllocated(20));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HighChecksumBitsAreValidatedWhenDescriptorContainsThem(bool inode)
    {
        var image = Image(64, MetadataChecksum, true, 0x12345678);
        var descriptor = image.AsSpan(DescriptorOffset, 64);
        descriptor[inode ? 0x3a : 0x38] ^= 1;
        GroupDescriptorChecksumTest.UpdateMetadataChecksum(descriptor, 0, 0x12345678);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Contains("bitmap checksum", Assert.Throws<IOException>(() => inode ? fs.IsInodeAllocated(11) : fs.IsBlockAllocated(20)).Message);
    }

    [Fact]
    public void ChecksumCoversNominalBitmapBytesAndExcludesBlockPadding()
    {
        var image = Image(64, MetadataChecksum, false, 0);
        image[(6 + 1) * Block - 1] = 0;
        image[(7 + 1) * Block - 1] = 0;
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.IsBlockAllocated(20));
        Assert.True(fs.IsInodeAllocated(11));
    }

    [Theory]
    [InlineData(MetadataChecksum)]
    [InlineData(GdtChecksum)]
    public void UninitializedGroupUsesKnownMetadataInsteadOfStoredBits(int features)
    {
        var image = Image(64, features, false, 0, uninitializedGroup: 1);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        // Group one begins at block 129. Its backup superblock, GDT and reserved
        // descriptor block are allocated. Another group's metadata is also here.
        Assert.True(fs.IsBlockAllocated(129));
        Assert.True(fs.IsBlockAllocated(130));
        Assert.True(fs.IsBlockAllocated(131));
        Assert.True(fs.IsBlockAllocated(136));
        Assert.True(fs.IsBlockAllocated(138));
        Assert.True(fs.IsBlockAllocated(144));
        Assert.True(fs.IsBlockAllocated(145));
        Assert.False(fs.IsBlockAllocated(150));
        Assert.False(fs.IsInodeAllocated(17));
        Assert.False(fs.IsInodeAllocated(32));
    }

    [Fact]
    public void UninitializedFlagsAreIgnoredWithoutDescriptorChecksums()
    {
        var image = Image(64, 0, false, 0, uninitializedGroup: 1);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.IsBlockAllocated(150)); // Raw group-one bitmap bytes are all ones.
        Assert.True(fs.IsInodeAllocated(17));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GroupZeroCannotHaveUninitializedBitmap(bool inode)
    {
        var image = Image(64, MetadataChecksum, false, 0, uninitializedGroup: 0);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Contains("uninitialized", Assert.Throws<IOException>(() => inode ? fs.IsInodeAllocated(11) : fs.IsBlockAllocated(20)).Message);
    }

    [Fact]
    public void BigallocUsesGroupRelativeClusterBitsAndFinalPartialGroupBounds()
    {
        var image = Image(64, MetadataChecksum, true, 0x12345678, bigalloc: true);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(Block, fs.ClusterSize);
        Assert.True(fs.IsBlockAllocated(20)); // Same four-block allocation unit.
        Assert.True(fs.IsBlockAllocated(21));
        Assert.True(fs.IsBlockAllocated(22));
        Assert.True(fs.IsBlockAllocated(23));
        Assert.False(fs.IsBlockAllocated(24));
        Assert.True(fs.IsBlockAllocated(256));
        Assert.True(fs.IsBlockAllocated(257));
        Assert.False(fs.IsBlockAllocated(260));
        Assert.False(fs.IsBlockAllocated(261));
        Assert.Throws<ArgumentOutOfRangeException>(() => fs.IsBlockAllocated(fs.TotalClusters));
    }

    [Theory]
    [InlineData(64, false)]
    [InlineData(1024, true)]
    public void UninitializedBigallocGroupsReserveEntireMetadataAllocationUnits(int descriptorSize, bool secondUnitReserved)
    {
        var image = Image(descriptorSize, MetadataChecksum, true, 0x12345678, uninitializedGroup: 1, bigalloc: true);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.IsBlockAllocated(131));
        // With three descriptor blocks, the reserved GDT block occupies block 132,
        // so the entire allocation unit covering blocks 132 through 135 is reserved.
        Assert.Equal(secondUnitReserved, fs.IsBlockAllocated(135));
        Assert.True(fs.IsBlockAllocated(139));
        Assert.True(fs.IsBlockAllocated(147));
        Assert.False(fs.IsBlockAllocated(150));
        Assert.False(fs.IsInodeAllocated(17));
    }

    [Fact]
    public void AliasedBitmapsAreRejected()
    {
        var image = Image(64, MetadataChecksum, true, 0x12345678);
        var descriptor = image.AsSpan(DescriptorOffset, 64);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor[4..], 6);
        GroupDescriptorChecksumTest.UpdateMetadataChecksum(descriptor, 0, 0x12345678);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.IsBlockAllocated(20));
        Assert.Throws<IOException>(() => fs.IsInodeAllocated(11));
    }

    [Fact]
    public void MissingMetadataAndReservedInodeBitsAreRejectedWithoutInferringOwnership()
    {
        var image = Image(64, MetadataChecksum, true, 0x12345678);
        var blockBitmap = image.AsSpan(6 * Block, 16);
        ClearBit(blockBitmap, 1); // Group descriptor block 2 with first data block 1.
        var inodeBitmap = image.AsSpan(7 * Block, 2);
        ClearBit(inodeBitmap, 0);
        var descriptor = image.AsSpan(DescriptorOffset, 64);
        UpdateBitmapChecksums(descriptor, blockBitmap, inodeBitmap, 0x12345678);
        GroupDescriptorChecksumTest.UpdateMetadataChecksum(descriptor, 0, 0x12345678);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.IsBlockAllocated(2));
        Assert.Throws<IOException>(() => fs.IsInodeAllocated(1));
        Assert.True(fs.IsBlockAllocated(20));
        Assert.False(fs.IsInodeAllocated(12));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InvalidBitmapAddressFailsOnQuery(bool inode)
    {
        var image = Image(64, MetadataChecksum, true, 0x12345678);
        var descriptor = image.AsSpan(DescriptorOffset, 64);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor[(inode ? 4 : 0)..], 0);
        GroupDescriptorChecksumTest.UpdateMetadataChecksum(descriptor, 0, 0x12345678);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => inode ? fs.IsInodeAllocated(11) : fs.IsBlockAllocated(20));
        Assert.True(inode ? fs.IsBlockAllocated(20) : fs.IsInodeAllocated(11));
    }

    [Theory]
    [InlineData(2)]   // Primary descriptor table.
    [InlineData(4)]   // Last of three descriptor blocks.
    [InlineData(5)]   // Reserved GDT block.
    [InlineData(129)] // Backup superblock.
    [InlineData(132)] // Last backup descriptor.
    [InlineData(133)] // Reserved backup GDT block.
    [InlineData(136)] // Another group's block bitmap.
    [InlineData(137)] // Another group's inode bitmap.
    [InlineData(138)] // First inode table block.
    [InlineData(139)] // Last inode table block.
    public void ConflictingBitmapFailsOnlyOnAccess(int location)
    {
        foreach (var inode in new[] { false, true })
        {
            var image = Image(1024, 0, false, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(DescriptorOffset + (inode ? 4 : 0)), (uint)location);
            using var raw = new MemoryStream(image, writable: false);
            using var fs = new ExtFileSystem(raw);
            Assert.True(inode ? fs.IsBlockAllocated(20) : fs.IsInodeAllocated(11));
            var position = raw.Position;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var error = Assert.Throws<IOException>(() => inode ? fs.IsInodeAllocated(11) : fs.IsBlockAllocated(20));
                Assert.Contains("bitmap location", error.Message);
                Assert.Equal(position, raw.Position);
            }

            Assert.True(fs.IsInodeAllocated(33));
        }
    }

    [Theory]
    [InlineData(1, false)] // Physical primary superblock in a 1 KiB bigalloc image.
    [InlineData(3, false)] // Reserved primary descriptor.
    [InlineData(4, true)]  // Shares a cluster with the inode bitmap at block seven.
    [InlineData(140, true)] // Immediately beyond group one's inode table.
    public void BigallocChecksPhysicalBitmapBlocks(int location, bool valid)
    {
        var image = Image(64, 0, false, 0, bigalloc: true);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(DescriptorOffset), (uint)location);
        if (valid)
        {
            image.AsSpan(6 * Block, Block).CopyTo(image.AsSpan(location * Block));
        }

        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        if (valid)
        {
            Assert.True(fs.IsBlockAllocated(20));
            Assert.False(fs.IsBlockAllocated(24));
        }
        else
        {
            Assert.Throws<IOException>(() => fs.IsBlockAllocated(20));
        }

        Assert.True(fs.IsInodeAllocated(11));
    }

    [Theory]
    [InlineData(true, 145, true)]
    [InlineData(false, 145, false)]
    [InlineData(false, 255, false)]
    [InlineData(false, 256, true)]
    [InlineData(false, 261, true)]
    [InlineData(false, 262, false)]
    public void FinalPartialGroupHonorsBitmapPlacement(bool flex, int location, bool valid)
    {
        var image = Image(64, 0, false, 0, bigalloc: true);
        // Use the cached overhead so opening does not inspect every bitmap address.
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(Block + 0x248), 8);
        if (!flex)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(Block + 96), 0x80);
        }

        var descriptor = image.AsSpan(DescriptorOffset + 2 * 64, 64);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor[4..], (uint)location);
        if (valid)
        {
            image[location * Block] = 1;
        }

        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        if (valid)
        {
            Assert.True(fs.IsInodeAllocated(33));
            Assert.False(fs.IsInodeAllocated(48));
        }
        else
        {
            Assert.Throws<IOException>(() => fs.IsInodeAllocated(33));
        }

        Assert.True(fs.IsBlockAllocated(20));
    }

    [Fact]
    public void UninitializedBitmapStillRequiresDistinctStorage()
    {
        var image = Image(64, MetadataChecksum, true, 0x12345678, uninitializedGroup: 1);
        var descriptor = image.AsSpan(DescriptorOffset + 64, 64);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor, 146);
        GroupDescriptorChecksumTest.UpdateMetadataChecksum(descriptor, 1, 0x12345678);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.IsBlockAllocated(150));
        Assert.False(fs.IsInodeAllocated(17));
    }

    [Fact]
    public void ReservedPrefixChecksTheRequestedBitEvenInAnUninitializedGroup()
    {
        var image = Image(64, MetadataChecksum, false, 0, uninitializedGroup: 1);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(Block + 84), 18);
        SuperBlockChecksumTest.UpdateChecksum(image.AsSpan(Block, Block));
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.IsInodeAllocated(11));
        Assert.Throws<IOException>(() => fs.IsInodeAllocated(12));
        Assert.Throws<IOException>(() => fs.IsInodeAllocated(17));
        Assert.False(fs.IsInodeAllocated(18));
        Assert.True(fs.IsInodeAllocated(33));
        Assert.Throws<ArgumentOutOfRangeException>(() => fs.IsInodeAllocated(49));
    }

    internal static byte[] Image(int size, int features, bool explicitSeed, uint seed,
        int uninitializedGroup = -1, bool bigalloc = false)
    {
        var first = bigalloc ? 0 : 1;
        const int blocksPerGroup = 128;
        var blocks = bigalloc ? 2 * blocksPerGroup + 6 : first + Groups * blocksPerGroup;
        var image = new byte[blocks * Block];
        var header = SpaceAccountingTests.Header(0, blocks, blocksPerGroup, InodesPerGroup);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0), Groups * InodesPerGroup);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), 4); // Reserved-space quota, not an allocated location.
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), (uint)first);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(96), (size == 32 ? 0u : 0x80u) | (explicitSeed ? 0x2000u : 0u) | 0x200u);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(100), (uint)features | 1 | (bigalloc ? 0x200u : 0u));
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(206), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(254), (ushort)size);
        "0123456789ABCDEF"u8.CopyTo(header.AsSpan(104, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x270), seed);
        var clustersPerGroup = bigalloc ? blocksPerGroup / 4 : blocksPerGroup;
        if (bigalloc)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28), 2);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(36), (uint)clustersPerGroup);
        }

        var effectiveSeed = explicitSeed ? seed : SuperBlockChecksumTest.ReferenceCrc32C(uint.MaxValue, header.AsSpan(104, 16));
        if ((features & MetadataChecksum) != 0)
        {
            header[0x175] = 1;
            SuperBlockChecksumTest.UpdateChecksum(header);
        }

        header.AsSpan().CopyTo(image.AsSpan(Block));
        for (var group = 0; group < Groups; group++)
        {
            var descriptor = image.AsSpan(DescriptorOffset + group * size, size);
            // Put group two's metadata inside group one to exercise flex_bg reservations.
            var bitmap = group == 0 ? 6 : group == 1 ? 136 : 144;
            var inodeTable = group == 0 ? 8 : group == 1 ? 138 : 146;
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor, (uint)bitmap);
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor[4..], (uint)(bitmap + 1));
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor[8..], (uint)inodeTable);
            var blockBitmap = image.AsSpan(bitmap * Block, Block);
            var inodeBitmap = image.AsSpan((bitmap + 1) * Block, Block);
            blockBitmap.Fill(0xff);
            inodeBitmap.Fill(0xff);
            blockBitmap[..(clustersPerGroup / 8)].Clear();
            inodeBitmap[..2].Clear();
            if (group == 0)
            {
                for (var block = first; block <= 9; block++)
                {
                    SetBit(blockBitmap, (block - first) / (bigalloc ? 4 : 1));
                }

                SetBit(blockBitmap, (20 - first) / (bigalloc ? 4 : 1));
                for (var i = 0; i <= 10; i++)
                {
                    SetBit(inodeBitmap, i);
                }
            }
            else
            {
                SetBit(inodeBitmap, 0);

                if (bigalloc && group == 2)
                {
                    SetBit(blockBitmap, 0);
                }
            }

            if (group == uninitializedGroup)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(descriptor[0x12..], 3);
                blockBitmap.Fill(0xff);
                inodeBitmap.Fill(0xff);
            }

            if ((features & MetadataChecksum) != 0)
            {
                UpdateBitmapChecksums(descriptor, blockBitmap[..(clustersPerGroup / 8)], inodeBitmap[..2], effectiveSeed);
                GroupDescriptorChecksumTest.UpdateMetadataChecksum(descriptor, (uint)group, effectiveSeed);
            }
            else if ((features & GdtChecksum) != 0)
            {
                GroupDescriptorChecksumTest.UpdateLegacyChecksum(descriptor, header.AsSpan(104, 16), (uint)group);
            }
        }

        var root = image.AsSpan(8 * Block + 128, 128);
        BinaryPrimitives.WriteUInt16LittleEndian(root, 0x41ed);
        BinaryPrimitives.WriteUInt32LittleEndian(root[4..], Block);
        BinaryPrimitives.WriteUInt16LittleEndian(root[26..], 2);
        if ((features & MetadataChecksum) != 0)
        {
            InodeChecksumTest.UpdateChecksum(root, 2, effectiveSeed);
        }

        return image;
    }

    private static void UpdateBitmapChecksums(Span<byte> descriptor, ReadOnlySpan<byte> block, ReadOnlySpan<byte> inode, uint seed)
    {
        var blockChecksum = SuperBlockChecksumTest.ReferenceCrc32C(seed, block);
        var inodeChecksum = SuperBlockChecksumTest.ReferenceCrc32C(seed, inode);
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor[0x18..], unchecked((ushort)blockChecksum));
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor[0x1a..], unchecked((ushort)inodeChecksum));
        if (descriptor.Length >= 64)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(descriptor[0x38..], (ushort)(blockChecksum >> 16));
            BinaryPrimitives.WriteUInt16LittleEndian(descriptor[0x3a..], (ushort)(inodeChecksum >> 16));
        }
    }

    private static void SetBit(Span<byte> bitmap, int bit) => bitmap[bit >> 3] |= (byte)(1 << (bit & 7));
    private static void ClearBit(Span<byte> bitmap, int bit) => bitmap[bit >> 3] &= unchecked((byte)~(1 << (bit & 7)));
}