using DiscUtils;
using DiscUtils.Ext;
using DiscUtils.Streams;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;

namespace LibraryTests.Ext;

public class SpaceAccountingTests
{
    // Linux 7.0 statfs on the checked-in fixtures, mounted read-only without journal replay.
    [Theory]
    [InlineData("data.ext4.dat.gz", 1024, 63, 44)]
    [InlineData("data.ext4.links.gz", 4096, 10966, 10956)]
    public void ReportsDataAndFreeBlocks(string file, int blockSize, long dataBlocks, long freeBlocks)
    {
        using var image = Helpers.Helpers.LoadTestDataFileFromGZipFile("Ext", file);
        using var fs = new ExtFileSystem(image);
        Assert.Equal(dataBlocks * blockSize, fs.Size);
        Assert.Equal(freeBlocks * blockSize, fs.AvailableSpace);
        Assert.Equal((dataBlocks - freeBlocks) * blockSize, fs.UsedSpace);
        Assert.Equal(image.Length, fs.TotalSectors * fs.SectorSize);
        Assert.Equal(image.Length, fs.TotalClusters * fs.ClusterSize);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(1834)]
    [InlineData(uint.MaxValue)]
    public void InternalJournalIsCountedOnceRegardlessOfCachedOverhead(uint overhead)
    {
        using var image = Helpers.Helpers.LoadTestDataFileFromGZipFile("Ext", "data.ext4.links.gz");
        image.Position = 1024;
        var header = new byte[1024];
        StreamUtilities.ReadExactly(image, header, 0, header.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x248), overhead);
        SuperBlockChecksumTest.UpdateChecksum(header);
        image.Position = 1024;
        image.Write(header, 0, header.Length);

