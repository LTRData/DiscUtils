using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.Ext;
using DiscUtils.Streams;

namespace LibraryTests.Ext;

public class SuperBlockChecksumTest
{
    private const int SuperBlockOffset = 1024;
    private const int ChecksumOffset = 0x3fc;

    [Fact]
    public void EmbeddedSuperblockHasIndependentChecksum()
    {
        var image = LoadImage();
        var header = image.AsSpan(SuperBlockOffset, 1024);
        Assert.Equal(0x97ec326au, BinaryPrimitives.ReadUInt32LittleEndian(header[ChecksumOffset..]));
        Assert.Equal(0x97ec326au, ReferenceCrc32C(uint.MaxValue, header[..ChecksumOffset]));
        AssertReadable(image);
    }

    [Theory]
    [InlineData(0x78)] // Label
    [InlineData(0x68)] // Raw UUID
    [InlineData(0x3fb)] // Last protected byte
    [InlineData(0x3fc)] // Stored checksum
    public void InvalidChecksumRejectsBeforeMetadataReads(int offset)
    {
        var image = LoadImage();
        image[SuperBlockOffset + offset] ^= 1;
        AssertRejected(image, "Invalid ext superblock checksum");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(255)]
    public void UnknownChecksumTypeRejectsEvenWithMatchingChecksum(int type)
    {
        var image = LoadImage();
        image[SuperBlockOffset + 0x175] = (byte)type;
        UpdateChecksum(image.AsSpan(SuperBlockOffset, 1024));
        AssertRejected(image, "Invalid ext superblock checksum type");
    }

    [Theory]
    [InlineData(false, 0u)]
    [InlineData(false, 0x12345678u)]
    [InlineData(true, 0u)]
    [InlineData(true, 0x12345678u)]
    public void SeedSelectionDoesNotChangeSuperblockChecksum(bool explicitSeed, uint seed)
    {
        var image = LoadImage();
        var header = image.AsSpan(SuperBlockOffset, 1024);
        var features = BinaryPrimitives.ReadUInt32LittleEndian(header[0x60..]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[0x60..], explicitSeed ? features | 0x2000u : features & ~0x2000u);
        BinaryPrimitives.WriteUInt32LittleEndian(header[0x270..], seed);
        UpdateChecksum(header);
        var expected = explicitSeed ? seed : ReferenceCrc32C(uint.MaxValue, header.Slice(0x68, 16));
        // The embedded image has one 64-byte group descriptor in block two.
        GroupDescriptorChecksumTest.UpdateMetadataChecksum(image.AsSpan(2048, 64), 0, expected);
        // Refresh the embedded image's populated 128-byte inodes in table block 35.
        for (uint number = 1; number <= 16; number++)
        {
            var inode = image.AsSpan((35 * 1024) + (((int)number - 1) * 128), 128);
            if (BinaryPrimitives.ReadUInt16LittleEndian(inode) != 0)
            {
                InodeChecksumTest.UpdateChecksum(inode, number, expected);
                if ((BinaryPrimitives.ReadUInt16LittleEndian(inode) & 0xf000) == 0x4000)
                {
                    // Each directory in this embedded image has one contiguous extent.
                    var start = (int)BinaryPrimitives.ReadUInt32LittleEndian(inode[60..]);
                    var count = BinaryPrimitives.ReadUInt16LittleEndian(inode[56..]);
                    var generation = BinaryPrimitives.ReadUInt32LittleEndian(inode[100..]);
                    for (var i = 0; i < count; i++)
                    {
                        DirectoryChecksumTest.Protect(image.AsSpan((start + i) * 1024, 1024), expected, number, generation);
                    }
                }
            }
        }

        AssertReadable(image);
        var type = typeof(ExtFileSystem).Assembly.GetType("DiscUtils.Ext.SuperBlock");
        Assert.NotNull(type);
        var parsed = Assert.IsAssignableFrom<IByteArraySerializable>(Activator.CreateInstance(type));
        parsed.ReadFrom(header);
        var property = type.GetProperty("ChecksumSeed");
        Assert.NotNull(property);
        Assert.Equal(expected, Assert.IsType<uint>(property.GetValue(parsed)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoMetadataChecksumIgnoresChecksumFields(bool explicitSeed)
    {
        var image = LoadImage();
        var header = image.AsSpan(SuperBlockOffset, 1024);
        var features = BinaryPrimitives.ReadUInt32LittleEndian(header[0x64..]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[0x64..], features & ~0x400u);
        if (explicitSeed)
        {
            features = BinaryPrimitives.ReadUInt32LittleEndian(header[0x60..]);
            BinaryPrimitives.WriteUInt32LittleEndian(header[0x60..], features | 0x2000u);
        }

        header[0x175] = 255;
        header[ChecksumOffset] ^= 1;
        AssertReadable(image);
    }

    // Advertise the real device length for geometry checks, but supply only the primary header.
    private sealed class HeaderOnlyStream(byte[] image) : MemoryStream(image, 0, 2048, writable: false)
    {
        public override long Length { get; } = image.Length;
    }

    internal static void AssertRejected(byte[] image, string message)
    {
        var original = (byte[])image.Clone();
        using var raw = new HeaderOnlyStream(image);
        Assert.Equal(message, Assert.Throws<IOException>(() => new ExtFileSystem(raw)).Message);
        Assert.Equal(2048, raw.Position);
        Assert.True(raw.CanRead);
        DiscUtils.Ext.Formats.Register();
        using var reopened = new MemoryStream(image, writable: false);
        var info = FileSystemManager.DetectFileSystems(reopened).Single(info => info.Name == "ext");
        Assert.Equal(message, Assert.Throws<IOException>(() => info.Open(reopened)).Message);
        Assert.Equal(original, image);
    }

    private static void AssertReadable(byte[] image)
    {
        var original = (byte[])image.Clone();
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal("hello world\n"u8.ToArray(), fs.ReadAllBytes(Path.Combine("bar", "blah.txt")));
        Assert.Equal(original, image);
    }

    // Independent bitwise CRC-32C, retaining the uncomplemented accumulator.
    internal static uint ReferenceCrc32C(uint accumulator, ReadOnlySpan<byte> data)
    {
        foreach (var value in data)
        {
            accumulator ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                accumulator = (accumulator & 1) != 0 ? (accumulator >> 1) ^ 0x82f63b78u : accumulator >> 1;
            }
        }

        return accumulator;
    }

    /// <summary>Refresh the primary superblock checksum after an intentional test-only edit.</summary>
    internal static void UpdateChecksum(Span<byte> header)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(header[ChecksumOffset..], ReferenceCrc32C(uint.MaxValue, header[..ChecksumOffset]));
    }

    private static byte[] LoadImage()
    {
        using var source = Helpers.Helpers.LoadTestDataFileFromGZipFile("Ext", "data.ext4.dat.gz");
        using var copy = new MemoryStream();
        source.CopyTo(copy);
        return copy.ToArray();
    }
}