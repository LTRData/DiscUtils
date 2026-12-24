using DiscUtils.Ext;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace LibraryTests.Ext;

/// <summary>Separate inode pointer checks from validation of the requested external block.</summary>
public class ExternalAttributeTest
{
    private const int Block = 1024;
    private const int Address = 31;
    private const uint Seed = 0x12345678;

    private static Span<byte> Record(byte[] image, int number = 11)
        => image.AsSpan((4 * Block) + ((number - 1) * 256), 256);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EncryptedOwnerKeepsStoredAttributesIndependentOfContent(bool marked)
    {
        var image = CombinedImage();
        var inode = Record(image);
        if (marked)
        {
            inode[33] |= 8;
        }

        // A private context name alone must not trigger encrypted content handling.
        InodeAttributeTest.Entry(inode[164..], 9, "c"u8, 88, 1);
        InodeChecksumTest.UpdateChecksum(inode, 11, Seed);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(new byte[] { 0x61 }, fs.GetExtendedAttributeNoFollow("file", 9, "c"u8.ToArray()));
        Assert.Equal(new byte[] { 0x62 }, fs.GetRawExtendedAttributeNoFollow(["alias"u8.ToArray()], 2, []));
        var names = fs.GetExtendedAttributeNamesNoFollow("alias");
        Assert.Equal(4, names.Count);
        Assert.Equal(11, fs.GetUnixFileInfo("file").Inode);
        if (marked)
        {
            Assert.Throws<NotSupportedException>(() => fs.OpenRawFile(["alias"u8.ToArray()]));
            Assert.Throws<NotSupportedException>(() => fs.ReadAllBytes("file"));
        }
        else
        {
            Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("file"));
        }

