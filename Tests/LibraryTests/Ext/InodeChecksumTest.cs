using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.Ext;

namespace LibraryTests.Ext;

public class InodeChecksumTest
{
    private const int Block = 1024;
    private const int TableBlock = 4;
    private const uint FileNumber = 11;
    private const uint OtherNumber = 12;

    [Theory]
    [InlineData(128, 0, false, 0u)]
    [InlineData(256, 0, false, 0x12345678u)]
    [InlineData(256, 4, true, 0u)]
    [InlineData(256, 32, true, 0x12345678u)]
    [InlineData(512, 128, false, 0u)]
    [InlineData(1024, 4, true, 0x89abcdefu)]
    [InlineData(2048, 32, true, 0x12345678u)]
    [InlineData(32768, 32, false, 0u)]
    public void ReadsValidInodesAndHardLinks(int size, int extraSize, bool explicitSeed, uint seed)
    {
        var image = CreateImage(size, extraSize, explicitSeed, seed);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        CheckNames(fs);
        Assert.True(fs.FileExists("file"));
        Assert.Equal((long)FileNumber, fs.GetUnixFileInfo("file").Inode);
        Assert.Equal((long)FileNumber, fs.GetUnixFileInfo("alias").Inode);
        Assert.Equal(2, fs.GetUnixFileInfo("alias").LinkCount);
        var original = fs.GetFileInfoNoFollow("file");
        original.UnixInfo.UserId = -1;
        var alias = fs.GetRawFileInfoNoFollow(["alias"u8.ToArray()]);
        Assert.Equal(original.RawUserId, alias.RawUserId);
        Assert.Equal(original.BirthTimeUtc, alias.BirthTimeUtc);
        Assert.Equal(original.ChangeTimeUtc, alias.ChangeTimeUtc);
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("file"));
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("alias"));
        Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("other"));
    }

    [Theory]
    [InlineData(128, 0, 124)] // Low checksum
    [InlineData(256, 4, 130)] // High checksum
    [InlineData(256, 0, 130)] // Undeclared high field participates as data
    [InlineData(256, 32, 255)] // Bytes beyond declared fields
    [InlineData(512, 128, 511)]
    [InlineData(1024, 4, 1023)]
    [InlineData(2048, 32, 2047)]
    [InlineData(32768, 32, 32767)]
    [InlineData(256, 4, 100)] // Generation
    [InlineData(256, 4, 0)] // Mode
    public void BadInodeRefusesTypeAndMetadataWithoutBlockingNameListing(int size, int extraSize, int field)
    {
        var image = CreateImage(size, extraSize, false, 0);
        var offset = Offset(FileNumber, size) + field;
        image[offset] ^= 1;
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        CheckNames(fs);
        AssertChecksumError(() => fs.FileExists("file"), FileNumber);
        AssertChecksumError(() => fs.GetUnixFileInfo("alias"), FileNumber);
        AssertChecksumError(() => fs.GetFileInfoNoFollow("alias"), FileNumber);
        Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("other"));
        AssertChecksumError(() => fs.GetFileLength("file"), FileNumber);

        // A failed lazy classification is not cached, so a corrected input is retryable.
        image[offset] ^= 1;
        Assert.True(fs.FileExists("file"));
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("file"));
    }

    [Fact]
    public void FullInodeLoadChecksChecksumEvenAfterSuccessfulTypeLookup()
    {
        const int size = 256;
        var image = CreateImage(size, 32, false, 0);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("file"));
        image[Offset(FileNumber, size) + 124] ^= 1;
        AssertChecksumError(() => fs.GetFileLength("file"), FileNumber);
        Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("other"));
        image[Offset(FileNumber, size) + 124] ^= 1;
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("file"));
    }

    [Fact]
    public void ChecksumsBindInodesToTheirNumericIdentity()
    {
        const int size = 256;
        var image = CreateImage(size, 32, true, 0x12345678);
        image.AsSpan(Offset(FileNumber, size), size).CopyTo(image.AsSpan(Offset(OtherNumber, size), size));
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        CheckNames(fs);
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("alias"));
        AssertChecksumError(() => fs.FileExists("other"), OtherNumber);
    }

    [Theory]
    [InlineData(256, 2)]
    [InlineData(256, 132)]
    [InlineData(2048, 2)]
    [InlineData(2048, 1924)]
    public void InvalidExtraSizeRejectsLazyClassification(int size, int extraSize)
    {
        var image = CreateImage(size, 32, false, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(Offset(FileNumber, size) + 128), (ushort)extraSize);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        CheckNames(fs);
        Assert.Equal("Invalid ext inode extra size", Assert.Throws<IOException>(() => fs.FileExists("file")).Message);
        Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("other"));
    }

    [Fact]
    public void InvalidRootChecksumRejectsDirectAndDetectedOpen()
    {
        const int size = 256;
        var image = CreateImage(size, 32, false, 0);
        image[Offset(2, size) + 130] ^= 1;
        using var raw = new MemoryStream(image, writable: false);
        AssertChecksumError(() => new ExtFileSystem(raw), 2);
        Assert.True(raw.CanRead);
        DiscUtils.Ext.Formats.Register();
        using var other = new MemoryStream(image, writable: false);
        var detected = FileSystemManager.DetectFileSystems(other).Single(info => info.Name == "ext");
        AssertChecksumError(() => detected.Open(other), 2);
    }

    [Theory]
    [InlineData(false, 0u)]
    [InlineData(true, 1u)]
    public void ChecksumFieldsOutsideLinuxMetadataChecksumPolicyAreIgnored(bool metadataChecksum, uint creatorOs)
    {
        const int size = 256;
        var image = CreateImage(size, 32, false, 0, metadataChecksum, creatorOs);
        image[Offset(FileNumber, size) + 124] ^= 1;
        image[Offset(FileNumber, size) + 130] ^= 1;
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("file"));
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("file"));
    }

    [Fact]
    public void ChecksummedTypeLookupDoesNotParseExtentTree()
    {
        const int size = 256;
        var image = CreateImage(size, 32, true, 0x12345678);
        var inode = image.AsSpan(Offset(FileNumber, size), size);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[32..], 0x80000); // Extents; invalid root contents.
        UpdateChecksum(inode, FileNumber, 0x12345678);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        CheckNames(fs);
        Assert.True(fs.FileExists("file"));
        Assert.Throws<IOException>(() => fs.GetFileLength("file"));
        Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("other"));
    }

    [Theory]
    [InlineData(1024, true, 0u, 1024)]
    [InlineData(2048, true, 0u, 2048)]
    [InlineData(32768, true, 0u, 32768)]
    [InlineData(32768, false, 0u, 36)]
    [InlineData(32768, true, 1u, 36)]
    public void FragmentedInodeReadsKeepTypeAndFullRetriesIndependent(int size, bool checksum, uint creator, int prefix)
    {
        var image = CreateImage(size, 32, checksum, 0x12345678, checksum, creator);
        var start = Offset(FileNumber, size);
        using var raw = new IndirectFileReadTest.LimitedImage(image) { Maximum = 31 };
        using var fs = new ExtFileSystem(raw);
        CheckNames(fs);

        raw.StopAt = start + 31;
        Assert.Throws<EndOfStreamException>(() => fs.FileExists("alias"));
        raw.StopAt = long.MaxValue;
        Assert.True(fs.FileExists("alias"));
        Assert.Equal(start + prefix, raw.Position);

        // A successful type read survives a failed full read, without caching a partial inode.
        raw.StopAt = start + 31;
        raw.Seeks = 0;
        Assert.True(fs.FileExists("alias"));
        Assert.Equal(0, raw.Seeks);
        Assert.Throws<EndOfStreamException>(() => fs.GetUnixFileInfo("alias"));
        Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("other"));
        raw.StopAt = long.MaxValue;
        Assert.Equal((long)FileNumber, fs.GetUnixFileInfo("alias").Inode);
        Assert.Equal(start + size, raw.Position);
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("file"));
    }

    [Fact]
    public async Task InlineBytesAndCapturedValuesOutliveLargeInodeReads()
    {
        const int size = 2048;
        const uint seed = 0x12345678;
        var image = CreateImage(size, 32, true, seed);
        var inode = image.AsSpan(Offset(FileNumber, size), size);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[4..], 64);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[28..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[32..], 0x10000000);
        inode.Slice(40, 60).Fill(0x61);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[160..], 0xea020000);
        InodeAttributeTest.Entry(inode[164..], 7, "data"u8, size - 164 - 8, 4);
        InodeAttributeTest.Entry(inode[184..], 1, "key"u8, size - 164 - 4, 4);
        "tailattr"u8.CopyTo(inode[^8..]);
        UpdateChecksum(inode, FileNumber, seed);

        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenRawFile(["alias"u8.ToArray()]);
        var entry = fs.GetExtendedAttributeNamesNoFollow("file").Single(item => item.NameIndex == 1);
        Assert.Empty(fs.GetExtendedAttributeNamesNoFollow("other"));
        Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("other"));
        Assert.Equal("attr"u8.ToArray(), fs.GetExtendedAttribute(entry));
        var bytes = new byte[64];
        Assert.Equal(bytes.Length, await file.ReadAsync(bytes, 0, bytes.Length));
        Assert.Equal(Enumerable.Repeat((byte)0x61, 60).Concat("tail"u8.ToArray()), bytes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LargeInodeFailureLeavesTypeAndSiblingUsable(bool badAttribute)
    {
        const int size = 2048;
        const uint seed = 0x12345678;
        var image = CreateImage(size, 32, true, seed);
        var inode = image.AsSpan(Offset(FileNumber, size), size);
        var original = inode.ToArray();
        if (badAttribute)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(inode[160..], 0xea020000);
            InodeAttributeTest.Entry(inode[164..], 1, "key"u8, size - 164 - 4, 8);
        }
        else
        {
            // A numerically valid direct block overlaps the inode table.
            BinaryPrimitives.WriteUInt32LittleEndian(inode[40..], TableBlock);
        }

        UpdateChecksum(inode, FileNumber, seed);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("file"));
        var error = Assert.Throws<IOException>(() => fs.GetExtendedAttributeNamesNoFollow("file"));
        Assert.Contains(badAttribute ? "invalid value range" : "overlaps reserved metadata", error.Message);
        Assert.Throws<IOException>(() => fs.GetUnixFileInfo("alias"));
        Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("other"));

        original.CopyTo(inode);
        Assert.Empty(fs.GetExtendedAttributeNamesNoFollow("alias"));
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("file"));
    }

    [Fact]
    public void FastLinkSurvivesLargeTargetInodeRead()
    {
        const int size = 2048;
        const uint seed = 0x12345678;
        var image = CreateImage(size, 32, true, seed);
        var inode = image.AsSpan(Offset(FileNumber, size), size);
        BinaryPrimitives.WriteUInt16LittleEndian(inode, 0xa1ff);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[4..], 5);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[28..], 0);
        "other"u8.CopyTo(inode[40..]);
        UpdateChecksum(inode, FileNumber, seed);

        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal("other", fs.ReadLink("file"));
        Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("alias"));
        Assert.Equal("other"u8.ToArray(), fs.ReadRawLink(["file"u8.ToArray()]));
    }

    private static void CheckNames(DiscFileSystem fs)
    {
        Assert.Equal(new[] { "alias", "file", "other" },
            fs.GetFileSystemEntries("").Select(Path.GetFileName).OrderBy(name => name, StringComparer.Ordinal));
        Assert.Single(fs.GetFileSystemEntries("", "file"));
    }

    private static void AssertChecksumError(Func<object> action, uint number)
        => Assert.Equal($"Invalid ext inode checksum for inode {number}", Assert.Throws<IOException>(() => action()).Message);

    private static int Offset(uint number, int size)
        => (TableBlock * Math.Max(Block, size)) + (((int)number - 1) * size);

    internal static byte[] CreateImage(int size, int extraSize, bool explicitSeed, uint seed,
        bool metadataChecksum = true, uint creatorOs = 0)
    {
        // Keep the table in blocks 4 through 19 even with one inode per block.
        var blockSize = Math.Max(Block, size);
        var image = new byte[32 * blockSize];
        var header = SpaceAccountingTests.Header(DiscUtils.Streams.MathUtilities.Log2(blockSize / Block), 32, 8192, 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(88), (ushort)size);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(72), creatorOs);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(96), explicitSeed ? 0x2002u : 2u);
        "0123456789ABCDEF"u8.CopyTo(header.AsSpan(104, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x270), seed);
        var effectiveSeed = explicitSeed ? seed : SuperBlockChecksumTest.ReferenceCrc32C(uint.MaxValue, header.AsSpan(104, 16));
        var descriptor = image.AsSpan(Math.Max(2 * Block, blockSize), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor, 3);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor[4..], 20);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor[8..], TableBlock);
        if (metadataChecksum)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(100), 0x400);
            header[0x175] = 1;
            SuperBlockChecksumTest.UpdateChecksum(header);
            GroupDescriptorChecksumTest.UpdateMetadataChecksum(descriptor, 0, effectiveSeed);
        }

        header.AsSpan().CopyTo(image.AsSpan(Block));
        MakeInode(2, 0x41ed, 24, (uint)blockSize, 2);
        MakeInode(FileNumber, 0x81a4, 25, 1, 2);
        MakeInode(OtherNumber, 0x81a4, 26, 1, 1);
        var directory = image.AsSpan(24 * blockSize, blockSize);
        WriteEntry(directory, FileNumber, 12, "file"u8);
        WriteEntry(directory[12..], FileNumber, 16, "alias"u8);
        WriteEntry(directory[28..], OtherNumber, (ushort)(blockSize - 28 - (metadataChecksum ? 12 : 0)), "other"u8);
        if (metadataChecksum)
        {
            DirectoryChecksumTest.Protect(directory, effectiveSeed, 2, 0x12340002);
        }

        image[25 * blockSize] = 0x11;
        image[26 * blockSize] = 0x22;
        return image;

        void MakeInode(uint number, ushort mode, uint dataBlock, uint length, ushort links)
        {
            var inode = image.AsSpan(Offset(number, size), size);
            BinaryPrimitives.WriteUInt16LittleEndian(inode, mode);
            BinaryPrimitives.WriteUInt32LittleEndian(inode[4..], length);
            BinaryPrimitives.WriteUInt16LittleEndian(inode[26..], links);
            BinaryPrimitives.WriteUInt32LittleEndian(inode[28..], (uint)(blockSize / 512));
            BinaryPrimitives.WriteUInt32LittleEndian(inode[40..], dataBlock);
            BinaryPrimitives.WriteUInt32LittleEndian(inode[100..], 0x12340000u + number);
            if (size > 128)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(inode[128..], (ushort)extraSize);
                BinaryPrimitives.WriteUInt16LittleEndian(inode[130..], 0xa5a5);
            }

            inode[^1] = 0x5a;
            if (metadataChecksum && creatorOs == 0)
            {
                UpdateChecksum(inode, number, effectiveSeed);
            }
        }
    }

    private static void WriteEntry(Span<byte> entry, uint number, ushort length, ReadOnlySpan<byte> name)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(entry, number);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[4..], length);
        entry[6] = (byte)name.Length;
        entry[7] = 1;
        name.CopyTo(entry[8..]);
    }

    /// <summary>Independently refreshes a test inode checksum using the complete record and its numeric identity.</summary>
    internal static void UpdateChecksum(Span<byte> inode, uint number, uint metadataSeed)
    {
        var input = new byte[inode.Length + 8];
        BinaryPrimitives.WriteUInt32LittleEndian(input, number);
        inode.Slice(100, 4).CopyTo(input.AsSpan(4));
        inode.CopyTo(input.AsSpan(8));
        input.AsSpan(8 + 124, 2).Clear();
        var hasHigh = inode.Length > 128 && BinaryPrimitives.ReadUInt16LittleEndian(inode[128..]) >= 4;
        if (hasHigh)
        {
            input.AsSpan(8 + 130, 2).Clear();
        }

        var checksum = SuperBlockChecksumTest.ReferenceCrc32C(metadataSeed, input);
        BinaryPrimitives.WriteUInt16LittleEndian(inode[124..], unchecked((ushort)checksum));
        if (hasHigh)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(inode[130..], (ushort)(checksum >> 16));
        }
    }
}