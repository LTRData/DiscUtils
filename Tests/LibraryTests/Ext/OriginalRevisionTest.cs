using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.Ext;

namespace LibraryTests.Ext;

public class OriginalRevisionTest
{
    private const int Block = 1024;
    private const int Table = 4 * Block;
    private const int FileOffset = Table + (10 * 128);

    // Keep the actual records at a fixed stride independent of the two stored fields.
    private static byte[] Image(uint first = 0, ushort size = 0, bool checksums = false)
    {
        var image = InodeChecksumTest.CreateImage(128, 0, false, 0, checksums);
        var header = image.AsSpan(Block, Block);
        header[76] = 0;
        header[62] = 7; // Minor revision does not select dynamic geometry.
        BinaryPrimitives.WriteUInt32LittleEndian(header[84..], first);
        BinaryPrimitives.WriteUInt16LittleEndian(header[88..], size);
        if (checksums)
        {
            SuperBlockChecksumTest.UpdateChecksum(header);
        }
        else
        {
            header[96] = 0;
            var directory = image.AsSpan(24 * Block, Block);
            directory[7] = directory[19] = directory[35] = 0;
        }

        return image;
    }

    [Theory]
    [InlineData(0u, 0)]
    [InlineData(11u, 128)]
    [InlineData(10u, 128)]
    [InlineData(12u, 128)]
    [InlineData(uint.MaxValue, 128)]
    [InlineData(11u, 127)]
    [InlineData(11u, 129)]
    [InlineData(14u, 256)]
    [InlineData(0u, 65535)]
    public async Task OriginalLayoutIgnoresDynamicFields(uint first, int size)
    {
        var image = Image(first, (ushort)size);
        // A 256-byte stride would return the other file at inode 11.
        image.AsSpan(FileOffset + 128, 128).CopyTo(image.AsSpan(Table + (10 * 256)));
        var original = (byte[])image.Clone();
        using var stream = new MemoryStream(image, writable: true);
        using (var fs = new ExtFileSystem(stream))
        {
            Assert.True(fs.FileExists("file"));
            Assert.Equal(11, fs.GetUnixFileInfo("alias").Inode);
            Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("file"));
            Assert.Equal(3, fs.GetFileSystemEntries("", "*", SearchOption.AllDirectories).Count());
            Assert.Null(fs.GetRawFileInfo(["other"u8.ToArray()]).BirthTimeUtc);
            using var file = fs.OpenRawFile(["other"u8.ToArray()]);
            var data = new byte[2];
            Assert.Equal(1, await file.ReadAsync(data, 0, data.Length));
            Assert.Equal(0x22, data[0]);
            Assert.Equal(-1, file.ReadByte());
        }

        DiscUtils.Ext.Formats.Register();
        using (var reopened = FileSystemManager.DetectFileSystems(stream).Single(info => info.Name == "ext").Open(stream))
        {
            Assert.Equal(new byte[] { 0x22 }, reopened.ReadAllBytes("other"));
            Assert.True(reopened.FileExists("alias"));
        }

