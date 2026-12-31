using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.Ext;

namespace LibraryTests.Ext;

/// <summary>Opening a stored view requires journal accounting metadata but never loads JBD2.</summary>
public class JournalTest
{
    private const int Block = 1024;
    private const int Table = 4 * Block;
    private const int Journal = Table + (7 * 256);
    private const int Map = Journal + 40;
    private const int Node = 28 * Block;
    private const uint Seed = 0xaf155dfd;

    [Fact]
    public void EncryptedJournalCannotSupplyInternalMetadata()
    {
        var image = Image();
        image[Journal + 33] |= 8;
        RefreshInode(image);
        Reject(image, "Invalid ext encrypted internal inode 8");
    }

    [Theory]
    [InlineData(0xc03b3998u, 3u, false, false)]
    [InlineData(0xc03b3998u, 4u, true, true)]
    [InlineData(0u, 3u, true, false)]
    [InlineData(0xc03b3998u, 7u, false, true)]
    [InlineData(0u, 0u, false, false)]
    [InlineData(0u, 0u, true, true)]
    public void StoredViewIgnoresJournalContents(uint magic, uint type, bool recovery, bool fastCommit)
    {
        var image = Image();
        Put32(image, Block + 92, fastCommit ? 0x404u : 4u);
        Put32(image, Block + 96, recovery ? 0x2006u : 0x2002u);
        Put32(image, Block + 228, 123);
        Put32(image, Block + 268, uint.MaxValue); // Conflicting backup map
        RefreshHeader(image);
        if (type != 0)
        {
            var data = image.AsSpan(27 * Block, Block);
            data.Fill(0xff); // Impossible block size, length, features and checksum
            BinaryPrimitives.WriteUInt32BigEndian(data, magic);
            BinaryPrimitives.WriteUInt32BigEndian(data[4..], type);
        }

        var original = (byte[])image.Clone();
        using var raw = new MemoryStream(image, writable: false);
        using (var fs = new ExtFileSystem(raw))
        {
            Assert.True(fs.FileExists("file"));
            Assert.Equal(fs.Size - fs.AvailableSpace, fs.UsedSpace);
        }

        Assert.True(raw.CanRead);
        DiscUtils.Ext.Formats.Register();
        var info = FileSystemManager.DetectFileSystems(raw).Single(item => item.Name == "ext");
        using (var reopened = info.Open(raw))
        {
            Assert.True(reopened.FileExists("alias"));
        }

        Assert.True(raw.CanRead);
        Assert.Equal(original, image);
    }

    [Theory]
    [InlineData(0u, 8u, 0u)]
    [InlineData(0u, 0u, 0u)]
    [InlineData(4u, 0u, 0u)]
    [InlineData(0x404u, 0u, 123u)]
    public void NoInternalJournalSkipsStaleMetadataAndCharge(uint features, uint number, uint device)
    {
        var image = Image();
        var reference = Image();
        BinaryPrimitives.WriteUInt32BigEndian(reference.AsSpan(27 * Block), 0xc03b3998);
        BinaryPrimitives.WriteUInt32BigEndian(reference.AsSpan((27 * Block) + 4), 4);
        using var baseline = new MemoryStream(reference, writable: false);
        using var control = new ExtFileSystem(baseline);
        Put32(image, Block + 92, features);
        Put32(image, Block + 96, 0x2006);
        Put32(image, Block + 224, number);
        Put32(image, Block + 228, device);
        image[Journal] ^= 1;
        RefreshHeader(image);
        using var raw = new BoundedImage(image, Journal);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(control.Size + Block, fs.Size);
        Assert.Equal(control.AvailableSpace, fs.AvailableSpace);
    }

    [Fact]
    public void JournalDeviceIsStillUnsupportedBeforeInodeAccess()
    {
        var image = Image();
        Put32(image, Block + 96, 0x200e);
        RefreshHeader(image);
        Reject(image, "Incompatible ext features present: IsJournalDevice", 2 * Block);
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(17u)]
    [InlineData(uint.MaxValue)]
    public void InvalidNumberFailsBeforeInodeRead(uint number)
    {
        var image = Image();
        Put32(image, Block + 224, number);
        RefreshHeader(image);
        Reject(image, $"Invalid ext journal inode number {number}", Table);
    }

    [Fact]
    public void RootCannotDoubleAsJournal()
    {
        var image = Image();
        Put32(image, Block + 224, 2);
        RefreshHeader(image);
        Reject(image, "Invalid ext type for inode 2");
    }

    [Fact]
    public void LastInodeCanSupplyAnInitializedZeroBlock()
    {
        var image = Image();
        const int last = Table + (15 * 256);
        Array.Copy(image, Journal, image, last, 256);
        InodeChecksumTest.UpdateChecksum(image.AsSpan(last, 256), 16, Seed);
        Put32(image, Block + 224, 16);
        RefreshHeader(image);
        Open(image);
    }