        Assert.Equal(new byte[] { 0x61 }, fs.GetExtendedAttribute(names[0]));
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    [InlineData(3u)]
    [InlineData(4u)]
    [InlineData(7u)]
    [InlineData(20u)]
    [InlineData(32u)]
    [InlineData(0xffff0000u)] // INV-XATTR-020
    public void InvalidPointerFailsOnlyOnFullLoad(uint address)
    {
        var image = InodeChecksumTest.CreateImage(256, 32, true, Seed);
        var inode = Record(image);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[104..], address);
        InodeChecksumTest.UpdateChecksum(inode, 11, Seed);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(3, fs.GetFileSystemEntries("").Count());
        Assert.True(fs.FileExists("file"));
        Assert.Throws<IOException>(() => fs.GetFileInfoNoFollow("file"));
        Assert.Throws<IOException>(() => fs.GetRawFileInfoNoFollow(["alias"u8.ToArray()]));
        Assert.Throws<IOException>(() => fs.OpenFile("file", FileMode.Open, FileAccess.Read).Dispose());
        Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("other"));

        BinaryPrimitives.WriteUInt32LittleEndian(inode[104..], Address);
        InodeChecksumTest.UpdateChecksum(inode, 11, Seed);
        Assert.Equal(11, fs.GetFileInfoNoFollow("alias").UnixInfo.Inode);
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("file"));
    }

    // The reference map can only express the body result for a shadowed name.
    internal static byte[] CombinedImage(bool empty = false)
    {
        var image = Image();
        var inode = Record(image);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[160..], 0xea020000);
        var body = inode[164..];
        InodeAttributeTest.Entry(body, 255, [0xff, 47, 92, 46], 88, 1);
        InodeAttributeTest.Entry(body[20..], 1, "b"u8, 88, empty ? 0u : 1u);
        body[88] = 0x61;
        InodeChecksumTest.UpdateChecksum(inode, 11, Seed);
        var block = image.AsSpan(Address * Block);
        InodeAttributeTest.Entry(block[32..], 1, "b"u8, 1020, 1);
        InodeAttributeTest.Entry(block[52..], 2, [], 1020, 1);
        block[1020] = 0x62;
        Protect(block);
        return image;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BodyHitSurvivesFailedListingAndReopen(bool empty)
    {
        var image = CombinedImage(empty);
        image[^1] ^= 1;
        byte[] expected = empty ? [] : [0x61];
        for (var i = 0; i < 2; i++)
        {
            using var raw = new IndirectFileReadTest.LimitedImage(image) { Maximum = 3 };
            using var fs = new ExtFileSystem(raw);
            Assert.Equal(11, fs.GetFileInfoNoFollow("alias").UnixInfo.Inode);
            raw.Seeks = 0;
            Assert.Equal(expected, fs.GetExtendedAttributeNoFollow("alias", 1, [98]));
            Assert.Equal(1, raw.Seeks);
            Assert.Throws<IOException>(() => fs.GetExtendedAttributesNoFollow("file"));
            Assert.Throws<IOException>(() => fs.GetRawExtendedAttributeNoFollow(["alias"u8.ToArray()], 1, []));
            Assert.Equal(expected, fs.GetRawExtendedAttributeNoFollow(["file"u8.ToArray()], 1, [98]));
            Assert.Empty(fs.GetRawExtendedAttributesNoFollow([]));
            Assert.Null(fs.GetExtendedAttributeNoFollow("other", 1, [98]));
        }
    }

    [Fact]
    public void OrderedSnapshotsOwnBytesAndRetainBothIdentities()
    {
        var image = CombinedImage();
        IReadOnlyList<ExtExtendedAttribute> entries;
        using (var raw = new IndirectFileReadTest.LimitedImage(image))
        using (var fs = new ExtFileSystem(raw))
        {
            byte[][] path = ["file"u8.ToArray()];
            byte[] key = [0xff, 47, 92, 46];
            var value = fs.GetRawExtendedAttributeNoFollow(path, 255, key);
            Assert.Equal(new byte[] { 97 }, value);
            value![0] = 0;
            raw.Seeks = 0;
            entries = fs.GetRawExtendedAttributesNoFollow(path);
            Assert.Equal(2, raw.Seeks);
            Assert.Equal(new byte[] { 98 }, fs.GetExtendedAttributeNoFollow("file", 2, []));
            Assert.Null(fs.GetRawExtendedAttributeNoFollow(path, 3, []));
            Assert.Equal(4, fs.GetExtendedAttributesNoFollow("alias").Count);
            key[0] = 0;
            path[0][0] = 0;
        }

        Array.Clear(image, 0, image.Length);
        Assert.Equal(new byte[] { 255, 1, 1, 2 }, entries.Select(e => e.NameIndex));
        Assert.Equal(new[] { false, false, true, true }, entries.Select(e => e.IsExternal));
        Assert.All(entries, e => Assert.Equal(1, e.ValueLength));
        entries[0].GetNameBytes()[0] = 0;
        entries[0].GetValueBytes()[0] = 0;
        Assert.Equal(new byte[] { 255, 47, 92, 46 }, entries[0].GetNameBytes());
        Assert.Equal(entries[1].GetNameBytes(), entries[2].GetNameBytes());
        Assert.Equal(new byte[] { 97, 97, 98, 98 }, entries.Select(e => e.GetValueBytes()[0]));
    }

    [Theory]
    [InlineData(0x21ff, 0)]
    [InlineData(0x81a4, 0x10000000)]
    public void EarlyReturnsCaptureBodyAndEqualExternalValue(ushort mode, uint flags)
    {
        var image = CombinedImage();
        var inode = Record(image);
        BinaryPrimitives.WriteUInt16LittleEndian(inode, mode);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[32..], flags);
        inode[252] = 98;
        InodeChecksumTest.UpdateChecksum(inode, 11, Seed);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var entries = fs.GetExtendedAttributesNoFollow("file");
        Assert.Equal(4, entries.Count);
        Assert.Equal(entries[1].GetValueBytes(), entries[2].GetValueBytes());
        Assert.Equal(new byte[] { 98 }, fs.GetExtendedAttributeNoFollow("file", 1, [98]));
    }

    [Fact]
    public void IntermediateLinkRequiresResolutionInBothNamespaces()
    {
        var image = DirectoryRecordTest.LinkImage("/", false, false);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Empty(fs.GetExtendedAttributesNoFollow("link/"));
        Assert.Null(fs.GetExtendedAttributeNoFollow("link/file", 1, []));
        Assert.Empty(fs.GetRawExtendedAttributesNoFollow(["link"u8.ToArray(), "file"u8.ToArray()]));
    }

    [Fact]
    public void InvalidKeysPrecedeIoAndMissingPathsRemainDistinct()
    {
        using var raw = new IndirectFileReadTest.LimitedImage(CombinedImage());
        using var fs = new ExtFileSystem(raw);
        raw.Seeks = 0;
        Assert.Throws<ArgumentNullException>(() => fs.GetExtendedAttributeNoFollow("missing", 0, null!));
        Assert.Throws<ArgumentException>(() => fs.GetRawExtendedAttributeNoFollow([], 0, [1, 0]));
        Assert.Throws<ArgumentException>(() => fs.GetExtendedAttributeNoFollow("missing", 0, new byte[256]));
        Assert.Throws<ArgumentException>(() => fs.GetRawExtendedAttributesNoFollow([".."u8.ToArray()]));
        Assert.Equal(0, raw.Seeks);
        Assert.Throws<FileNotFoundException>(() => fs.GetExtendedAttributesNoFollow("missing"));
        Assert.Throws<DirectoryNotFoundException>(() => fs.GetExtendedAttributeNoFollow("missing/file", 1, []));
        Assert.Throws<DirectoryNotFoundException>(() => fs.GetExtendedAttributesNoFollow("file/"));
        raw.StopAt = (Address * Block) + 32;
        Assert.Throws<EndOfStreamException>(() => fs.GetExtendedAttributesNoFollow("file"));
        raw.StopAt = long.MaxValue;
        Assert.Equal(4, fs.GetExtendedAttributesNoFollow("alias").Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InspectDanglingLinkWithoutReadingTarget(bool slow)
    {
        var image = DirectoryRecordTest.LinkImage("gone", slow, true);
        var block = image.AsSpan(12 * 4096, 4096);
        Header(block);
        InodeAttributeTest.Entry(block[32..], 1, "link"u8, 0, 0);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(Assert.Single(fs.GetExtendedAttributesNoFollow("link")).IsExternal);
        Assert.Equal(Array.Empty<byte>(), fs.GetRawExtendedAttributeNoFollow(["link"u8.ToArray()], 1, "link"u8.ToArray()));
        Assert.Throws<DirectoryNotFoundException>(() => fs.GetExtendedAttributesNoFollow("link/"));
    }

    // Exercise internal validation separately from public path resolution.
    private const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;

    private static Func<object?> Reader(ExtFileSystem fs, string path = "file")
    {
        var vfs = typeof(DiscUtils.Vfs.VfsFileSystemFacade).GetField("_wrapped", Internal)?.GetValue(fs)
            ?? throw new MissingFieldException("_wrapped");
        var file = vfs.GetType().GetMethod("GetFile", Internal, null, [typeof(string)], null)?.Invoke(vfs, [path])
            ?? throw new MissingMethodException("GetFile");
        var read = file.GetType().GetMethod("ReadExternalAttributes", Internal)
            ?? throw new MissingMethodException("ReadExternalAttributes");
        return (Func<object?>)read.CreateDelegate(typeof(Func<object?>), file);
    }

    private delegate (byte, ReadOnlyMemory<byte>, ReadOnlyMemory<byte> Value, uint, int, uint)? Lookup(byte index, ReadOnlySpan<byte> name);

    private static Lookup BindLookup(object attributes)
    {
        var find = attributes.GetType().GetMethod("Find", Internal) ?? throw new MissingMethodException("Find");
        return (Lookup)find.CreateDelegate(typeof(Lookup), attributes);
    }

    private static IReadOnlyList<(byte Index, ReadOnlyMemory<byte> Name, ReadOnlyMemory<byte> Value, uint, int, uint)> Entries(object? attributes)
    {
        Assert.NotNull(attributes);
        return Assert.IsAssignableFrom<IReadOnlyList<(byte, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>, uint, int, uint)>>(
            attributes.GetType().GetProperty("Entries", Internal)?.GetValue(attributes));
    }

    private static byte[] Image(bool checksum = true, bool explicitSeed = true, uint seed = Seed, uint creator = 0)
    {
        var image = InodeChecksumTest.CreateImage(256, 32, checksum && explicitSeed, seed, checksum, creator);
        var inode = Record(image);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[104..], Address);
        if (checksum)
        {
            InodeChecksumTest.UpdateChecksum(inode, 11, explicitSeed ? seed : UuidSeed(image));
        }

        Header(image.AsSpan(Address * Block));
        return image;
    }

    private static void Header(Span<byte> data)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(data, 0xea020000);
        BinaryPrimitives.WriteUInt32LittleEndian(data[4..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(data[8..], 1);
    }

    private static uint UuidSeed(byte[] image)
        => SuperBlockChecksumTest.ReferenceCrc32C(uint.MaxValue, image.AsSpan(Block + 104, 16));

    // Independent CRC over a contiguous little-endian address and full block.
    internal static void Protect(Span<byte> data, uint seed = Seed, ulong address = Address)
    {
        var input = new byte[8 + data.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(input, address);
        data.CopyTo(input.AsSpan(8));
        input.AsSpan(24, 4).Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(data[16..], SuperBlockChecksumTest.ReferenceCrc32C(seed, input));
    }

    [Theory]
    [InlineData(true, 0u, 0u)]
    [InlineData(true, Seed, 0u)]
    [InlineData(false, 0u, 0u)]
    [InlineData(false, 0u, 1u)]
    public void ChecksumBindsAddressAndSlackRegardlessOfCreator(bool explicitSeed, uint seed, uint creator)
    {
        var image = Image(true, explicitSeed, seed, creator);
        var data = image.AsSpan(Address * Block);
        var effective = explicitSeed ? seed : UuidSeed(image);
        Protect(data, effective, Address - 1);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var read = Reader(fs);
        Assert.Contains("checksum", Assert.Throws<IOException>(() => read()).Message);
        Protect(data, effective);
        Assert.Empty(Entries(read()));
        data[^1] ^= 1;
        Assert.Contains("checksum", Assert.Throws<IOException>(() => read()).Message);
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("alias"));
        data[^1] ^= 1;
        Assert.Empty(Entries(read()));
    }

    [Theory]
    [InlineData(0, 0x41414141u, false)]
    [InlineData(4, 0u, false)]
    [InlineData(4, 1u, true)]
    [InlineData(4, 1024u, true)]
    [InlineData(4, 1025u, false)]
    [InlineData(4, uint.MaxValue, false)]
    [InlineData(8, 0u, false)]
    [InlineData(8, 2u, false)]
    [InlineData(12, 0x12121212u, true)]
    [InlineData(20, 1u, false)]
    [InlineData(24, 1u, false)]
    [InlineData(28, 1u, false)]
    public void HeaderChecksAreLazyAndIndependentOfCrc(int field, uint value, bool valid)
    {
        var image = Image();
        var data = image.AsSpan(Address * Block);
        BinaryPrimitives.WriteUInt32LittleEndian(data[field..], value);
        Protect(data);
        var original = (byte[])image.Clone();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var raw = new MemoryStream(image, writable: false);
            using var fs = new ExtFileSystem(raw);
            Assert.Equal(11, fs.GetFileInfoNoFollow("file").UnixInfo.Inode);
            Assert.Equal(25 * Block, Assert.Single(fs.PathToExtents("alias")).Start);
            var read = Reader(fs);
            if (valid)
            {
                Assert.Empty(Entries(read()));
            }
            else
            {
                Assert.Contains("block 31", Assert.Throws<IOException>(() => read()).Message);
            }

            Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("file"));
        }

        Assert.Equal(original, image);
    }

    [Fact]
    public void AbsentBlockAndEmptyBlockHaveDifferentReadCosts()
    {
        var image = Image(false);
        var inode = Record(image);
        // High bits must be ignored when the filesystem lacks 64BIT.
        inode[118] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan((Address * Block) + 16), 0x55555555);
        using var raw = new IndirectFileReadTest.LimitedImage(image) { Maximum = 3 };
        using var fs = new ExtFileSystem(raw);
        var absent = Reader(fs, "other");
        var read = Reader(fs);
        raw.Seeks = 0;
        Assert.Null(absent());
        Assert.Equal(0, raw.Seeks);
        raw.StopAt = image.Length - 1;
        Assert.Throws<EndOfStreamException>(() => read());
        raw.StopAt = long.MaxValue;
        Assert.Empty(Entries(read()));
        Assert.Equal(2, raw.Seeks);
        Assert.Equal(image.Length, raw.Position);
    }

    [Fact]
    public void StorageOrderUsesNamespaceThenLengthThenUnsignedBytes()
    {
        var image = Image();
        var data = image.AsSpan(Address * Block);
        InodeAttributeTest.Entry(data[32..], 0, "z"u8, 1020, 4);
        InodeAttributeTest.Entry(data[52..], 1, "z"u8, 65535, 0);
        InodeAttributeTest.Entry(data[72..], 1, [0xff], 1020, 4);
        InodeAttributeTest.Entry(data[92..], 1, "aa"u8, 1016, 3);
        InodeAttributeTest.Entry(data[112..], 2, [], 1016, 3);
        BinaryPrimitives.WriteUInt32LittleEndian(data[44..], 0x12121212);
        data[1016] = 0x80;
        data[1021] = 0xff;
        Protect(data);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var attributes = Reader(fs)();
        Assert.NotNull(attributes);
        var entries = Entries(attributes);
        Assert.Equal(new byte[] { 0, 1, 1, 1, 2 }, entries.Select(e => e.Index));
        Assert.Equal("aa"u8.ToArray(), entries[3].Name.ToArray());
        var find = BindLookup(attributes);
        Assert.Null(find(1, "a"u8));
        Assert.Null(find(2, "aa"u8));
        Assert.Equal(0, find(1, "z"u8)?.Value.Length);
        Assert.Equal(new byte[] { 0, 255, 0, 0 }, find(0, "z"u8)?.Value.ToArray());
        Assert.Equal(new byte[] { 0, 255, 0, 0 }, find(1, [0xff])?.Value.ToArray());
        Assert.Equal(new byte[] { 128, 0, 0 }, find(2, [])?.Value.ToArray());
        data[1016] = 0;
        Assert.Equal(128, entries[4].Value.Span[0]);
    }

    [Theory]
    [InlineData(52, 1u, false)]
    [InlineData(56, 968u, true)]
    [InlineData(57, 1u, false)]
    [InlineData(1020, 4u, true)]
    [InlineData(1020, 5u, false)]
    [InlineData(1024, 1u, false)]
    [InlineData(56, uint.MaxValue, false)]
    public void ExternalOffsetsUseBlockOrigin(ushort offset, uint size, bool valid)
    {
        var image = Image();
        var data = image.AsSpan(Address * Block);
        InodeAttributeTest.Entry(data[32..], 1, "x"u8, offset, size);
        Protect(data);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var read = Reader(fs);
        if (valid)
        {
            Assert.Equal((int)size, Assert.Single(Entries(read())).Value.Length);
        }
        else
        {
            Assert.Throws<IOException>(() => read());
        }
    }

    [Theory]
    [InlineData(53, 0u)] // Decreasing namespace
    [InlineData(68, 0u)] // NUL suffix
    [InlineData(68, 97u)] // Decreasing suffix
    [InlineData(68, 98u)] // Duplicate key
    [InlineData(54, 1020u)] // Beyond end
    [InlineData(54, 1012u)] // Partial overlap
    [InlineData(56, 12u)] // Unexpected value inode
    [InlineData(60, uint.MaxValue)]
    public void BadSecondEntryRefusesWholeBlockForBothOwners(int field, uint value)
    {
        var image = Image();
        var other = Record(image, 12);
        BinaryPrimitives.WriteUInt32LittleEndian(other[104..], Address);
        InodeChecksumTest.UpdateChecksum(other, 12, Seed);
        var data = image.AsSpan(Address * Block);
        InodeAttributeTest.Entry(data[32..], 1, "b"u8, 1016, 8);
        InodeAttributeTest.Entry(data[52..], 1, "c"u8, 1008, 8);
        var valid = data.ToArray();
        if (field is 53 or 68)
        {
            data[field] = (byte)value;
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data[field..], value);
        }

        Protect(data);
        foreach (var first in new[] { "other", "file" })
        {
            using var raw = new MemoryStream(image, writable: false);
            using var fs = new ExtFileSystem(raw);
            var read = Reader(fs, first);
            var second = Reader(fs, first == "file" ? "other" : "alias");
            Assert.Throws<IOException>(() => read());
            Assert.Throws<IOException>(() => second());
            var invalid = data.ToArray();
            valid.CopyTo(data);
            Protect(data);
            Assert.Equal(2, Entries(second()).Count);
            Assert.Equal(2, Entries(read()).Count);
            invalid.CopyTo(data);
        }
    }

    [Fact]
    public void DenseTableRequiresSpaceForFinalMarker()
    {
        var image = Image(false);
        var data = image.AsSpan(Address * Block);
        // 35 small records, a maximal suffix and an ACL leave exactly four bytes.
        for (byte i = 1; i <= 35; i++)
        {
            InodeAttributeTest.Entry(data[(32 + ((i - 1) * 20))..], 1, [i], 0, 0);
        }

        var name = new byte[255];
        name.AsSpan().Fill(0xff);
        InodeAttributeTest.Entry(data[732..], 1, name, 0, 0);
        InodeAttributeTest.Entry(data[1004..], 2, [], 0, 0);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var read = Reader(fs);
        var entries = Entries(read());
        Assert.Equal(37, entries.Count);
        Assert.Equal(name, entries[35].Name.ToArray());
        Assert.Equal(Array.Empty<byte>(), fs.GetExtendedAttributeNoFollow("file", 1, name));
        Assert.Equal(37, fs.GetExtendedAttributesNoFollow("file").Count);
        data[1020] = 1;
        Assert.Throws<IOException>(() => fs.GetExtendedAttributeNoFollow("file", 1, name));
        Assert.Throws<IOException>(() => read());
        data[1020] = 0;
        data[1004] = 1;
        Assert.Throws<IOException>(() => read());
    }

    [Theory]
    [InlineData(0x21ff, 0)]
    [InlineData(0x81a4, 0x10000000)]
    public void EarlyReturnsStillCheckPointers(ushort mode, uint flags)
    {
        var image = Image(false);
        var inode = Record(image);
        BinaryPrimitives.WriteUInt16LittleEndian(inode, mode);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[32..], flags);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[104..], 32);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Contains("attribute block pointer", Assert.Throws<IOException>(() => fs.GetUnixFileInfo("file")).Message);
    }

    [Fact]
    public void RecursiveDescentRequiresAValidPointer()
    {
        var image = Image(false);
        var child = Record(image, 12);
        BinaryPrimitives.WriteUInt16LittleEndian(child, 0x41ed);
        BinaryPrimitives.WriteUInt32LittleEndian(child[104..], 32);
        InodeValidationTest.CheckRecursiveRefusal(image, false, "attribute block pointer");
    }

    [Theory]
    [InlineData(1u, false)]
    [InlineData(2u, false)]
    [InlineData(3u, false)]
    [InlineData(4u, true)]
    [InlineData(128u, false)]
    [InlineData(129u, false)]
    [InlineData(130u, false)]
    [InlineData(131u, true)]
    [InlineData(144u, false)]
    [InlineData(145u, false)]
    [InlineData(147u, false)]
    [InlineData(148u, true)]
    [InlineData(261u, true)]
    public void BigallocRootChecksPhysicalReservationsAcrossFlexGroups(uint address, bool valid)
    {
        var image = AllocationBitmapTest.Image(64, 0, false, 0, bigalloc: true);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan((8 * Block) + 128 + 104), address);
        using var raw = new MemoryStream(image, writable: false);
        if (valid)
        {
            using var fs = new ExtFileSystem(raw);
            Assert.Equal(262, fs.TotalClusters);
        }
        else
        {
            Assert.Contains("attribute block pointer", Assert.Throws<IOException>(() => new ExtFileSystem(raw)).Message);
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(8)]
    [InlineData(12)]
    public void RequiredInodesRejectAnOutOfRangePointer(int number)
    {
        var image = InodeAttributeTest.RequiredImage(number);
        var inode = Record(image, number);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[104..], 32);
        InodeChecksumTest.UpdateChecksum(inode, (uint)number, Seed);
        using var raw = new MemoryStream(image, writable: false);
        var error = Assert.Throws<IOException>(() => new ExtFileSystem(raw));
        Assert.Contains($"attribute block pointer for inode {number}", error.Message);
    }

    private sealed class FaultImage(byte[] image) : MemoryStream(image, writable: false)
    {
        private bool _fail = true;

        public override long Position
        {
            get => base.Position;
            set
            {
                if (_fail && value == Address * Block)
                {
                    _fail = false;
                    throw new IOException("Transient xattr seek failure");
                }

                base.Position = value;
            }
        }
    }

    [Fact]
    public void ExternalSeekFailureDoesNotPoisonAliasOrContent()
    {
        var image = Image(false);
        using var raw = new FaultImage(image);
        using var fs = new ExtFileSystem(raw);
        var read = Reader(fs);
        Assert.Equal("Transient xattr seek failure", Assert.Throws<IOException>(() => fs.GetExtendedAttributesNoFollow("file")).Message);
        Assert.Empty(fs.GetRawExtendedAttributesNoFollow(["alias"u8.ToArray()]));
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("file"));
        Assert.Empty(Entries(Reader(fs, "alias")()));
        Assert.Empty(Entries(read()));
    }

    [Fact]
    public void HighWordAloneCanAddressARealBlock()
    {
        // At 16 KiB the sparse backing store still has a distinct signed chunk index.
        const int size = 16384;
        const int perGroup = size * 8;
        const int groups = 32770;
        const long address = 1L << 32;
        const long blocks = (long)groups * perGroup;
        var header = SpaceAccountingTests.Header(4, blocks, perGroup, 128);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(100), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(96), 0x80);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(254), 64);
        var descriptors = new byte[groups * 64];
        for (var i = 0; i < groups; i++)
        {
            var table = ((long)i * perGroup) + 132;
            BinaryPrimitives.WriteUInt32LittleEndian(descriptors.AsSpan((i * 64) + 8), (uint)table);
            BinaryPrimitives.WriteUInt32LittleEndian(descriptors.AsSpan((i * 64) + 40), (uint)(table >> 32));
        }

        using var image = SpaceAccountingTests.CreateImage(header, descriptors, size, blocks);
        const int high = (132 * size) + 128 + 118;
        image.Position = high;
        image.WriteByte(1);
        var data = new byte[size];
        Header(data);
        InodeAttributeTest.Entry(data.AsSpan(32), 1, "x"u8, size - 4, 4);
        data[^1] = 0xfe;
        image.Position = address * size;
        image.Write(data, 0, data.Length);
        using (var fs = new ExtFileSystem(image))
        {
            var entry = Assert.Single(Entries(Reader(fs, "")()));
            Assert.Equal(0xfe, entry.Value.Span[3]);
        }

        image.Position = high;
        image.WriteByte(2);
        Assert.Contains("attribute block pointer", Assert.Throws<IOException>(() => new ExtFileSystem(image)).Message);
    }
}