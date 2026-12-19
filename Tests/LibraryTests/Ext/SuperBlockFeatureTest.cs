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
    [InlineData(0x00010000u, "Encrypt")]
    [InlineData(0x00020000u, "Casefold")]
    [InlineData(0x00030000u, "Encrypt, Casefold")]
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