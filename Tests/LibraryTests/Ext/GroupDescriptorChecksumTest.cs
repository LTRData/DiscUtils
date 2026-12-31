using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.Ext;
using DiscUtils.Streams;

namespace LibraryTests.Ext;

public class GroupDescriptorChecksumTest
{
    private const int BlockSize = 1024;
    private const int BlocksPerGroup = 128;
    private const int TableOffset = 2 * BlockSize;
    private const int ChecksumOffset = 0x1e;
    private const int GdtChecksum = 0x10;
    private const int MetadataChecksum = 0x400;

    [Theory]
    [InlineData(32, GdtChecksum, false, 4097)]
    [InlineData(64, MetadataChecksum, true, 2049)]
    [InlineData(128, MetadataChecksum, false, 1025)]
    [InlineData(512, GdtChecksum, false, 257)]
    [InlineData(1024, MetadataChecksum, true, 130)]
    public void DistributedTablesUseAbsoluteGroupChecksums(int size, int features, bool explicitSeed, int secondBlock)
    {
        var (header, descriptors, blocks) = CreateTable(size, features, explicitSeed, 0x12345678);
        header[96] |= 0x10;
        if (features == MetadataChecksum)
        {
            SuperBlockChecksumTest.UpdateChecksum(header);
        }

        using var image = CreateImage(header, descriptors, blocks);
        // Keep the first primary and the root at their original locations. Poison the
        // old contiguous continuation and the unused slots of the final block.
        var poison = new byte[BlockSize];
        poison.AsSpan().Fill(0xff);
        image.Position = TableOffset + BlockSize;
        image.Write(poison, 0, poison.Length);
        image.Position = secondBlock * BlockSize;
        image.Write(poison, 0, poison.Length);
        image.Position = secondBlock * BlockSize;
        image.Write(descriptors, BlockSize, size);
        var lastPosition = size == BlockSize ? 257 * BlockSize : (secondBlock * BlockSize) + size;
        image.Position = lastPosition;
        image.Write(descriptors, BlockSize + size, size);

        var groups = descriptors.Length / size;
        using (var fs = new ExtFileSystem(image))
        {
            Assert.Equal(groups * (groups + 1L) / 2 * BlockSize, fs.AvailableSpace);
        }

        image.Position = lastPosition + size - 1;
        image.WriteByte((byte)(descriptors[^1] ^ 1));
        AssertRejected(image, groups - 1);
        image.Position = lastPosition;
        image.Write(descriptors, BlockSize, size);
        AssertRejected(image, groups - 1);
        image.Position = lastPosition;
        image.Write(descriptors, BlockSize + size, size);
        using var reopened = new ExtFileSystem(image);
        Assert.Equal(blocks, reopened.TotalClusters);
    }

    [Theory]
    [InlineData(32, GdtChecksum, false, 0u)]
    [InlineData(64, GdtChecksum, false, 0u)]
    [InlineData(1024, GdtChecksum, false, 0u)]
    [InlineData(32, MetadataChecksum, false, 0x12345678u)]
    [InlineData(64, MetadataChecksum, true, 0u)]
    [InlineData(1024, MetadataChecksum, true, 0x12345678u)]
    [InlineData(64, GdtChecksum | MetadataChecksum, true, 0x12345678u)]
    [InlineData(32, 0, false, 0u)]
    public void ReadsAllDescriptorsAcrossTableBlocks(int size, int features, bool explicitSeed, uint seed)
    {
        var (header, descriptors, blocks) = CreateTable(size, features, explicitSeed, seed);
        using var image = CreateImage(header, descriptors, blocks);
        using var fs = new ExtFileSystem(image);
        Assert.Equal(blocks, fs.TotalClusters);
        var groups = descriptors.Length / size;
        Assert.Equal(groups * (groups + 1L) / 2 * BlockSize, fs.AvailableSpace);
    }

    [Theory]
    [InlineData(32, GdtChecksum, 18)]
    [InlineData(64, GdtChecksum, 63)]
    [InlineData(1024, GdtChecksum, 1023)]
    [InlineData(32, MetadataChecksum, 30)]
    [InlineData(64, MetadataChecksum, 63)]
    [InlineData(1024, MetadataChecksum, 1023)]
    [InlineData(64, GdtChecksum | MetadataChecksum, 18)]
    public void RejectsChecksumMismatchInLaterTableBlock(int size, int features, int byteOffset)
    {
        var (header, descriptors, blocks) = CreateTable(size, features, false, 0);
        var group = descriptors.Length / size - 1;
        descriptors[group * size + byteOffset] ^= 1;
        using var image = CreateImage(header, descriptors, blocks);
        AssertRejected(image, group);
        Assert.Equal(TableOffset + ((long)group * size / BlockSize + 1) * BlockSize, image.Position);

        // A corrected descriptor can be reopened independently.
        descriptors[group * size + byteOffset] ^= 1;
        image.Position = TableOffset;
        image.Write(descriptors, 0, descriptors.Length);
        using var reopened = new ExtFileSystem(image);
        Assert.Equal(blocks, reopened.TotalClusters);
    }

