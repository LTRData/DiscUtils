using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading.Tasks;
using DiscUtils.Ext;

namespace LibraryTests.Ext;

public class MetaBlockGroupTest
{
    private const int Block = 1024;
    private const int Groups = 35;
    private const int Blocks = 1 + (Groups * 32);
    private const int Owner = (1031 * Block) + (10 * 256);
    private const int ValueInode = (4 * Block) + (12 * 256);

    private static void Put(Span<byte> bytes, int offset, uint value)
        => BinaryPrimitives.WriteUInt32LittleEndian(bytes[offset..], value);

    // Two tables of 32-byte slots. Place file and alias in group 32, keeping
    // their shared EA value inode in group zero. The final metagroup has three groups.
    private static byte[] Image(uint transition = 0, bool dense = false, bool sparse2 = false)
    {
        var image = AttributeValueInodeTest.Image();
        Array.Resize(ref image, Blocks * Block);
        var header = image.AsSpan(Block, Block);
        Put(header, 0, Groups * 16);
        Put(header, 4, Blocks);
        Put(header, 32, 32);
        Put(header, 36, 32);
        Put(header, 96, 0x412);
        Put(header, 100, dense ? 0u : 1u);
        Put(header, 260, transition);
        if (sparse2)
        {
            Put(header, 92, 0x200);
            Put(header, 588, 32);
            Put(header, 592, 1);
        }

        var second = transition == 2 ? 3 : (dense || sparse2 ? 1026 : 1025);
        Put(image, 2 * Block, 21);
        for (var group = 1; group < Groups; group++)
        {
            var start = (uint)(1 + (32 * group));
            var slot = ((group < 32 ? 2 : second) * Block) + ((group % 32) * 32);
            Put(image, slot, start + 4);
            Put(image, slot + 4, start + 5);
            Put(image, slot + 8, start + 6);
            image[(start + 5) * Block + 1] = 4;
        }

        image.AsSpan((4 * Block) + (10 * 256), 256).CopyTo(image.AsSpan(Owner));
        Put(image, 24 * Block, 523);
        Put(image, (24 * Block) + 12, 523);
        return image;
    }