        Assert.Equal(original, image);
    }

    [Theory]
    [InlineData(8, 0, 0)]
    [InlineData(0, 2, 0)]
    [InlineData(0, 0, 2)]
    [InlineData(8, 2, 2)]
    public void SupportedFeaturesRemainEffective(int compat, int incompat, int readOnly)
    {
        var image = Image();
        image[Block + 92] = (byte)compat;
        image[Block + 96] = (byte)incompat;
        image[Block + 100] = (byte)readOnly;
        if (incompat != 0)
        {
            image[(24 * Block) + 7] = 1;
        }

        if (readOnly != 0)
        {
            image[FileOffset + 108] = 1;
        }

        if (compat != 0)
        {
            image[FileOffset + 104] = 31;
            var block = image.AsSpan(31 * Block);
            BinaryPrimitives.WriteUInt32LittleEndian(block, 0xea020000);
            block[4] = 1;
            block[8] = 1;
            InodeAttributeTest.Entry(block[32..], 1, "b"u8, 1020, 1);
            block[1020] = 0x62;
        }

        using var stream = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(stream);
        Assert.True(fs.FileExists("file"));
        Assert.Equal(readOnly == 0 ? 1 : (1L << 32) + 1, fs.GetFileLength("alias"));
        if (readOnly != 0)
        {
            using var file = fs.OpenRawFile(["file"u8.ToArray()]);
            file.Position = 1L << 32;
            Assert.Equal(0, file.ReadByte());
            Assert.Equal(-1, file.ReadByte());
        }

        if (compat != 0)
        {
            Assert.Equal(new byte[] { 0x62 }, fs.GetExtendedAttributeNoFollow("file", 1, "b"u8.ToArray()));
        }
    }

    [Fact]
    public void ChecksumsCoverStoredFieldsAndFixedSizeInodes()
    {
        var image = Image(14, 256, true);
        var header = image.AsSpan(Block, Block);
        header[84] ^= 1;
        SuperBlockChecksumTest.AssertRejected(image, "Invalid ext superblock checksum");
        header[0x175] = 2;
        SuperBlockChecksumTest.AssertRejected(image, "Invalid ext superblock checksum type");
        header[0x175] = 1;
        SuperBlockChecksumTest.UpdateChecksum(header);
        image[FileOffset + 100] ^= 1;
        using var stream = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(stream);
        Assert.Contains("checksum", Assert.Throws<IOException>(() => fs.FileExists("file")).Message);
        Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("other"));
        image[FileOffset + 100] ^= 1;
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("alias"));
    }

    [Fact]
    public void ReservedPrefixIsIndependentOfStoredFirstInode()
    {
        var image = Image(16, 256);
        image[24 * Block] = 10;
        using var stream = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(stream);
        Assert.Equal("Invalid ext inode number", Assert.Throws<IOException>(() => fs.FileExists("file")).Message);
        Assert.False(fs.IsInodeAllocated(11));
        Assert.Contains("reserved inode", Assert.Throws<IOException>(() => fs.IsInodeAllocated(10)).Message);
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("alias"));
        image[(20 * Block) + 1] = 4;
        Assert.True(fs.IsInodeAllocated(11));
    }

    [Theory]
    [InlineData(0u, 96, 32, "Incompatible ext features present: 32")]
    [InlineData(0u, 99, 128, "Incompatible ext features present: 2147483648")]
    [InlineData(0u, 28, 1, "Invalid ext allocation cluster geometry")]
    [InlineData(0u, 0, 24, "Invalid ext block group count")]
    [InlineData(0u, 252, 7, "Invalid ext default hash version")]
    [InlineData(1u, 88, 0, "Invalid ext block or inode geometry")]
    [InlineData(65536u, 88, 0, "Invalid ext block or inode geometry")]
    public void InvalidHeadersFailBeforeDescriptorReads(uint revision, int offset, int value, string error)
    {
        var image = Image(11, 128);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(Block + 76), revision);
        image[Block + offset] = (byte)value;
        SuperBlockChecksumTest.AssertRejected(image, error);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(32)]
    public void InodeAddressingCrossesIntoPartialGroup(int number)
    {
        // Blocks 1-32 and 33-40. Each group has a superblock, GDT, two bitmaps
        // and a two-block inode table. The second table occupies blocks 37-38.
        var image = Image(32, 256);
        Array.Resize(ref image, 41 * Block);
        var header = image.AsSpan(Block, Block);
        header[0] = 32;
        header[4] = 41;
        BinaryPrimitives.WriteUInt32LittleEndian(header[32..], 32);
        BinaryPrimitives.WriteUInt32LittleEndian(header[36..], 32);
        var descriptor = image.AsSpan((2 * Block) + 32, 32);
        descriptor[0] = 35;
        descriptor[4] = 36;
        descriptor[8] = 37;
        var index = (number - 1) % 16;
        var table = number == 16 ? Table : 37 * Block;
        image.AsSpan(FileOffset, 128).CopyTo(image.AsSpan(table + (index * 128)));
        image[24 * Block] = (byte)number;
        var bitmap = number == 16 ? 20 : 36;
        image[(bitmap * Block) + (index / 8)] = (byte)(1 << (index % 8));

        using var stream = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(stream);
        Assert.Equal(28 * Block, fs.Size);
        Assert.True(fs.IsInodeAllocated(number));
        Assert.False(fs.IsInodeAllocated(number == 16 ? 17 : 16));
        Assert.True(fs.FileExists("file"));
        Assert.Equal(number, fs.GetUnixFileInfo("file").Inode);
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("file"));
        Assert.False(fs.IsBlockAllocated(39));
        Assert.Contains("bitmap allocation", Assert.Throws<IOException>(() => fs.IsBlockAllocated(38)).Message);
        Assert.Contains("bitmap allocation", Assert.Throws<IOException>(() => fs.IsBlockAllocated(34)).Message);
    }

    [Fact]
    public void TableMustFitEvenWhenStoredSizeIsZero()
    {
        var image = Image();
        image[(2 * Block) + 8] = 31;
        using var stream = new MemoryStream(image, writable: false);
        Assert.Equal("Invalid ext block group 0", Assert.Throws<IOException>(() => new ExtFileSystem(stream)).Message);
        image[(2 * Block) + 8] = 4;
        using var fs = new ExtFileSystem(stream);
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("file"));
    }

    [Theory]
    [InlineData(0x240)]
    [InlineData(0x280)]
    public void SpecialInodesRemainProtected(int field)
    {
        var image = Image();
        image[Block + field] = 11;
        using var stream = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(stream);
        Assert.Equal("Invalid ext inode number", Assert.Throws<IOException>(() => fs.FileExists("alias")).Message);
        Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("other"));
    }

    [Fact]
    public void DiscoveryStillRequiresCompleteHeaderAndMagic()
    {
        var image = Image();
        DiscUtils.Ext.Formats.Register();
        using var truncated = new MemoryStream(image, 0, (2 * Block) - 1, writable: false);
        Assert.DoesNotContain(FileSystemManager.DetectFileSystems(truncated), info => info.Name == "ext");
        Assert.Throws<EndOfStreamException>(() => new ExtFileSystem(truncated));
        image[Block + 56] = 0;
        using var raw = new MemoryStream(image, writable: false);
        Assert.DoesNotContain(FileSystemManager.DetectFileSystems(raw), info => info.Name == "ext");
        Assert.StartsWith("Invalid superblock magic", Assert.Throws<IOException>(() => new ExtFileSystem(raw)).Message);
        Assert.Equal(2 * Block, raw.Position);
    }
}