using DiscUtils.Ext;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace LibraryTests.Ext;

/// <summary>Inode-body attributes are part of full metadata, independent of type classification.</summary>
public class InodeAttributeTest
{
    private const int Size = 256;
    private const int Table = 4 * 1024;
    private const uint Seed = 0x12345678;

    private static Span<byte> Record(byte[] image, int number = 11)
        => image.AsSpan(Table + ((number - 1) * Size), Size);

    private static byte[] Image(bool checksum = true, int extra = 32)
        => InodeChecksumTest.CreateImage(Size, extra, checksum, Seed, checksum);

    private static Span<byte> Body(Span<byte> inode)
    {
        var header = inode[(128 + BinaryPrimitives.ReadUInt16LittleEndian(inode[128..]))..];
        header.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(header, 0xea020000);
        return header[4..];
    }

    internal static void Entry(Span<byte> entry, byte index, ReadOnlySpan<byte> name, ushort offset, uint size)
    {
        entry[0] = checked((byte)name.Length);
        entry[1] = index;
        BinaryPrimitives.WriteUInt16LittleEndian(entry[2..], offset);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], size);
        name.CopyTo(entry[16..]);
    }

    [Theory]
    [InlineData(164, 255)] // INV-XATTR-004
    [InlineData(166, 65535)] // INV-XATTR-005
    [InlineData(180, 0)] // INV-XATTR-023
    public void DamagedBodyRefusesFullLoadAndAllowsRetry(int offset, int value)
    {
        var image = Image();
        var inode = Record(image);
        Entry(Body(inode), 1, "a"u8, 88, 1);
        inode[252] = 0x76;
        var valid = inode.ToArray();
        if (offset == 166)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(inode[offset..], (ushort)value);
        }
        else
        {
            inode[offset] = (byte)value;
        }

        InodeChecksumTest.UpdateChecksum(inode, 11, Seed);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(3, fs.GetFileSystemEntries("").Count());
        Assert.True(fs.FileExists("file"));
        Assert.True(fs.FileExists("alias"));
        AssertInvalid(() => fs.GetFileInfoNoFollow("file"));
        AssertInvalid(() => fs.GetRawFileInfoNoFollow(["alias"u8.ToArray()]));
        AssertInvalid(() => fs.GetUnixFileInfo("alias"));
        AssertInvalid(() => fs.OpenFile("file", FileMode.Open, FileAccess.Read).Dispose());
        Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("other"));
        Assert.Throws<FileNotFoundException>(() => fs.GetFileInfoNoFollow("absent"));
        Check(image, false);

        valid.CopyTo(inode);
        InodeChecksumTest.UpdateChecksum(inode, 11, Seed);
        Assert.Equal(11, fs.GetFileInfoNoFollow("alias").UnixInfo.Inode);
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("file"));
    }

    private static void AssertInvalid(Action read)
        => Assert.Contains("Invalid ext inode attribute", Assert.Throws<IOException>(read).Message);

    private static void Check(byte[] image, bool valid)
    {
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("file"));
        if (valid)
        {
            Assert.Equal(11, fs.GetFileInfoNoFollow("file").UnixInfo.Inode);
        }
        else
        {
            AssertInvalid(() => fs.GetFileInfoNoFollow("file"));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShortReadsStayWithinTheInodeAndRetryAfterTruncation(bool populated)
    {
        var image = Image(false);
        var inode = Record(image);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[104..], 29);
        if (populated)
        {
            var entries = Body(inode);
            Entry(entries, 1, "user"u8, 84, 5);
            Entry(entries[20..], 7, "data"u8, 0, 0);
            entries[85] = 0xff;
        }

        const int end = Table + (11 * Size);
        using var raw = new IndirectFileReadTest.LimitedImage(image) { Maximum = 3 };
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("file"));
        raw.StopAt = end - 1;
        Assert.Throws<EndOfStreamException>(() => fs.GetUnixFileInfo("file"));

        raw.Seeks = 0;
        raw.StopAt = end;
        Assert.Equal(11, fs.GetUnixFileInfo("file").Inode);
        Assert.Equal(1, raw.Seeks);
        Assert.Equal(end, raw.Position);
        using var file = fs.OpenFile("file", FileMode.Open, FileAccess.Read);
        Assert.Equal(0x11, file.ReadByte());
        file.Position = 0;
        var bytes = new byte[1];
        Assert.Equal(1, await file.ReadAsync(bytes, 0, 1));
        Assert.Equal(0x11, bytes[0]);
        Assert.Equal(25 * 1024, Assert.Single(fs.PathToExtents("alias")).Start);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(28)]
    [InlineData(32)]
    [InlineData(120)]
    [InlineData(124)]
    [InlineData(128)]
    public void OnlyTheDeclaredTailCanHoldAttributes(int extra)
    {
        var image = Image(false, extra);
        var inode = Record(image);
        if (extra <= 124)
        {
            Body(inode);
        }

        Check(image, true);
        if (extra <= 120)
        {
            // At extra size zero even a coincidental magic word overlaps i_extra_isize.
            inode[132 + extra] = 255;
            Check(image, extra == 0);
            inode[130 + extra] ^= 1;
            Check(image, true);
        }
    }

    [Theory]
    [InlineData(24, 68, true)] // Starts immediately after the marker and ends at the inode boundary.
    [InlineData(20, 1, false)]
    [InlineData(0, 1, false)]
    [InlineData(25, 4, false)]
    [InlineData(88, 4, true)]
    [InlineData(88, 5, false)]
    [InlineData(92, 1, false)]
    [InlineData(65535, 0, true)]
    [InlineData(24, uint.MaxValue, false)]
    public void ValueOffsetsAreRelativeToTheFirstEntry(ushort offset, uint size, bool valid)
    {
        var image = Image(false);
        var entries = Body(Record(image));
        Entry(entries, 1, "x"u8, offset, size);
        entries[17] = 0xff; // Name padding is opaque.
        Check(image, valid);
    }

    [Theory]
    [InlineData(48, 5, 48, 5, true)]
    [InlineData(48, 5, 48, 6, false)]
    [InlineData(48, 8, 52, 4, false)]
    [InlineData(48, 8, 52, 12, false)]
    [InlineData(52, 8, 48, 4, true)]
    [InlineData(44, 4, 48, 44, true)]
    [InlineData(40, 4, 48, 44, false)]
    [InlineData(44, 4, 88, 5, false)]
    public void OnlyIdenticalNonemptyValuesMayShareStorage(ushort first, uint length, ushort next, uint other, bool valid)
    {
        var image = Image(false);
        var entries = Body(Record(image));
        Entry(entries, 1, "zz"u8, first, length);
        Entry(entries[20..], 1, "a"u8, next, other);
        Check(image, valid);
    }

    [Fact]
    public void KeysUseRawNamespaceAndSuffixEvenWithUnverifiedHashes()
    {
        var image = Image(false);
        var entries = Body(Record(image));
        Entry(entries, 255, [0xff], 88, 1);
        Entry(entries[20..], 1, [0xff], 88, 1);
        Entry(entries[40..], 1, [0xfe], 0, 0);
        Entry(entries[60..], 0, "abc"u8, 84, 4);
        BinaryPrimitives.WriteUInt32LittleEndian(entries[12..], 0x87654321);
        BinaryPrimitives.WriteUInt32LittleEndian(entries[32..], 1);
        entries[88] = 0xff;
        Check(image, true);
        entries[1] = 1;
        Check(image, false);
        entries[1] = 255;
        entries[77] = 0;
        Check(image, false);
    }

    [Fact]
    public void StoredAclBytesAndEmptyInlineValuesAreOpaque()
    {
        var image = Image(false);
        var entries = Body(Record(image));
        Entry(entries, 2, [], 64, 28);
        Entry(entries[16..], 3, [], 64, 28);
        Entry(entries[32..], 7, "data"u8, 0, 0);
        // A stored ACL version of zero may fail a Linux getxattr, but lstat still succeeds.
        Check(image, true);
        BinaryPrimitives.WriteUInt32LittleEndian(entries[36..], 12);
        Check(image, false);
    }

    [Fact]
    public void TerminatorIsExactlyOneWord()
    {
        var image = Image(false);
        var entries = Body(Record(image));
        entries[0] = 72;
        entries[1] = 1;
        entries.Slice(16, 72).Fill(0x61);
        Check(image, true);
        entries[91] = 1;
        Check(image, false);
        entries[91] = 0;
        entries[0] = 73;
        Check(image, false);
    }

    [Fact]
    public void LargeTablePreservesLongNamesAndRejectsLateDuplicates()
    {
        var image = InodeChecksumTest.CreateImage(1024, 32, false, 0, false);
        var entries = Body(image.AsSpan(Table + (10 * 1024), 1024));
        var name = new byte[255];
        name.AsSpan().Fill(0x61);
        Entry(entries, 1, name, 0, 0);
        for (byte i = 1; i <= 29; i++)
        {
            Entry(entries[(272 + ((i - 1) * 20))..], 1, [i], 0, 0);
        }

        Check(image, true);
        entries[272 + (28 * 20) + 16] = 1;
        Check(image, false);
    }

    [Theory]
    [InlineData(0x21a4, 0u)] // Character device
    [InlineData(0x11a4, 0u)] // FIFO
    [InlineData(0x81a4, 0x10000000u)] // Inline data with cleared volume feature
    [InlineData(0xa1ff, 0u)] // Fast link
    public void FullValidationPrecedesSpecialAndInlineReturns(ushort mode, uint flags)
    {
        var image = Image(false);
        var inode = Record(image);
        BinaryPrimitives.WriteUInt16LittleEndian(inode, mode);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[32..], flags);
        if (mode == 0xa1ff)
        {
            inode[28..32].Clear();
            inode[40] = 0x61;
        }

        var entries = Body(inode);
        Entry(entries, 7, "data"u8, 0, 0);
        using (var original = new MemoryStream(image, writable: false))
        using (var reference = new ExtFileSystem(original))
        {
            Assert.Equal(11, reference.GetFileInfoNoFollow("file").UnixInfo.Inode);
        }

        entries[0] = 255;
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        AssertInvalid(() => fs.GetFileInfoNoFollow("file"));
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    public void ChecksumPolicyPrecedesFullValidation(uint creator)
    {
        var image = InodeChecksumTest.CreateImage(Size, 32, false, 0, creatorOs: creator);
        var inode = Record(image);
        var entries = Body(inode);
        Entry(entries, 1, "bad"u8, 80, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(entries[4..], 11);
        if (creator == 0)
        {
            using var raw = new MemoryStream(image, writable: false);
            using var fs = new ExtFileSystem(raw);
            Assert.Contains("checksum", Assert.Throws<IOException>(() => fs.GetUnixFileInfo("file")).Message);
            var seed = SuperBlockChecksumTest.ReferenceCrc32C(uint.MaxValue, image.AsSpan(1024 + 104, 16));
            InodeChecksumTest.UpdateChecksum(inode, 11, seed);
        }

        Check(image, false);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecursiveSearchYieldsDirectoryBeforeFullValidation(bool checksum)
    {
        var image = Image(checksum);
        var child = Record(image, 12);
        BinaryPrimitives.WriteUInt16LittleEndian(child, 0x41ed);
        Body(child)[0] = 255;
        if (checksum)
        {
            InodeChecksumTest.UpdateChecksum(child, 12, Seed);
        }

        InodeValidationTest.CheckRecursiveRefusal(image, false, "inode attribute");
    }

    [Theory]
    [InlineData(2)] // Root
    [InlineData(8)] // Internal journal
    [InlineData(12)] // Orphan file
    public void RequiredInodesValidateBeforeOpening(int number)
    {
        var image = RequiredImage(number);
        var inode = Record(image, number);
        Body(inode)[0] = 255;
        InodeChecksumTest.UpdateChecksum(inode, (uint)number, Seed);
        using var raw = new MemoryStream(image, writable: false);
        var error = Assert.Throws<IOException>(() => new ExtFileSystem(raw));
        Assert.Contains($"Invalid ext inode attribute for inode {number}:", error.Message);
    }

    internal static byte[] RequiredImage(int number)
    {
        var image = Image();
        var header = image.AsSpan(1024, 1024);
        var inode = Record(image, number);
        if (number != 2)
        {
            Record(image).CopyTo(inode);
            BinaryPrimitives.WriteUInt32LittleEndian(header[92..], number == 8 ? 4u : 0x1000u);
            BinaryPrimitives.WriteUInt32LittleEndian(header[(number == 8 ? 224 : 640)..], (uint)number);
            SuperBlockChecksumTest.UpdateChecksum(header);
        }

        return image;
    }
}