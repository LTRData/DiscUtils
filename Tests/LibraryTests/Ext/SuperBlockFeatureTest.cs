using DiscUtils;
using DiscUtils.Ext;
using DiscUtils.Streams;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;

namespace LibraryTests.Ext;

public class SuperBlockFeatureTest
{
    private const int SuperBlock = 1024;
    private const int Compatible = SuperBlock + 0x5C;
    private const int Incompatible = SuperBlock + 0x60;
    private const int ReadOnlyCompatible = SuperBlock + 0x64;

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(255)]
    public void FlexExponentRequiresAnActiveFeature(int exponent)
    {
        foreach (var checksummed in new[] { false, true })
        {
            var image = InodeChecksumTest.CreateImage(256, 32, false, 0, checksummed);
            var header = image.AsSpan(SuperBlock, 1024);
            header[372] = (byte)exponent;
            if (checksummed)
            {
                SuperBlockChecksumTest.UpdateChecksum(header);
            }

            AssertFileReadable(image);
            header[97] |= 2;
            if (checksummed)
            {
                SuperBlockChecksumTest.UpdateChecksum(header);
            }

            if (exponent >= 32)
            {
                using var raw = new MemoryStream(image, writable: false);
                Assert.Equal("Invalid ext flex group exponent", Assert.Throws<IOException>(() => new ExtFileSystem(raw)).Message);
                Assert.Equal(SuperBlock + 1024, raw.Position);
                header[372] = 4;
                if (checksummed)
                {
                    SuperBlockChecksumTest.UpdateChecksum(header);
                }
            }

            AssertFileReadable(image);
        }
    }

    [Fact]
    public void UnsupportedBitsPrecedeFlexValidationAfterChecksum()
    {
        const uint supported = 0x2e7d6;
        var image = InodeChecksumTest.CreateImage(256, 32, false, 0);
        var header = image.AsSpan(SuperBlock, 1024);
        header[372] = 32;
        using var raw = new MemoryStream(image, writable: false);
        Assert.Equal("Invalid ext superblock checksum", Assert.Throws<IOException>(() => new ExtFileSystem(raw)).Message);
        for (var bit = 1u; bit != 0; bit <<= 1)
        {
            if ((bit & supported) != 0)
            {
                continue;
            }

            BinaryPrimitives.WriteUInt32LittleEndian(header[96..], 0x202u | bit);
            SuperBlockChecksumTest.UpdateChecksum(header);
            var error = Assert.Throws<IOException>(() => new ExtFileSystem(raw));
            Assert.StartsWith("Incompatible ext features present: ", error.Message);
            Assert.Equal(SuperBlock + 1024, raw.Position);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(256)]
    [InlineData(65535)]
    public void CasefoldEncodingRequiresAnActiveFeatureAndValidChecksum(int encoding)
    {
        var image = LoadImage();
        var header = image.AsSpan(SuperBlock, 1024);
        BinaryPrimitives.WriteUInt16LittleEndian(header[0x27c..], (ushort)encoding);
        SuperBlockChecksumTest.UpdateChecksum(header);
        using var raw = new MemoryStream(image, writable: false);
        using (var ordinary = new ExtFileSystem(raw))
        {
            Assert.True(ordinary.FileExists("bar/blah.txt"));
        }

        header[98] |= 2;
        Assert.Equal("Invalid ext superblock checksum", Assert.Throws<IOException>(() => new ExtFileSystem(raw)).Message);
        SuperBlockChecksumTest.UpdateChecksum(header);
        var error = Assert.Throws<IOException>(() => new ExtFileSystem(raw));
        Assert.Equal("Invalid ext casefold encoding", error.Message);
        Assert.Equal(SuperBlock + 1024, raw.Position);
        using var reopened = new MemoryStream(image, writable: false);
        var info = Detect(reopened);
        Assert.Equal(error.Message, Assert.Throws<IOException>(() => info.Open(reopened)).Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(0x8000)]
    public void CasefoldAdmissionPreservesRawNamesAndListingFilters(int flags)
    {
        byte[] malformed = [65, 128];
        var image = RawNameTest.Image("Straße"u8.ToArray(), malformed);
        var header = image.AsSpan(SuperBlock, 1024);
        header[98] |= 2;
        header[0x27c] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(header[0x27e..], (ushort)flags);
        image[(4 * SuperBlock) + 128 + 35] |= 0x40; // Root inode's CASEFOLD flag.
        var original = (byte[])image.Clone();
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("STRASSE"));
        Assert.Equal(11, fs.GetUnixFileInfo("strasse").Inode);
        Assert.Empty(fs.GetFiles("", "STRASSE"));
        Assert.Empty(fs.GetFiles("", "STR*"));
        Assert.Equal("Straße", Path.GetFileName(Assert.Single(fs.GetFiles("", "Str*"))));
        Assert.Throws<FileNotFoundException>(() => fs.GetRawFileInfo(["STRASSE"u8.ToArray()]));
        Assert.Equal(11, fs.GetRawFileInfo(["Straße"u8.ToArray()]).UnixInfo.Inode);
        Assert.Equal(malformed, fs.GetRawDirectoryEntries([]).Last().GetNameBytes());
        if ((flags & 1) != 0)
        {
            Assert.Throws<ArgumentException>(() => fs.GetRawFileInfo([malformed]));
            Assert.Throws<IOException>(() => fs.GetFileInfoNoFollow("A\ufffd"));
        }
        else
        {
            Assert.Equal(12, fs.GetRawFileInfo([malformed]).UnixInfo.Inode);
        }

        using var reopened = new MemoryStream(image, writable: false);
        using var detected = Detect(reopened).Open(reopened);
        Assert.False(detected.CanWrite);
        Assert.Equal(new byte[] { 11, 0xff }, detected.ReadAllBytes("STRASSE"));
        Assert.Equal(original, image);
    }

    [Fact]
    public void CasefoldIsLocalToTheMarkedInlineDirectory()
    {
        var image = InlineDirectoryTest.Image();
        image[SuperBlock + 0x27c] = 1;
        SetBits(image, Incompatible, 0x20000);
        var inode = image.AsSpan((4 * SuperBlock) + (10 * 256), 256);
        inode[35] |= 0x40;
        InodeChecksumTest.UpdateChecksum(inode, 11, 0x12345678);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.False(fs.DirectoryExists("FILE"));
        Assert.Equal(12, fs.GetUnixFileInfo("file/C").Inode);
        Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("alias/A"));
        Assert.Throws<FileNotFoundException>(() => fs.GetRawFileInfo(["alias"u8.ToArray(), "A"u8.ToArray()]));
        Assert.Equal(new[] { "a", "b", "c" }, fs.GetFileSystemEntries("alias").Select(Path.GetFileName));
    }

    [Fact]
    public void StoredStateAndOptionsDoNotOverrideReadOnlyAccess()
    {
        var image = InodeChecksumTest.CreateImage(256, 32, false, 0);
        var header = image.AsSpan(SuperBlock, 1024);
        // Unknown compatible, read-only-compatible and default option bits,
        // NEEDS_RECOVERY and the native panic-on-error policy.
        header[95] |= 0x80;
        header[103] |= 0x80;
        header[259] |= 0x80;
        header[96] |= 4;
        header[60] = 3;
        header.Slice(512, 64).Fill(0x61);
        header[575] = 0;
        foreach (var state in new byte[] { 0, 1, 2, 3, 5, 9, 0x22, 0x23 })
        {
            header[58] = state;
            SuperBlockChecksumTest.UpdateChecksum(header);
            AssertFileReadable(image);
        }

        "noblock_validity\0"u8.CopyTo(header[512..]);
        SuperBlockChecksumTest.UpdateChecksum(header);
        AssertFileReadable(image);
    }

    [Fact]
    public void AllThreeFeatureWordsRetainTheirHighBits()
    {
        // The public read-only API ignores unknown compatible and read-only-compatible
        // flags. Inspect the decoded fields to distinguish preservation from truncation.
        var image = LoadImage();
        SetBits(image, Compatible, 0x80010000);
        SetBits(image, Incompatible, 0x40020000);
        SetBits(image, ReadOnlyCompatible, 0x20040000);
        var type = typeof(ExtFileSystem).Assembly.GetType("DiscUtils.Ext.SuperBlock");
        Assert.NotNull(type);
        var header = Assert.IsAssignableFrom<IByteArraySerializable>(Activator.CreateInstance(type));
        Assert.Equal(1024, header.ReadFrom(image.AsSpan(SuperBlock, 1024)));

        CheckWord("CompatibleFeatures", Compatible);
        CheckWord("IncompatibleFeatures", Incompatible);
        CheckWord("ReadOnlyCompatibleFeatures", ReadOnlyCompatible);

        void CheckWord(string name, int offset)
        {
            var field = type.GetField(name);
            Assert.NotNull(field);
            var expected = BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(offset));
            Assert.Equal(expected, Convert.ToUInt32(field.GetValue(header)));
        }
    }

    [Theory]
    [InlineData(0x00018000u, "Encrypt")]
    [InlineData(0x00010000u, "Encrypt")]
    [InlineData(0x00030000u, "Encrypt")]
    [InlineData(0x80020000u, "2147483648")]
    [InlineData(0x80000000u, "2147483648")]
    [InlineData(0xC0000001u, "3221225473")] // Unknown high bits and unsupported compression
    [InlineData(0x00000001u, "Compression")]
    public void UnsupportedBitsRejectOpenBeforeGroupReads(uint bits, string unsupported)
    {
        var image = LoadImage();
        SetBits(image, Incompatible, bits);
        var original = (byte[])image.Clone();
        using var raw = new MemoryStream(image, writable: false);
        var error = Assert.Throws<IOException>(() => new ExtFileSystem(raw));
        Assert.Equal($"Incompatible ext features present: {unsupported}", error.Message);
        Assert.Equal(SuperBlock + 1024, raw.Position);
        Assert.True(raw.CanRead);
        Assert.Throws<IOException>(() => new ExtFileSystem(raw));

        // Detection identifies the format by magic. Opening via the factory must
        // enforce the same feature policy as the direct constructor.
        using var reopened = new MemoryStream(image, writable: false);
        var info = Detect(reopened);
        Assert.Equal(error.Message, Assert.Throws<IOException>(() => info.Open(reopened)).Message);
        Assert.Equal(original, image);
    }

    [Theory]
    [InlineData(0u, 0u)]
    [InlineData(0x80030000u, 0u)]
    [InlineData(0u, 0x80030000u)]
    [InlineData(0xC0030000u, 0xC0030000u)]
    public void OtherFeatureWordsAllowReadOnlyAccess(uint compatible, uint readOnly)
    {
        var image = LoadImage();
        SetBits(image, Compatible, compatible);
        SetBits(image, ReadOnlyCompatible, readOnly);
        var original = (byte[])image.Clone();
        using var raw = new MemoryStream(image, writable: false);
        using var fs = Detect(raw).Open(raw);
        Assert.False(fs.CanWrite);
        Assert.Equal("hello world\n"u8.ToArray(), fs.ReadAllBytes(Path.Combine("bar", "blah.txt")));
        Assert.Equal(original, image);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("ordinary", "ordinary")]
    [InlineData("1234567890ABCDEF", "1234567890ABCDEF")]
    [InlineData("caf\u00c3\u00a9", "caf\u00e9")]
    [InlineData("caf\u00e9", "caf\u00e9")]
    [InlineData("caf\u00c3\u00a9\0\u00ff", "caf\u00e9")]
    [InlineData("\0\u00ff", "")]
    [InlineData("caf\u00c3\u00a9\u00ff", "caf\u00c3\u00a9\u00ff")]
    [InlineData("12345678901234\u00c3\u00a9", "12345678901234\u00e9")]
    [InlineData("123456789012345\u00c3", "123456789012345\u00c3")]
    [InlineData("  label  ", "  label  ")]
    [InlineData("\u00ef\u00bb\u00bfname", "\ufeffname")]
    public void VolumeLabelUsesBoundedUtf8WithLatin1Fallback(string bytes, string expected)
    {
        var image = ImageWithLabel(bytes);
        var original = (byte[])image.Clone();
        using (var raw = new MemoryStream(image, writable: false))
        using (var fs = new ExtFileSystem(raw))
        {
            Assert.Equal(expected, fs.VolumeLabel);
            Assert.Equal("hello world\n"u8.ToArray(), fs.ReadAllBytes(Path.Combine("bar", "blah.txt")));
            Assert.Equal(expected, fs.VolumeLabel);
        }

        using var reopened = new MemoryStream(image, writable: false);
        using var detected = Detect(reopened).Open(reopened);
        Assert.Equal(expected, detected.VolumeLabel);
        Assert.Equal(original, image);
    }

    [Theory]
    [InlineData(28591, "caf\u00c3\u00a9", "caf\u00c3\u00a9")]
    [InlineData(65001, "caf\u00c3\u00a9", "caf\u00e9")]
    [InlineData(65001, "caf\u00e9", "caf\ufffd")]
    [InlineData(20127, "caf\u00e9", "caf?")]
    public void ExplicitEncodingTakesPrecedence(int codePage, string bytes, string expected)
    {
        var image = ImageWithLabel(bytes);
        var parameters = new FileSystemParameters { FileNameEncoding = Encoding.GetEncoding(codePage) };
        using (var raw = new MemoryStream(image, writable: false))
        using (var fs = new ExtFileSystem(raw, parameters))
        {
            Assert.Equal(expected, fs.VolumeLabel);
        }

        using var reopened = new MemoryStream(image, writable: false);
        using var detected = Detect(reopened).Open(reopened, parameters);
        Assert.Equal(expected, detected.VolumeLabel);
    }

    [Fact]
    public void ExplicitStrictDecoderDoesNotPreventAccessToFiles()
    {
        var image = ImageWithLabel("caf\u00e9");
        var parameters = new FileSystemParameters { FileNameEncoding = new UTF8Encoding(false, true) };
        using var raw = new MemoryStream(image, writable: false);
        using var detected = Detect(raw).Open(raw, parameters);
        Assert.Throws<DecoderFallbackException>(() => detected.VolumeLabel);
        Assert.Equal("hello world\n"u8.ToArray(), detected.ReadAllBytes(Path.Combine("bar", "blah.txt")));
        Assert.Throws<DecoderFallbackException>(() => detected.VolumeLabel);
    }

    [Fact]
    public void DiscoveryNeedsTheWholeSuperblockAndCorrectMagic()
    {
        var image = InodeChecksumTest.CreateImage(256, 32, false, 0);
        DiscUtils.Ext.Formats.Register();
        using var truncated = new MemoryStream(image, 0, 2047, writable: false);
        Assert.DoesNotContain(FileSystemManager.DetectFileSystems(truncated), info => info.Name == "ext");
        Assert.Throws<EndOfStreamException>(() => new ExtFileSystem(truncated));

        // Wrong magic takes precedence over both the stale checksum and invalid first inode.
        image[SuperBlock + 56] = 0;
        image[SuperBlock + 84] = 0;
        using var raw = new MemoryStream(image, writable: false);
        Assert.DoesNotContain(FileSystemManager.DetectFileSystems(raw), info => info.Name == "ext");
        Assert.StartsWith("Invalid superblock magic", Assert.Throws<IOException>(() => new ExtFileSystem(raw)).Message);
        Assert.Equal(2048, raw.Position);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    [InlineData(2u)]
    [InlineData(5u)]
    [InlineData(10u)]
    [InlineData(0x80000000u)]
    [InlineData(uint.MaxValue)]
    public void InvalidFirstInodeRejectsBeforeGroupReads(uint first)
    {
        var image = InodeChecksumTest.CreateImage(256, 32, false, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(SuperBlock + 84), first);
        SuperBlockChecksumTest.UpdateChecksum(image.AsSpan(SuperBlock, 1024));
        CheckInvalidFirstInode(image);
    }

    [Theory]
    [InlineData(128, true, 65535, 65535, null)]
    [InlineData(256, false, 65535, 65535, null)]
    [InlineData(256, true, 0, 0, null)]
    [InlineData(256, true, 127, 128, null)]
    [InlineData(256, true, 128, 1, null)]
    [InlineData(256, true, 129, 128, "minimum")]
    [InlineData(256, true, 128, 129, "wanted")]
    [InlineData(256, true, 32, 132, "wanted")]
    [InlineData(512, true, 384, 383, null)]
    [InlineData(512, true, 385, 384, "minimum")]
    [InlineData(512, true, 384, 385, "wanted")]
    [InlineData(512, true, 65535, 0, "minimum")]
    [InlineData(512, true, 0, 65535, "wanted")]
    public void ExtraSizeBoundsRequireFeatureAndExtendedInodes(int size, bool feature, int minimum, int wanted, string? invalid)
    {
        var image = InodeChecksumTest.CreateImage(size, 0, false, 0);
        var header = image.AsSpan(SuperBlock, 1024);
        BinaryPrimitives.WriteUInt32LittleEndian(header[100..], feature ? 0x440u : 0x400u);
        BinaryPrimitives.WriteUInt16LittleEndian(header[348..], (ushort)minimum);
        BinaryPrimitives.WriteUInt16LittleEndian(header[350..], (ushort)wanted);
        SuperBlockChecksumTest.UpdateChecksum(header);
        if (invalid is not null)
        {
            SuperBlockChecksumTest.AssertRejected(image, $"Invalid ext {invalid} extra inode size");
            header.Slice(348, 4).Clear();
            SuperBlockChecksumTest.UpdateChecksum(header);
        }

        AssertFileReadable(image);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    [InlineData(5, true)]
    [InlineData(6, false)]
    [InlineData(6, true)]
    [InlineData(7, false)]
    [InlineData(7, true)]
    [InlineData(255, false)]
    [InlineData(255, true)]
    public void DefaultHashIsCheckedEvenWithoutDirectoryIndex(int version, bool indexed)
    {
        foreach (var checksum in new[] { false, true })
        {
            var image = InodeChecksumTest.CreateImage(256, 32, false, 0, checksum);
            var header = image.AsSpan(SuperBlock, 1024);
            header[92] = indexed ? (byte)0x20 : (byte)0;
            header[252] = (byte)version;
            SuperBlockChecksumTest.UpdateChecksum(header);
            if (version > 5)
            {
                SuperBlockChecksumTest.AssertRejected(image, "Invalid ext default hash version");
                header[252] = 1;
                SuperBlockChecksumTest.UpdateChecksum(header);
            }

            AssertFileReadable(image);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(63)]
    [InlineData(64)]
    public void StoredOptionsRequireOnlyABoundedTerminator(int terminator)
    {
        foreach (var checksum in new[] { false, true })
        {
            var image = InodeChecksumTest.CreateImage(256, 32, false, 0, checksum);
            var header = image.AsSpan(SuperBlock, 1024);
            header.Slice(0x100, 4).Fill(0xff);
            header.Slice(0x200, 64).Fill(0xff);
            header[0x200 + terminator] = 0;
            SuperBlockChecksumTest.UpdateChecksum(header);
            if (terminator == 64)
            {
                SuperBlockChecksumTest.AssertRejected(image, "Invalid ext stored mount options");
                header[0x23f] = 0;
                SuperBlockChecksumTest.UpdateChecksum(header);
            }

            AssertFileReadable(image);
        }
    }

    [Fact]
    public void ChecksumRevisionAndFeatureErrorsPrecedeStructuralChecks()
    {
        var image = InodeChecksumTest.CreateImage(256, 32, false, 0);
        var header = image.AsSpan(SuperBlock, 1024);
        header[84] = 0;
        header[76] = 0;
        header[99] = 0x80;
        SuperBlockChecksumTest.AssertRejected(image, "Invalid ext superblock checksum");
        SuperBlockChecksumTest.UpdateChecksum(header);
        SuperBlockChecksumTest.AssertRejected(image, "Incompatible ext features present: 2147483648");
        header[76] = 1;
        SuperBlockChecksumTest.UpdateChecksum(header);
        SuperBlockChecksumTest.AssertRejected(image, "Incompatible ext features present: 2147483648");
        header[99] = 0;
        SuperBlockChecksumTest.UpdateChecksum(header);
        CheckInvalidFirstInode(image);
    }

    [Fact]
    public void LaterRevisionAndUnknownTerminatedOptionsRemainReadable()
    {
        var image = InodeChecksumTest.CreateImage(256, 0, false, 0, creatorOs: 1);
        var header = image.AsSpan(SuperBlock, 1024);
        header[76] = 2;
        header[62] = 1;
        "unknown-option"u8.CopyTo(header[0x200..]);
        SuperBlockChecksumTest.UpdateChecksum(header);
        AssertFileReadable(image);
    }

    private static void CheckInvalidFirstInode(byte[] image)
    {
        SuperBlockChecksumTest.AssertRejected(image, "Invalid ext first inode");
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(SuperBlock + 84), 11);
        SuperBlockChecksumTest.UpdateChecksum(image.AsSpan(SuperBlock, 1024));
        AssertFileReadable(image);
    }

    private static void AssertFileReadable(byte[] image)
    {
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw, new FileSystemParameters { FileNameEncoding = new UTF8Encoding(false, true) });
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("file"));
    }

    private static byte[] ImageWithLabel(string bytes)
    {
        var image = LoadImage();
        var field = image.AsSpan(SuperBlock + 0x78, 16);
        field.Clear();
        Encoding.GetEncoding(28591).GetBytes(bytes).AsSpan().CopyTo(field);
        image[SuperBlock + 0x88] = 0xa9;
        SuperBlockChecksumTest.UpdateChecksum(image.AsSpan(SuperBlock, 1024));
        return image;
    }

    private static DiscUtils.FileSystemInfo Detect(Stream stream)
    {
        DiscUtils.Ext.Formats.Register();
        return FileSystemManager.DetectFileSystems(stream).Single(info => info.Name == "ext");
    }

    private static byte[] LoadImage()
    {
        using var source = Helpers.Helpers.LoadTestDataFileFromGZipFile("Ext", "data.ext4.dat.gz");
        using var copy = new MemoryStream();
        source.CopyTo(copy);
        return copy.ToArray();
    }

    // Retain the embedded filesystem's supported low bits in every control.
    private static void SetBits(byte[] image, int offset, uint bits)
    {
        var word = image.AsSpan(offset, sizeof(uint));
        BinaryPrimitives.WriteUInt32LittleEndian(word, BinaryPrimitives.ReadUInt32LittleEndian(word) | bits);
        SuperBlockChecksumTest.UpdateChecksum(image.AsSpan(SuperBlock, 1024));
    }
}