using DiscUtils;
using DiscUtils.Ext;
using DiscUtils.Streams;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;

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
    }
}