    [Theory]
    [InlineData(32u, false)] // The second journal block alone reaches a prefix.
    [InlineData(33u, true)] // Group one superblock.
    [InlineData(34u, true)] // Second descriptor replica.
    [InlineData(35u, false)]
    [InlineData(65u, false)] // No backup in group two.
    [InlineData(97u, true)] // Power of three.
    [InlineData(993u, true)] // Nominal last replica in group 31.
    [InlineData(1025u, true)] // Next primary.
    [InlineData(1057u, true)]
    [InlineData(1089u, false)] // Short metagroup does not move the final replica.
    public void JournalStartUsesOnlyTheContainingGroupPrefix(uint block, bool reserved)
    {
        CheckJournal(Image(), block, reserved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void JournalBackupMembershipIgnoresSparsePairOrder(bool reverse)
    {
        var image = Image(1, sparse2: true);
        if (reverse)
        {
            Put(image, Block + 588, 1);
            Put(image, Block + 592, 32);
        }

        image[Block + 206] = 1;
        CheckJournal(image, 35, true); // Classic reserved GDT.
        CheckJournal(image, 1025, true);
        CheckJournal(image, 1026, true);
        CheckJournal(image, 1027, false); // No reserved GDT after transition.
    }

    [Fact]
    public void JournalPrefixUsesPhysicalBlocksWithinAllocationClusters()
    {
        var image = AllocationBitmapTest.Image(64, 0, false, 0, bigalloc: true);
        image[Block + 96] |= 0x10;
        CheckJournal(image, 1, true, bigalloc: true);
        CheckJournal(image, 2, true, bigalloc: true);
        CheckJournal(image, 3, false, bigalloc: true);
        CheckJournal(image, 129, true, bigalloc: true);
        CheckJournal(image, 130, false, bigalloc: true);
        CheckJournal(image, 256, false, bigalloc: true);
    }

    private static void CheckJournal(byte[] image, uint block, bool reserved, bool bigalloc = false)
    {
        image[Block + 92] |= 4;
        image[Block + 96] |= 0x40;
        Put(image, Block + 224, 8);
        var journal = bigalloc ? (8 * Block) + (7 * 128) : (4 * Block) + (7 * 256);
        Put(image, journal, 0x8180);
        Put(image, journal + 4, 2 * Block);
        image[journal + 26] = 1;
        Put(image, journal + 32, 0x80000);
        Put(image, journal + 40, 0x0001f30a);
        Put(image, journal + 44, 4);
        Put(image, journal + 56, 2);
        Put(image, journal + 60, block);
        using var raw = new MemoryStream(image, writable: false);
        if (reserved)
        {
            Assert.Equal("Invalid ext internal journal mapping in metadata prefix",
                Assert.Throws<IOException>(() => new ExtFileSystem(raw)).Message);
        }
        else
        {
            using var fs = new ExtFileSystem(raw);
            Assert.False(fs.CanWrite);
        }
    }

    [Theory]
    [InlineData(3, 0u, 2)]
    [InlineData(4, 0u, 3)]
    [InlineData(5, 0u, 4)]
    [InlineData(8, 0u, 6)]
    [InlineData(9, 2u, 17)]
    public void FourSlotTablesCountOnlyPresentCopies(int groups, uint transition, int tables)
    {
        const int size = 4096;
        var blocks = groups * 32;
        var header = SpaceAccountingTests.Header(2, blocks, 32, 32);
        Put(header, 96, 0x90);
        Put(header, 260, transition);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(254), 1024);
        var slots = new byte[groups * 1024];
        for (var i = 0; i < groups; i++)
        {
            Put(slots, (i * 1024) + 8, (uint)((i * 32) + 6));
        }

        var first = slots.AsSpan(0, Math.Min(size, slots.Length)).ToArray();
        using var image = SpaceAccountingTests.CreateImage(header, first, size, blocks);
        if (groups > 4)
        {
            image.Position = (transition == 2 ? 2 : 129) * size;
            image.Write(slots, size, Math.Min(size, slots.Length - size));
        }

        if (groups == 9)
        {
            image.Position = 257 * size;
            image.Write(slots, 2 * size, 1024);
        }

        using var fs = new ExtFileSystem(image);
        Assert.Equal((blocks - (groups * 4) - tables) * size, fs.Size);
    }

    [Theory]
    [InlineData(802)]
    [InlineData(994)]
    [InlineData(1026)]
    [InlineData(1058)]
    [InlineData(1089)]
    public void AttributeStorageCanImmediatelyFollowMetadata(int address)
    {
        var image = Image();
        Put(image, Owner + 104, (uint)address);
        Put(image, address * Block, 0xea020000);
        Put(image, (address * Block) + 4, 1);
        Put(image, (address * Block) + 8, 1);
        Put(image, ValueInode + 40, (uint)address + 1);
        image[27 * Block] = 0;
        image[(address + 1) * Block] = 0xab;
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal((byte)0xab, fs.GetExtendedAttributeNoFollow("file", 1, "a"u8.ToArray())?[0]);
    }

    [Theory]
    [InlineData(0u, 24)]
    [InlineData(1u, 24)]
    [InlineData(7u, 28)]
    [InlineData(uint.MaxValue, 24)]
    public void BigallocDistinguishesPhysicalAndAccountingPrefixes(uint cachedClusters, int overhead)
    {
        var image = AllocationBitmapTest.Image(64, 0x10, false, 0, uninitializedGroup: 1, bigalloc: true);
        var header = image.AsSpan(Block, Block);
        header[96] |= 0x10;
        header[206] = 6;
        Put(header, 0x248, cachedClusters);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        // Fallback counts clusters at 0, 4, 8, 128, 136 and 144, including
        // group two's flex metadata but no reserved GDT after the transition.
        Assert.Equal((262 - overhead) * Block, fs.Size);
        Assert.True(fs.IsBlockAllocated(131));
        Assert.False(fs.IsBlockAllocated(132));
        Assert.True(fs.IsBlockAllocated(147));
        Assert.True(fs.IsInodeAllocated(11));
    }

    [Theory]
    [InlineData(0u, false)]
    [InlineData(1u, true)]
    public void ReservedBlocksAreChargedAtAllSupersButOnlyProtectClassicCopies(uint transition, bool reserved)
    {
        var image = AllocationBitmapTest.Image(64, 0x10, false, 0, uninitializedGroup: 1);
        image[Block + 96] |= 0x10;
        Put(image, Block + 260, transition);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal((385 - 1 - (3 * 4) - (2 * 3)) * Block, fs.Size);
        Assert.True(fs.IsBlockAllocated(130));
        Assert.Equal(reserved, fs.IsBlockAllocated(131));
        Assert.False(fs.IsBlockAllocated(132));
    }

    [Theory]
    [InlineData(4, 32769, 131072, 129, 32768, 386)]
    [InlineData(6, 1025, 512, 2, 1024, 5)]
    public void DistributedPrimariesUseFullWidth(int log, int groups, int perGroup, int tables, int lastGroup, int copies)
    {
        var size = 1024 << log;
        var blocks = (long)groups * perGroup;
        var header = SpaceAccountingTests.Header(log, blocks, perGroup, size / 128);
        Put(header, 92, 0x200); // sparse_super2 with only the primary superblock
        Put(header, 96, 0x90);
        header[254] = 64;
        var table = new byte[size];
        void FillTable(int firstGroup)
        {
            for (var offset = 0; offset < size; offset += 64)
            {
                var group = firstGroup + (offset / 64);
                var start = ((long)group * perGroup) + 8;
                Put(table, offset + 8, unchecked((uint)start));
                Put(table, offset + 40, (uint)(start >> 32));
            }
        }

        FillTable(0);
        using var image = SpaceAccountingTests.CreateImage(header, table, size, blocks);
        for (var i = 1; i < tables; i++)
        {
            var group = i * (size / 64);
            FillTable(group);
            image.Position = (long)group * perGroup * size;
            if (group == lastGroup)
            {
                // In the 16 KiB case the last primary starts at block 2^32.
                table[12] = 7;
            }

            image.Write(table, 0, table.Length);
        }

        using var fs = new ExtFileSystem(image);
        Assert.Equal(7L * size, fs.AvailableSpace);
        Assert.Equal((blocks - (3 * groups) - copies) * size, fs.Size);
    }

    [Fact]
    public void DistributedGroupsCannotAllShareBlockEight()
    {
        const int size = 4096;
        const int blocks = 4 * 32;
        var header = SpaceAccountingTests.Header(2, blocks, 32, 32);
        Put(header, 96, 0x90);
        header[254] = 64;
        var descriptors = new byte[4 * 64];
        for (var offset = 0; offset < descriptors.Length; offset += 64)
        {
            Put(descriptors, offset + 8, 8);
        }

        using var image = SpaceAccountingTests.CreateImage(header, descriptors, size, blocks);
        Assert.Equal("Overlapping ext inode tables for groups 0 and 1",
            Assert.Throws<IOException>(() => new ExtFileSystem(image)).Message);
    }

    private sealed class ShortTableStream(byte[] image) : MemoryStream(image, writable: false)
    {
        public bool StopEarly { get; set; } = true;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (StopEarly && (Position == (1025 * Block) + 17))
            {
                return 0;
            }

            return base.Read(buffer, offset, Position == 1025 * Block ? Math.Min(count, 17) : count);
        }
    }