    [Theory]
    [InlineData(32, GdtChecksum)]
    [InlineData(64, MetadataChecksum)]
    [InlineData(1024, MetadataChecksum)]
    public void RejectsDescriptorsSwappedBetweenGroups(int size, int features)
    {
        var (header, descriptors, blocks) = CreateTable(size, features, false, 0);
        var first = descriptors.AsSpan(0, size).ToArray();
        descriptors.AsSpan(size, size).CopyTo(descriptors);
        first.AsSpan().CopyTo(descriptors.AsSpan(size, size));
        using var image = CreateImage(header, descriptors, blocks);
        AssertRejected(image, 0);

        DiscUtils.Ext.Formats.Register();
        var detected = FileSystemManager.DetectFileSystems(image).Single(info => info.Name == "ext");
        Assert.Equal("Invalid ext group descriptor checksum for group 0",
            Assert.Throws<IOException>(() => detected.Open(image)).Message);
    }

    [Theory]
    [InlineData(GdtChecksum)]
    [InlineData(MetadataChecksum)]
    public void ValidatesChecksumBeforeConsumingInodeTableAddress(int features)
    {
        var (header, descriptors, blocks) = CreateTable(64, features, false, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptors.AsSpan(8), 0);
        using var image = CreateImage(header, descriptors, blocks);
        AssertRejected(image, 0);
        Assert.Equal(TableOffset + BlockSize, image.Position);
    }

    [Theory]
    [InlineData(32, GdtChecksum)]
    [InlineData(64, MetadataChecksum)]
    [InlineData(512, MetadataChecksum)]
    public void LaterDescriptorChecksumPrecedesTableOverlap(int size, int features)
    {
        var (header, descriptors, blocks) = CreateTable(size, features, false, 0);
        var second = descriptors.AsSpan(size, size);
        descriptors.AsSpan(8, 4).CopyTo(second[8..]);
        second[18] |= 1; // INODE_UNINIT still reserves a complete table.
        var uuid = header.AsSpan(104, 16);
        if (features == MetadataChecksum)
        {
            UpdateMetadataChecksum(second, 1, SuperBlockChecksumTest.ReferenceCrc32C(uint.MaxValue, uuid));
        }
        else
        {
            UpdateLegacyChecksum(second, uuid, 1);
        }

        descriptors[^1] ^= 1;
        using var corrupt = CreateImage(header, descriptors, blocks);
        AssertRejected(corrupt, (descriptors.Length / size) - 1);
        descriptors[^1] ^= 1;
        using var image = CreateImage(header, descriptors, blocks);
        Assert.Equal("Overlapping ext inode tables for groups 0 and 1",
            Assert.Throws<IOException>(() => new ExtFileSystem(image)).Message);
        Assert.Equal(TableOffset + (2 * BlockSize), image.Position);
    }

    [Theory]
    [InlineData(0u, 24)]
    [InlineData(7u, 28)]
    public void BigallocTablesMayShareAClusterButNotABlock(uint cached, int overhead)
    {
        var image = AllocationBitmapTest.Image(64, GdtChecksum, false, 0, uninitializedGroup: 1, bigalloc: true);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(BlockSize + 0x248), cached);
        var second = image.AsSpan(TableOffset + 64, 64);
        var uuid = image.AsSpan(BlockSize + 104, 16);
        // Group zero uses 8 and 9. Both tables fit in cluster [8,12).
        BinaryPrimitives.WriteUInt32LittleEndian(second[8..], 10);
        UpdateLegacyChecksum(second, uuid, 1);
        using (var raw = new MemoryStream(image, writable: false))
        using (var fs = new ExtFileSystem(raw))
        {
            Assert.Equal((262 - overhead) * BlockSize, fs.Size);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(second[8..], 9);
        UpdateLegacyChecksum(second, uuid, 1);
        using var damaged = new MemoryStream(image, writable: false);
        Assert.Equal("Overlapping ext inode tables for groups 0 and 1",
            Assert.Throws<IOException>(() => new ExtFileSystem(damaged)).Message);
    }