    [Theory]
    [InlineData(4, 0u, "internal journal size")]
    [InlineData(4, 1023u, "internal journal size")]
    [InlineData(4, 1025u, "internal journal size")]
    [InlineData(4, 33792u, "internal journal size")]
    [InlineData(108, 1u, "internal journal size")]
    [InlineData(26, 0u, "link count for inode 8")]
    [InlineData(0, 0x41edu, "type for inode 8")]
    [InlineData(40, 0u, "internal journal mapping")]
    [InlineData(40, 32u, "block pointer")]
    [InlineData(40, 0x7fffffffu, "block pointer")]
    [InlineData(84, 32u, "block pointer")]
    public void RequiredInodeMetadataStillRejectsOpen(int offset, uint value, string error)
    {
        var image = Image();
        Put32(image, Journal + offset, value);
        RefreshInode(image);
        Reject(image, "Invalid ext " + error);
    }

    [Fact]
    public void DamagedInodeAndUnsupportedInlineDataRemainDistinct()
    {
        var image = Image();
        Put32(image, Journal + 32, 0x10000000);
        Reject(image, "Invalid ext inode checksum for inode 8");
        RefreshInode(image);
        using var raw = new MemoryStream(image, writable: false);
        Assert.Throws<NotSupportedException>(() => new ExtFileSystem(raw));
    }

    [Theory]
    [InlineData(1u, 1)]
    [InlineData(0u, 0x8001)]
    public void SparseOrUnwrittenFirstExtentIsNotInitialized(uint first, int length)
    {
        var image = ExtentImage();
        Put32(image, Map + 12, first);
        Put16(image, Map + 16, (ushort)length);
        RefreshInode(image);
        Reject(image, "Invalid ext internal journal mapping");
        Put32(image, Map + 12, 0);
        Put16(image, Map + 16, 1);
        RefreshInode(image);
        Open(image);
    }

    [Fact]
    public void OnlyFirstIndexPathIsRequiredButItsFullRangeAndChecksumMatter()
    {
        var image = IndexedImage();
        // Block 29, the second child, is invalid and inaccessible.
        Open(image, Node + Block);
        using var truncated = new BoundedImage(image, Node + Block - 1);
        Assert.Throws<EndOfStreamException>(() => new ExtFileSystem(truncated));
        image[Node + 100] ^= 1;
        Reject(image, "Invalid ext extent block checksum");
        Put16(image, Node + 16, 2);
        RefreshNode(image);
        Reject(image, "Invalid allocation extent range");
        Put16(image, Node + 16, 1);
        RefreshNode(image);
        Open(image, Node + Block);
    }

    [Fact]
    public void FirstPathCannotCycleOrExceedSupportedDepth()
    {
        var image = IndexedImage();
        Put16(image, Map + 6, 2);
        Put16(image, Node + 6, 1);
        Put32(image, Node + 16, 28);
        Put32(image, Node + 20, 0);
        RefreshNode(image);
        RefreshInode(image);
        Reject(image, "Cyclic extent index");
        Put16(image, Map + 6, 6);
        RefreshInode(image);
        Reject(image, "Invalid extent tree depth");
    }