    [Theory]
    [InlineData(4u, 0)]
    [InlineData(7u, 0)]
    [InlineData(36u, 1)]
    public void LateTableCannotAliasAnEarlierGroup(uint start, int group)
    {
        var image = Image();
        Put(image, (1025 * Block) + 8, start);
        using var raw = new ShortTableStream(image);
        Assert.Throws<EndOfStreamException>(() => new ExtFileSystem(raw));
        raw.StopEarly = false;
        Assert.Equal($"Overlapping ext inode tables for groups {group} and 32",
            Assert.Throws<IOException>(() => new ExtFileSystem(raw)).Message);
        Assert.Equal(1026 * Block, raw.Position);
    }

    [Fact]
    public void ReversedTablesPreserveInodeOwners()
    {
        var image = Image();
        var first = image.AsSpan(4 * Block, 4 * Block);
        var later = image.AsSpan(1031 * Block, 4 * Block);
        var saved = first.ToArray();
        later.CopyTo(first);
        saved.AsSpan().CopyTo(later);
        Put(image, (2 * Block) + 8, 1031);
        Put(image, (1025 * Block) + 8, 4);
        Put(image, Block + 96, 0x612); // FLEX_BG permits both placements.
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(523, fs.GetUnixFileInfo("file").Inode);
        Assert.Equal(523, fs.GetRawFileInfo(["alias"u8.ToArray()]).UnixInfo.Inode);
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("file"));
        Assert.Equal((byte)0xab, fs.GetRawExtendedAttributeNoFollow(["alias"u8.ToArray()], 1, "a"u8.ToArray())?[0]);
    }

    [Fact]
    public void ShortLaterTableCannotFallBackToBackup()
    {
        var image = Image();
        image.AsSpan(1025 * Block, Block).CopyTo(image.AsSpan(1057 * Block));
        using var raw = new ShortTableStream(image);
        Assert.Throws<EndOfStreamException>(() => new ExtFileSystem(raw));
        raw.StopEarly = false;
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.IsInodeAllocated(523));
    }

    [Theory]
    [InlineData(0u, false, false, 8, 5)]
    [InlineData(1u, false, false, 8, 10)]
    [InlineData(2u, false, false, 8, 16)]
    [InlineData(0u, true, false, 35, 5)]
    [InlineData(1u, false, true, 3, 4)]
    public async Task LaterGroupSupportsBothPathInterfaces(uint transition, bool dense, bool sparse2, int supers, int tables)
    {
        var image = Image(transition, dense, sparse2);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal((Blocks - 1 - (Groups * 6) - supers - tables) * Block, fs.Size);
        Assert.True(fs.IsInodeAllocated(523));
        Assert.Equal(523, fs.GetUnixFileInfo("file").Inode);
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("file"));
        byte[][] alias = ["alias"u8.ToArray()];
        using var stream = fs.OpenRawFile(alias);
        var data = new byte[2];
        Assert.Equal(1, await stream.ReadAsync(data, 0, data.Length));
        Assert.Equal(0x11, data[0]);
        Assert.Equal((byte)0xab, fs.GetExtendedAttributeNoFollow("file", 1, "a"u8.ToArray())?[0]);
        Assert.Equal((byte)0x7f, fs.GetRawExtendedAttributeNoFollow(alias, 1, "b"u8.ToArray())?[Block]);
    }

    [Theory]
    [InlineData(3u)]
    [InlineData(uint.MaxValue)]
    public void InvalidTransitionPrecedesTableRead(uint transition)
    {
        using var raw = new MemoryStream(Image(transition), writable: false);
        Assert.Equal("Invalid ext first meta block group", Assert.Throws<IOException>(() => new ExtFileSystem(raw)).Message);
        Assert.Equal(2 * Block, raw.Position);
    }

    [Fact]
    public void ClassicTableIgnoresStaleTransition()
    {
        var image = Image(2);
        image[Block + 96] &= 0xef;
        Put(image, Block + 260, uint.MaxValue);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(523, fs.GetUnixFileInfo("alias").Inode);
    }

    [Fact]
    public void LastGroupMustFitItsSuperblockAndBackup()
    {
        var image = Image(dense: true);
        Put(image, Block, 34 * 16);
        Put(image, Block + 4, 1058);
        using var raw = new MemoryStream(image, writable: false);
        Assert.Equal("Invalid ext metadata prefix for group 33", Assert.Throws<IOException>(() => new ExtFileSystem(raw)).Message);
        Assert.Equal(2 * Block, raw.Position);
    }

    [Theory]
    [InlineData(993)] // Last backup in the first metagroup.
    [InlineData(1025)] // Second primary, no superblock.
    [InlineData(1057)] // Second metagroup's backup, no superblock.
    [InlineData(801)] // Group 25 has a superblock alone.
    public void AttributeStorageCannotAliasMetadata(int address)
    {
        var image = Image();
        Put(image, ValueInode + 40, (uint)address);
        using (var raw = new MemoryStream(image, writable: false))
        using (var fs = new ExtFileSystem(raw))
        {
            Assert.Equal(2, fs.GetExtendedAttributeNamesNoFollow("file").Count);
            Assert.Contains("reserved block", Assert.Throws<IOException>(() =>
                fs.GetExtendedAttributeNoFollow("file", 1, "a"u8.ToArray())).Message);
            Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("alias"));
        }

        Put(image, Owner + 104, (uint)address);
        using var reopened = new MemoryStream(image, writable: false);
        using var second = new ExtFileSystem(reopened);
        Assert.Contains("Reserved ext attribute block", Assert.Throws<IOException>(() => second.GetUnixFileInfo("file")).Message);
        Assert.Equal(new byte[] { 0x22 }, second.ReadAllBytes("other"));
    }

    [Theory]
    [InlineData(1025, true)]
    [InlineData(1057, true)]
    [InlineData(1026, false)]
    [InlineData(1058, false)]
    [InlineData(1089, false)] // The last present group is not the nominal last replica.
    [InlineData(802, false)]
    public void BitmapLocationIsCheckedLazilyAcrossFlexGroups(int address, bool reserved)
    {
        var image = Image();
        image[Block + 97] |= 2;
        Put(image, 2 * Block, (uint)address);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        if (reserved)
        {
            Assert.Contains("bitmap", Assert.Throws<IOException>(() => fs.IsBlockAllocated(31)).Message);
        }
        else
        {
            Assert.False(fs.IsBlockAllocated(31));
        }

        Assert.True(fs.IsInodeAllocated(523));
    }
}