        using var fs = new ExtFileSystem(image);
        Assert.Equal(10966 * 4096, fs.Size);
        Assert.Equal(10 * 4096, fs.UsedSpace);
        Assert.True(fs.FileExists("/dir4/file4"));
    }

    [Theory]
    [InlineData(0, 0, 10)] // Every group
    [InlineData(0, 1, 6)] // 0, 1, 3, 5, 7 and 9
    [InlineData(0x200, 1, 3)] // sparse_super2 overrides sparse_super
    public void CountsOnlyActualSuperblockAndDescriptorCopies(int compat, int readOnly, int copies)
    {
        const int groups = 10;
        const int blocks = 1 + groups * 8192;
        var header = Header(0, blocks, 8192, 16);
        Write32(header, 92, compat);
        Write32(header, 100, readOnly);
        Write16(header, 206, 1); // One reserved GDT block per copy
        Write32(header, 0x24C, 1);
        Write32(header, 0x250, 9);
        var descriptors = new byte[groups * 32];
        for (var i = 0; i < groups; i++)
        {
            Write32(descriptors, i * 32 + 8, i * 8192 + 6);
            Write16(descriptors, i * 32 + 12, 100);
        }

        using var image = CreateImage(header, descriptors, 1024, blocks);
        using var fs = new ExtFileSystem(image);
        // Exclude the boot block, two bitmaps and two inode table blocks per group,
        // and three blocks for each superblock with its descriptor and reserve.
        Assert.Equal((blocks - 1 - groups * 4 - copies * 3) * 1024, fs.Size);
        Assert.Equal(1000 * 1024, fs.AvailableSpace);
        Assert.Equal(fs.Size, fs.AvailableSpace + fs.UsedSpace);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)] // Smaller than the metadata itself
    [InlineData(2)]
    [InlineData(4)] // Would leave fewer blocks than are free
    [InlineData(uint.MaxValue)]
    public void BigAllocCountsSharedMetadataClustersOnce(uint overhead)
    {
        var header = Header(2, 128, 128, 128);
        Write32(header, 28, 4); // 16 KiB clusters, 4 KiB blocks
        Write32(header, 36, 32);
        Write32(header, 100, 0x200); // BIGALLOC
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x248), overhead);
        var descriptors = new byte[32];
        Write32(descriptors, 0, 2);
        Write32(descriptors, 4, 3);
        Write32(descriptors, 8, 4);
        Write16(descriptors, 12, 29);

        using var image = CreateImage(header, descriptors, 4096, 128);
        using var fs = new ExtFileSystem(image);
        // The superblock, GDT and two bitmaps share cluster 0. The inode table fills cluster 1.
        Assert.Equal(30 * 16384, fs.Size);
        Assert.Equal(29 * 16384, fs.AvailableSpace);
        Assert.Equal(16384, fs.UsedSpace);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 3)]
    [InlineData(2, 0)]
    [InlineData(2, 3)]
    public void BigAllocFallbackPreservesDescriptorOverhead(int blockLog, int reservedDescriptorBlocks)
    {
        const int blocks = 64;
        var blockSize = 1024 << blockLog;
        var header = Header(blockLog, blocks, blocks, Math.Max(16, blockSize / 128));
        Write32(header, 20, 0);
        Write32(header, 28, blockLog + 1);
        Write32(header, 36, blocks / 2);
        Write32(header, 100, 0x200);
        Write16(header, 206, reservedDescriptorBlocks);
        var descriptors = new byte[32];
        Write32(descriptors, 0, 8);
        Write32(descriptors, 4, 9);
        Write32(descriptors, 8, 10);
        Write16(descriptors, 12, 20);

        using var image = CreateImage(header, descriptors, blockSize, blocks);
        using var fs = new ExtFileSystem(image);

        // The fallback charges one allocation unit for the group-relative superblock
        // and descriptor table, one for the two bitmaps and one for the inode table.
        // Reserved descriptor blocks are not part of this space-accounting overhead.
        Assert.Equal(58L * blockSize, fs.Size);
        Assert.Equal(40L * blockSize, fs.AvailableSpace);
        Assert.Equal(18L * blockSize, fs.UsedSpace);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(262144)] // A 4 GiB journal
    public void HighBlockCountsAndLargeDescriptorTableUseFullWidth(int journalBlocks)
    {
        const int groups = 32770;
        const int blocksPerGroup = 131072;
        const long blocks = (long)groups * blocksPerGroup;
        var header = Header(4, blocks, blocksPerGroup, 128);
        Write32(header, 92, journalBlocks == 0 ? 0x200 : 0x204); // sparse_super2, optional journal
        Write32(header, 96, 0x80); // 64bit
        Write16(header, 254, 64);
        Write32(header, 0x24C, 1);
        Write32(header, 0x250, groups - 1);
        var remainingJournalBlocks = journalBlocks;
        var descriptors = new byte[groups * 64];
        for (var i = 0; i < groups; i++)
        {
            var start = (long)i * blocksPerGroup;
            var prefix = i == 0 || i == 1 || i == groups - 1 ? 130 : 0; // Superblock plus 129 descriptor blocks
            var table = start + prefix + 2;
            Write32(descriptors, i * 64 + 8, table);
            Write32(descriptors, i * 64 + 0x28, table >> 32);
            var free = blocksPerGroup - prefix - 3 - (i == 0 ? 1 : 0);
            if (i >= 2 && remainingJournalBlocks > 0)
            {
                var journalInGroup = Math.Min(remainingJournalBlocks, free);
                remainingJournalBlocks -= journalInGroup;
                free -= journalInGroup;
            }

            Write16(descriptors, i * 64 + 12, free & 0xFFFF);
            Write16(descriptors, i * 64 + 0x2C, free >> 16);
        }

        // Put the journal inode in the last group, exercising the high word of bg_inode_table.
        const int lastGroup = groups - 1;
        if (journalBlocks != 0)
        {
            Write32(header, 224, lastGroup * 128 + 8);
        }

        using var image = CreateImage(header, descriptors, 16384, blocks);
        if (journalBlocks != 0)
        {
            var inode = new byte[128];
            Write16(inode, 0, 0x8180); // Regular file
            Write16(inode, 26, 1);
            var length = (long)journalBlocks * 16384;
            Write32(inode, 4, length);
            Write32(inode, 108, length >> 32); // i_size_high
            const int journalStart = 2 * blocksPerGroup + 3;
            Write32(inode, 40, journalStart);
            image.Position = ((long)lastGroup * blocksPerGroup + 132) * 16384 + 7 * 128;
            image.Write(inode, 0, inode.Length);

            var journal = new byte[1024];
            BinaryPrimitives.WriteUInt32BigEndian(journal, 0xC03B3998);
            BinaryPrimitives.WriteUInt32BigEndian(journal.AsSpan(4), 4);
            BinaryPrimitives.WriteUInt32BigEndian(journal.AsSpan(12), 16384);
            BinaryPrimitives.WriteUInt32BigEndian(journal.AsSpan(16), (uint)journalBlocks);
            image.Position = (long)journalStart * 16384;
            image.Write(journal, 0, journal.Length);
        }

        using var fs = new ExtFileSystem(image);
        Assert.Equal(blocks, fs.TotalClusters);
        Assert.Equal(blocks * 32, fs.TotalSectors);
        Assert.Equal((blocks - 3 * groups - 3 * 130 - journalBlocks) * 16384, fs.Size);
        Assert.Equal(fs.Size - 16384, fs.AvailableSpace);
        Assert.Equal(16384, fs.UsedSpace);
    }

    [Theory]
    [InlineData(0, 0, 2, 8192, 8192)] // INV-LAYOUT-004
    [InlineData(0, 0, 0, 8192, 8191)]
    [InlineData(0, 0, 0, 8190, 8190)]
    [InlineData(0, 0, 32, 8192, 8192)]
    [InlineData(0, 0, 0, 8193, 8193)]
    [InlineData(0x200, 2, 1, 128, 128)]
    [InlineData(0x200, 2, 4, 128, 31)]
    [InlineData(0x200, 2, 4, 128, 0)]
    [InlineData(0x200, 0, 1, 16386, 8193)]
    [InlineData(0x200, 0, 20, 8388608, 4104)] // Product wraps to 8388608 in 32 bits
    [InlineData(0x200, 0, 21, 16777216, 8)]
    [InlineData(0x200, 0, 64, 8192, 8192)]
    public void RejectsInvalidClusterGeometry(int features, int blockLog, int clusterLog, int blocks, int clusters)
    {
        var header = Header(blockLog, 64, blocks, 32);
        Write32(header, 28, clusterLog);
        Write32(header, 36, clusters);
        Write32(header, 100, features);
        var descriptors = new byte[32];
        Write32(descriptors, 8, 5);
        using var image = CreateImage(header, descriptors, 1024 << blockLog, 64);
        Assert.Throws<IOException>(() => new ExtFileSystem(image));
        Assert.Equal(2048, image.Position);
    }

    [Theory]
    [InlineData(2, 2, 128)] // One block per cluster
    [InlineData(0, 4, 8192)] // First data block zero, descriptor table in block two
    [InlineData(0, 18, 8)] // Linux v7.3 limit of 256 MiB
    [InlineData(0, 19, 8)]
    [InlineData(0, 20, 8)] // DiscUtils supports read-only access up to 1 GiB
    public void AcceptsBigAllocRatios(int blockLog, int clusterLog, int clusters)
    {
        var blocks = clusters << (clusterLog - blockLog);
        var header = Header(blockLog, blocks, blocks, 32);
        Write32(header, 20, 0);
        Write32(header, 28, clusterLog);
        Write32(header, 36, clusters);
        Write32(header, 100, 0x200);
        var descriptors = new byte[32];
        Write32(descriptors, 0, 3);
        Write32(descriptors, 4, 4);
        Write32(descriptors, 8, 5);
        Write16(descriptors, 12, 1);
        using var image = CreateImage(header, descriptors, 1024 << blockLog, blocks);
        using var fs = new ExtFileSystem(image);
        Assert.Equal(1024L << clusterLog, fs.AvailableSpace);
    }

    [Theory]
    [InlineData(32)]
    [InlineData(96)]
    [InlineData(2048)]
    public void Bounds64BitDescriptorSize(int size)
    {
        var header = Header(2, 64, 128, 32);
        Write32(header, 96, 0x80);
        Write16(header, 254, size);
        var descriptors = new byte[1024];
        Write32(descriptors, 8, 5);
        using var image = CreateImage(header, descriptors, 4096, 64);
        Assert.Throws<IOException>(() => new ExtFileSystem(image));
        Assert.Equal(2048, image.Position);

        Write16(header, 254, 1024);
        image.Position = 1024;
        image.Write(header, 0, header.Length);
        using var reopened = new ExtFileSystem(image);
        Assert.Equal(59 * 4096, reopened.Size);
    }

    [Theory]
    [InlineData(15)]
    [InlineData(7)]
    [InlineData(8193)]
    public void BoundsInodesPerGroup(int inodes)
    {
        var header = Header(0, 2048, 8192, inodes);
        var descriptors = new byte[32];
        Write32(descriptors, 8, 5);
        using var image = CreateImage(header, descriptors, 1024, 2048);
        Assert.Throws<IOException>(() => new ExtFileSystem(image));
        Assert.Equal(2048, image.Position);
    }

    [Fact]
    public void ReservedDescriptorsMustFitOneBlockOfPointers()
    {
        var header = Header(0, 1024, 8192, 16);
        Write16(header, 206, 257);
        var descriptors = new byte[32];
        Write32(descriptors, 8, 262);
        using var image = CreateImage(header, descriptors, 1024, 1024);
        Assert.Throws<IOException>(() => new ExtFileSystem(image));
        Assert.Equal(2048, image.Position);

        Write16(header, 206, 256);
        image.Position = 1024;
        image.Write(header, 0, header.Length);
        using var reopened = new ExtFileSystem(image);
        Assert.Equal(761 * 1024, reopened.Size);
    }

    [Theory]
    [InlineData(8, 8)]
    [InlineData(8, 9)]
    [InlineData(9, 8)]
    public void TableConflictPrecedesJournalAndRootReads(int first, int second)
    {
        var header = Header(0, 129, 64, 16);
        Write32(header, 76, 0); // Original revision uses 128-byte inodes.
        Write32(header, 92, 4);
        Write32(header, 224, 8); // Unreadable journal and root.
        var bytes = new byte[129 * 1024];
        header.CopyTo(bytes, 1024);
        Write32(bytes, 2048 + 8, first);
        Write32(bytes, 2048 + 32 + 8, second);
        var original = (byte[])bytes.Clone();
        const string reason = "Overlapping ext inode tables for groups 0 and 1";
        using var raw = new MemoryStream(bytes, writable: false);
        Assert.Equal(reason, Assert.Throws<IOException>(() => new ExtFileSystem(raw)).Message);
        Assert.Equal(3072, raw.Position);
        Assert.Equal(reason, Assert.Throws<IOException>(() => new ExtFileSystem(raw, new FileSystemParameters())).Message);
        Assert.True(raw.CanRead);
        Assert.Equal(3072, raw.Position);

        DiscUtils.Ext.Formats.Register();
        using var other = new MemoryStream(bytes, writable: false);
        var detected = FileSystemManager.DetectFileSystems(other).Single(info => info.Name == "ext");
        Assert.Equal(reason, Assert.Throws<IOException>(() => detected.Open(other)).Message);
        Assert.Equal(3072, other.Position);
        Assert.True(other.CanRead);
        Assert.Equal(original, bytes);
    }

    [Theory]
    [InlineData(8, 10)]
    [InlineData(10, 8)]
    [InlineData(8, 11)]
    [InlineData(11, 8)]
    public void DisjointTablesPreserveSpaceAccounting(int first, int second)
    {
        var header = Header(0, 129, 64, 16);
        Write32(header, 96, 0x200);
        var descriptors = new byte[64];
        Write32(descriptors, 8, first);
        Write32(descriptors, 32 + 8, second);
        Write16(descriptors, 32 + 12, 7);
        using var image = CreateImage(header, descriptors, 1024, 129);
        using var fs = new ExtFileSystem(image);
        Assert.Equal(116 * 1024, fs.Size);
        Assert.Equal(7 * 1024, fs.AvailableSpace);
    }

    [Fact]
    public void TableConflictUsesBothAddressWordsAndIncludesTheFinalPartialGroup()
    {
        const int size = 16384;
        const int perGroup = 131072;
        const int groups = 32769;
        const long blocks = (1L << 32) + 134;
        var header = Header(4, blocks, perGroup, 128);
        Write32(header, 96, 0x280);
        Write16(header, 254, 64);
        var descriptors = new byte[groups * 64];
        for (var i = 0; i < groups; i++)
        {
            var start = ((long)i * perGroup) + 132;
            Write32(descriptors, (i * 64) + 8, start);
            Write32(descriptors, (i * 64) + 40, start >> 32);
        }

        // Two one-block tables above 2^32. The last can end exactly at EOF.
        const int previous = (groups - 2) * 64;
        const int last = previous + 64;
        Write32(descriptors, previous + 8, 132);
        Write32(descriptors, previous + 40, 1);
        Write32(descriptors, last + 8, 132);
        using var damaged = CreateImage(header, descriptors, size, blocks);
        Assert.Equal("Overlapping ext inode tables for groups 32767 and 32768",
            Assert.Throws<IOException>(() => new ExtFileSystem(damaged)).Message);

        Write32(descriptors, last + 8, 133); // Group zero and the penultimate table share a low word.
        using var corrected = CreateImage(header, descriptors, size, blocks);
        using var fs = new ExtFileSystem(corrected);
        Assert.Equal(blocks, fs.TotalClusters);
    }

    [Fact]
    public void ChecksInodeTableInLastGroupBeforeReadingRoot()
    {
        var header = Header(0, 129, 64, 16);
        var descriptors = new byte[64];
        Write32(descriptors, 8, 5);
        Write32(descriptors, 32 + 8, 128); // Second table needs two blocks
        using var image = CreateImage(header, descriptors, 1024, 130);
        Assert.Throws<IOException>(() => new ExtFileSystem(image));
        Assert.Equal(3072, image.Position);

        Write32(descriptors, 32 + 8, 127);
        image.Position = 2048;
        image.Write(descriptors, 0, descriptors.Length);
        using var reopened = new ExtFileSystem(image);
        Assert.Equal(116 * 1024, reopened.Size);
    }

    [Fact]
    public void TablesMustFitInsideDeclaredBlocksEvenWithTrailingStorage()
    {
        var header = Header(0, 2, 8192, 16);
        var descriptors = new byte[32];
        Write32(descriptors, 8, 63);
        using var image = CreateImage(header, descriptors, 1024, 65);
        var error = Assert.Throws<IOException>(() => new ExtFileSystem(image));
        Assert.Contains("descriptor table", error.Message);
        Assert.Equal(2048, image.Position);

        Write32(header, 4, 64);
        image.Position = 1024;
        image.Write(header, 0, header.Length);
        error = Assert.Throws<IOException>(() => new ExtFileSystem(image));
        Assert.Contains("block group 0", error.Message);

        Write32(descriptors, 8, 62);
        WriteRoot(image, 62, 1024, 128);
        image.Position = 2048;
        image.Write(descriptors, 0, descriptors.Length);
        using var reopened = new ExtFileSystem(image);
        Assert.Equal(57 * 1024, reopened.Size);
    }

    [Theory]
    [InlineData(0, 15)] // Mismatched total inode count
    [InlineData(20, 0)] // 1 KiB blocks without clustering
    [InlineData(20, 64)] // No data blocks
    [InlineData(88, 64)]
    [InlineData(88, 192)]
    [InlineData(88, 2048)]
    [InlineData(4, 65)] // Beyond the source length
    [InlineData(24, 32)] // Invalid block size shift
    [InlineData(32, 0)] // Zero blocks per group
    [InlineData(40, 0)] // Zero inodes per group
    [InlineData(96, 0x80)] // 64bit without a large enough descriptor
    public void RejectsInvalidGeometry(int field, int value)
    {
        var header = Header(0, 64, 8192, 16);
        Write32(header, field, value);
        var descriptors = new byte[32];
        Write32(descriptors, 8, 5);
        using var image = CreateImage(header, descriptors, 1024, 64);
        Assert.ThrowsAny<IOException>(() => new ExtFileSystem(image));
        Assert.True(image.CanRead);
    }

    [Fact]
    public void ImpossibleFreeCountIsRejected()
    {
        var header = Header(0, 64, 8192, 16);
        var descriptors = new byte[32];
        Write32(descriptors, 8, 5);
        Write16(descriptors, 12, 58); // Only 57 data blocks
        using var image = CreateImage(header, descriptors, 1024, 64);
        Assert.ThrowsAny<IOException>(() => new ExtFileSystem(image));
        Assert.True(image.CanRead);

        Write16(descriptors, 12, 57);
        image.Position = 2048;
        image.Write(descriptors, 0, descriptors.Length);
        using var reopened = new ExtFileSystem(image);
        Assert.Equal(57 * 1024, reopened.Size);
        Assert.Equal(reopened.Size, reopened.AvailableSpace);
        Assert.Equal(0, reopened.UsedSpace);
    }

    /// <summary>Creates a minimal superblock for tests that only need space queries.</summary>
    internal static byte[] Header(int logBlockSize, long blocks, int blocksPerGroup, int inodesPerGroup)
    {
        var header = new byte[1024];
        var first = logBlockSize == 0 ? 1 : 0;
        var groups = (blocks - first + blocksPerGroup - 1) / blocksPerGroup;
        Write32(header, 0, groups * inodesPerGroup);
        Write32(header, 4, blocks);
        Write32(header, 20, first);
        Write32(header, 24, logBlockSize);
        Write32(header, 28, logBlockSize);
        Write32(header, 32, blocksPerGroup);
        Write32(header, 36, blocksPerGroup);
        Write32(header, 40, inodesPerGroup);
        Write16(header, 56, 0xEF53);
        Write32(header, 76, 1);
        Write32(header, 84, 11); // s_first_ino
        Write16(header, 88, 128);
        Write32(header, 336, blocks >> 32);
        return header;
    }

    /// <summary>Places the primary superblock and contiguous descriptor table in a sparse test image.</summary>
    internal static SparseMemoryStream CreateImage(byte[] header, byte[] descriptors, int blockSize, long blocks)
    {
        var image = new SparseMemoryStream(new SparseMemoryBuffer(65536), FileAccess.ReadWrite);
        image.SetLength(blocks * blockSize);
        image.Position = 1024;
        image.Write(header, 0, header.Length);
        image.Position = Math.Max(2048, blockSize);
        image.Write(descriptors, 0, descriptors.Length);

        // Invalid geometry tests can deliberately omit the table or place it beyond the image.
        var table = BinaryPrimitives.ReadUInt32LittleEndian(descriptors.AsSpan(8));
        if (table > 0 && table < blocks)
        {
            WriteRoot(image, table, blockSize, BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(88)));
        }

        return image;
    }

    private static void WriteRoot(Stream image, uint table, int blockSize, int inodeSize)
    {
        var root = new byte[128];
        Write16(root, 0, 0x41ed);
        Write32(root, 4, blockSize);
        Write16(root, 26, 2);
        image.Position = (long)table * blockSize + inodeSize;
        image.Write(root, 0, root.Length);
    }

    private static void Write16(byte[] buffer, int offset, int value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset), checked((ushort)value));

    private static void Write32(byte[] buffer, int offset, long value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset), unchecked((uint)value));
}