    [Fact]
    public async Task NamedJournalReadsPayloadOnlyOnExplicitAccess()
    {
        var image = Image();
        const int file = Table + (10 * 256);
        Put32(image, Block + 224, 11);
        Put32(image, file + 4, Block);
        InodeChecksumTest.UpdateChecksum(image.AsSpan(file, 256), 11, Seed);
        RefreshHeader(image);
        using var raw = new BoundedImage(image, 25 * Block);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(Block, fs.GetFileLength("file"));
        using var fileStream = fs.OpenFile("file", FileMode.Open, FileAccess.Read);
        using var alias = fs.OpenFile("alias", FileMode.Open, FileAccess.Read);
        var buffer = new byte[1];
        Assert.ThrowsAny<IOException>(() => fileStream.Read(buffer, 0, 1));
        await Assert.ThrowsAnyAsync<IOException>(() => alias.ReadAsync(buffer, 0, 1));
        using var complete = new MemoryStream(image, writable: false);
        using var reopened = new ExtFileSystem(complete);
        using var valid = reopened.OpenFile("alias", FileMode.Open, FileAccess.Read);
        Assert.Equal(0x11, valid.ReadByte());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void JournalStartCannotUseDescriptorOrReservedBlock(bool extents, bool indexed)
    {
        var image = indexed ? IndexedImage() : extents ? ExtentImage() : Image();
        var pointer = indexed ? Node + 20 : extents ? Map + 20 : Map;
        Put16(image, Block + 206, 1);
        RefreshHeader(image);
        foreach (var block in new uint[] { 2, 3, 4 })
        {
            Put32(image, pointer, block);
            if (indexed)
            {
                RefreshNode(image);
            }
            else
            {
                RefreshInode(image);
            }

            // Block 4 is outside the prefix. Its table claim is a separate consistency question.
            if (block == 4)
            {
                Open(image, Node + Block);
            }
            else
            {
                Reject(image, "Invalid ext internal journal mapping in metadata prefix");
            }
        }
    }

    [Theory]
    [InlineData(1u, false)] // Low word alone would point into the primary descriptor table.
    [InlineData(131072u, true)] // Only the high group has a backup.
    [InlineData(131201u, true)]
    [InlineData(131202u, false)]
    public void JournalPrefixUsesFullPhysicalAddress(uint low, bool reserved)
    {
        const int groups = 32770;
        const int size = 16384;
        const int perGroup = 131072;
        const long blocks = (long)groups * perGroup;
        var header = SpaceAccountingTests.Header(4, blocks, perGroup, 128);
        Put32(header, 92, 0x204);
        Put32(header, 96, 0xc0);
        Put32(header, 224, 8);
        Put16(header, 254, 64);
        Put32(header, 588, 2);
        Put32(header, 592, groups - 1);
        var descriptors = new byte[groups * 64];
        for (var i = 0; i < groups; i++)
        {
            var table = ((long)i * perGroup) + 132;
            Put32(descriptors, (i * 64) + 8, unchecked((uint)table));
            Put32(descriptors, (i * 64) + 40, (uint)(table >> 32));
        }

        using var image = SpaceAccountingTests.CreateImage(header, descriptors, size, blocks);
        var inode = new byte[128];
        Put16(inode, 0, 0x8180);
        Put32(inode, 4, size);
        Put16(inode, 26, 1);
        Put32(inode, 32, 0x80000);
        Put16(inode, 40, 0xf30a);
        Put16(inode, 42, 1);
        Put16(inode, 44, 4);
        Put16(inode, 56, 1);
        Put16(inode, 58, 1);
        Put32(inode, 60, low);
        image.Position = (132 * size) + (7 * 128);
        image.Write(inode, 0, inode.Length);
        if (reserved)
        {
            Assert.Equal("Invalid ext internal journal mapping in metadata prefix",
                Assert.Throws<IOException>(() => new ExtFileSystem(image)).Message);
        }
        else
        {
            using var fs = new ExtFileSystem(image);
            Assert.Equal(blocks, fs.TotalClusters);
        }
    }

    private static byte[] Image()
    {
        var image = InodeChecksumTest.CreateImage(256, 32, explicitSeed: true, Seed);
        Put32(image, Block + 92, 4);
        Put32(image, Block + 224, 8);
        Array.Copy(image, Table + (10 * 256), image, Journal, 256);
        Put32(image, Journal + 4, Block);
        Put32(image, Map, 27);
        RefreshInode(image);
        RefreshHeader(image);
        return image;
    }

    private static byte[] ExtentImage()
    {
        var image = Image();
        Put32(image, Block + 96, 0x2042);
        Put32(image, Journal + 32, 0x80000);
        Put16(image, Map, 0xf30a);
        Put16(image, Map + 2, 1);
        Put16(image, Map + 4, 4);
        Put16(image, Map + 16, 1);
        Put32(image, Map + 20, 27);
        RefreshInode(image);
        RefreshHeader(image);
        return image;
    }

    private static byte[] IndexedImage()
    {
        var image = ExtentImage();
        Array.Copy(image, Map, image, Node, 24);
        Put16(image, Node + 4, 84);
        Put32(image, Journal + 4, 2 * Block);
        Put16(image, Map + 2, 2);
        Put16(image, Map + 6, 1);
        Put32(image, Map + 16, 28);
        Put32(image, Map + 20, 0);
        Put32(image, Map + 24, 1);
        Put32(image, Map + 28, 29);
        RefreshNode(image);
        RefreshInode(image);
        return image;
    }

    private static void RefreshNode(byte[] image)
    {
        var input = new byte[8 + Block - 4];
        Put32(input, 0, 8);
        Array.Copy(image, Journal + 100, input, 4, 4);
        Array.Copy(image, Node, input, 8, Block - 4);
        Put32(image, Node + Block - 4, SuperBlockChecksumTest.ReferenceCrc32C(Seed, input));
    }

    private static void RefreshInode(byte[] image)
        => InodeChecksumTest.UpdateChecksum(image.AsSpan(Journal, 256), 8, Seed);

    private static void RefreshHeader(byte[] image)
        => SuperBlockChecksumTest.UpdateChecksum(image.AsSpan(Block, Block));

    private static void Put16(byte[] image, int offset, ushort value)
        => BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(offset), value);

    private static void Put32(byte[] image, int offset, uint value)
        => BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(offset), value);

    private static void Open(byte[] image, int limit = 27 * Block)
    {
        using var raw = new BoundedImage(image, limit);
        using var fs = new ExtFileSystem(raw);
        Assert.False(fs.CanWrite);
    }

    private static void Reject(byte[] image, string message, int limit = Node + Block)
    {
        using var raw = new BoundedImage(image, limit);
        Assert.Equal(message, Assert.Throws<IOException>(() => new ExtFileSystem(raw)).Message);
        Assert.True(raw.CanRead);
    }

    private sealed class BoundedImage(byte[] image, int limit) : MemoryStream(image, 0, limit, writable: false)
    {
        public override long Length { get; } = image.Length;
    }
}