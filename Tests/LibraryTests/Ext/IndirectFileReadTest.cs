using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading.Tasks;
using DiscUtils.Ext;

namespace LibraryTests.Ext;

public class IndirectFileReadTest
{
    [Fact]
    public async Task ReadAsyncFollowsLastIndirectEntryAtImageEnd()
    {
        const int blockSize = 1024;
        const int rootBlock = 7;
        const int dataBlock = 8;
        const int indirectBlock = 9;
        const int lastIndirectFileBlock = 12 + blockSize / sizeof(uint) - 1;
        const int fileSize = (lastIndirectFileBlock + 1) * blockSize;
        const int dataOffset = 19;
        const int inodeSize = 128;
        const string fileName = "tail";
        byte[] expected = [0xCA, 0xFE, 0x12, 0x34, 0x56];

        // Minimal dynamic-revision Ext image with one group, one sparse file and a legacy block map.
        var image = new byte[(indirectBlock + 1) * blockSize];
        var superblock = blockSize;
        Write32(superblock + 0, 16); // s_inodes_count
        Write32(superblock + 4, indirectBlock + 1); // s_blocks_count
        Write32(superblock + 16, 5); // s_free_inodes_count
        Write32(superblock + 20, 1); // s_first_data_block
        Write32(superblock + 32, 8192); // s_blocks_per_group
        Write32(superblock + 36, 8192); // s_clusters_per_group
        Write32(superblock + 40, 16); // s_inodes_per_group
        Write16(superblock + 56, 0xEF53); // s_magic
        Write16(superblock + 58, 1); // clean file system
        Write32(superblock + 76, 1); // s_rev_level
        Write32(superblock + 84, 11); // s_first_ino
        Write16(superblock + 88, inodeSize); // s_inode_size
        Write32(superblock + 96, 2); // FILETYPE incompat feature

        const int inodeTableBlock = 5;
        var group = 2 * blockSize;
        Write32(group, 3); // bg_block_bitmap
        Write32(group + 4, 4); // bg_inode_bitmap
        Write32(group + 8, inodeTableBlock); // bg_inode_table
        Write16(group + 14, 5); // bg_free_inodes_count
        Write16(group + 16, 1); // bg_used_dirs_count
        image.AsSpan(3 * blockSize, 2 * blockSize).Fill(0xFF);
        image[4 * blockSize + 1] = 0x07; // inodes 12 through 16 are free

        var rootInode = inodeTableBlock * blockSize + inodeSize; // inode 2
        Write16(rootInode, 0x41ED); // directory, 0755
        Write32(rootInode + 4, blockSize);
        Write16(rootInode + 26, 2); // i_links_count
        Write32(rootInode + 28, 2); // i_blocks_lo in 512-byte units
        Write32(rootInode + 40, rootBlock); // i_block[0]

        const int fileInodeNumber = 11;
        var fileInode = inodeTableBlock * blockSize + (fileInodeNumber - 1) * inodeSize;
        Write16(fileInode, 0x81A4); // regular file, 0644
        Write32(fileInode + 4, fileSize);
        Write16(fileInode + 26, 1);
        Write32(fileInode + 28, 4); // data and indirect blocks
        Write32(fileInode + 88, indirectBlock); // i_block[12]

        var rootEntry = rootBlock * blockSize;
        WriteDirectoryEntry(rootEntry, 2, 12, 2, "."u8);
        WriteDirectoryEntry(rootEntry + 12, 2, 12, 2, ".."u8);
        WriteDirectoryEntry(rootEntry + 24, fileInodeNumber, blockSize - 24, 1, "tail"u8);

        expected.CopyTo(image, dataBlock * blockSize + dataOffset);
        Write32(image.Length - sizeof(uint), dataBlock);

        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var extent = Assert.Single(fs.PathToExtents(fileName));
        Assert.Equal(dataBlock * blockSize, extent.Start);
        Assert.Equal(blockSize, extent.Length);

        using var file = fs.OpenFile(fileName, FileMode.Open, FileAccess.Read);
        var position = lastIndirectFileBlock * blockSize + dataOffset;
        var actual = new byte[expected.Length];

        file.Position = position;
        Assert.Equal(actual.Length, file.Read(actual, 0, actual.Length));
        Assert.Equal(expected, actual);

        Array.Clear(actual, 0, actual.Length);
        file.Position = position;
        Assert.Equal(actual.Length, await file.ReadAsync(actual, 0, actual.Length));
        Assert.Equal(expected, actual);
        Assert.Equal(position + actual.Length, file.Position);
        Assert.Equal(dataBlock * blockSize + dataOffset + actual.Length, raw.Position);

        void WriteDirectoryEntry(int offset, uint inode, ushort length, byte type, ReadOnlySpan<byte> name)
        {
            Write32(offset, inode);
            Write16(offset + 4, length);
            image[offset + 6] = (byte)name.Length;
            image[offset + 7] = type;
            name.CopyTo(image.AsSpan(offset + 8));
        }

        void Write16(int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(offset), value);
        void Write32(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(offset), value);
    }
}