    // Keep the synthetic root inode valid even when a test deliberately corrupts its descriptor.
    private static SparseMemoryStream CreateImage(byte[] header, byte[] descriptors, long blocks)
    {
        var image = SpaceAccountingTests.CreateImage(header, descriptors, BlockSize, blocks);
        if ((BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x64)) & MetadataChecksum) != 0)
        {
            var seed = (BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x60)) & 0x2000) != 0
                ? BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x270))
                : SuperBlockChecksumTest.ReferenceCrc32C(uint.MaxValue, header.AsSpan(0x68, 16));
            var root = new byte[128];
            BinaryPrimitives.WriteUInt16LittleEndian(root, 0x41ed);
            BinaryPrimitives.WriteUInt32LittleEndian(root.AsSpan(4), BlockSize);
            BinaryPrimitives.WriteUInt16LittleEndian(root.AsSpan(26), 2);
            InodeChecksumTest.UpdateChecksum(root, 2, seed);
            var descriptorBlocks = (descriptors.Length + BlockSize - 1) / BlockSize;
            image.Position = (descriptorBlocks + 4L) * BlockSize + root.Length;
            image.Write(root, 0, root.Length);
        }

        return image;
    }

    private static void AssertRejected(Stream image, int group)
    {
        var error = Assert.Throws<IOException>(() => new ExtFileSystem(image));
        Assert.Equal($"Invalid ext group descriptor checksum for group {group}", error.Message);
        Assert.True(image.CanRead);
    }

    private static (byte[] Header, byte[] Descriptors, long Blocks) CreateTable(int size, int features, bool explicitSeed, uint seed)
    {
        // Two additional groups ensure that the checksum uses the absolute group number,
        // including the first and last descriptors in the next table block.
        var groups = BlockSize / size + 2;
        var blocks = 1L + groups * BlocksPerGroup;
        var header = SpaceAccountingTests.Header(0, blocks, BlocksPerGroup, 16);
        "0123456789ABCDEF"u8.CopyTo(header.AsSpan(0x68, 16));
        var incompatible = (size > 32 ? 0x80u : 0u) | (explicitSeed ? 0x2000u : 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x60), incompatible);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x64), (uint)features | 1);
        // Without 64bit this field is ignored regardless of its contents.
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0xfe), (ushort)(size == 32 ? 1024 : size));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x270), seed);
        if ((features & MetadataChecksum) != 0)
        {
            header[0x175] = 1;
            SuperBlockChecksumTest.UpdateChecksum(header);
        }

        var descriptors = new byte[groups * size];
        var descriptorBlocks = (descriptors.Length + BlockSize - 1) / BlockSize;
        for (var group = 0; group < groups; group++)
        {
            var descriptor = descriptors.AsSpan(group * size, size);
            var first = (uint)(1 + group * BlocksPerGroup + descriptorBlocks + 1);
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor, first);
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor[4..], first + 1);
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor[8..], first + 2);
            BinaryPrimitives.WriteUInt16LittleEndian(descriptor[12..], (ushort)(group + 1));
            if (size > 32)
            {
                descriptor[^1] = 0x5a;
            }

            var uuid = header.AsSpan(0x68, 16);
            if ((features & MetadataChecksum) != 0)
            {
                var metadataSeed = explicitSeed ? seed : SuperBlockChecksumTest.ReferenceCrc32C(uint.MaxValue, uuid);
                UpdateMetadataChecksum(descriptor, (uint)group, metadataSeed);
            }
            else if ((features & GdtChecksum) != 0)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(descriptor[ChecksumOffset..], LegacyChecksum(uuid, (uint)group, descriptor));
            }
            else
            {
                BinaryPrimitives.WriteUInt16LittleEndian(descriptor[ChecksumOffset..], 0xffff);
            }
        }

        return (header, descriptors, blocks);
    }

    /// <summary>Independently recompute CRC32C over the group number and complete descriptor with a zeroed checksum.</summary>
    internal static void UpdateMetadataChecksum(Span<byte> descriptor, uint group, uint seed)
    {
        var input = new byte[sizeof(uint) + descriptor.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(input, group);
        descriptor.CopyTo(input.AsSpan(sizeof(uint)));
        input.AsSpan(sizeof(uint) + ChecksumOffset, sizeof(ushort)).Clear();
        var checksum = SuperBlockChecksumTest.ReferenceCrc32C(seed, input);
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor[ChecksumOffset..], unchecked((ushort)checksum));
    }

    /// <summary>Independently refresh a legacy group descriptor CRC after a test-only edit.</summary>
    internal static void UpdateLegacyChecksum(Span<byte> descriptor, ReadOnlySpan<byte> uuid, uint group)
        => BinaryPrimitives.WriteUInt16LittleEndian(descriptor[ChecksumOffset..], LegacyChecksum(uuid, group, descriptor));

    // Independent nibble-table implementation of the reflected CRC-16/IBM polynomial.
    private static ushort LegacyChecksum(ReadOnlySpan<byte> uuid, uint group, ReadOnlySpan<byte> descriptor)
    {
        var input = new byte[uuid.Length + sizeof(uint) + descriptor.Length - sizeof(ushort)];
        uuid.CopyTo(input);
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(uuid.Length), group);
        var offset = uuid.Length + sizeof(uint);
        descriptor[..ChecksumOffset].CopyTo(input.AsSpan(offset));
        descriptor[(ChecksumOffset + sizeof(ushort))..].CopyTo(input.AsSpan(offset + ChecksumOffset));
        ushort[] table = [0x0000, 0xcc01, 0xd801, 0x1400, 0xf001, 0x3c00, 0x2800, 0xe401,
            0xa001, 0x6c00, 0x7800, 0xb401, 0x5000, 0x9c01, 0x8801, 0x4400];
        var crc = (uint)ushort.MaxValue;
        foreach (var value in input)
        {
            crc ^= value;
            crc = (crc >> 4) ^ table[(int)(crc & 0xf)];
            crc = (crc >> 4) ^ table[(int)(crc & 0xf)];
        }

        return (ushort)crc;
    }
}