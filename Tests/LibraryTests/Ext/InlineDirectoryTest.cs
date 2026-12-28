using DiscUtils.Ext;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace LibraryTests.Ext;

public class InlineDirectoryTest
{
    private const int Block = 1024;
    private const uint Seed = 0x12345678;
    private const int Tail = 208;

    private static Span<byte> Record(byte[] image, int number = 11)
        => image.AsSpan((4 * Block) + ((number - 1) * 256), 256);

    private static void Put(Span<byte> data, int offset, uint value)
        => BinaryPrimitives.WriteUInt32LittleEndian(data[offset..], value);

    private static void Entry(Span<byte> data, ushort length, ReadOnlySpan<byte> name, uint inode = 12)
    {
        Put(data, 0, inode);
        BinaryPrimitives.WriteUInt16LittleEndian(data[4..], length);
        data[6] = (byte)name.Length;
        data[7] = 2; // Deliberately wrong for the regular child.
        name.CopyTo(data[8..]);
    }

    // file and alias name the same directory. Its two regions are separated by
    // the inode fields and attribute table. Neither slack nor padding is data.
    internal static byte[] Image(int tail = 12, bool feature = true, bool checksum = true, bool index = false)
    {
        var image = InodeChecksumTest.CreateImage(256, 32, checksum, Seed, checksum);
        var header = image.AsSpan(Block, Block);
        if (feature)
        {
            header[97] |= 0x80;
        }

        if (index)
        {
            header[92] |= 0x20;
        }

        if (checksum)
        {
            SuperBlockChecksumTest.UpdateChecksum(header);
        }

        var inode = Record(image);
        BinaryPrimitives.WriteUInt16LittleEndian(inode, 0x41ed);
        Put(inode, 4, (uint)(60 + tail));
        Put(inode, 28, 0);
        Put(inode, 32, index ? 0x10001000u : 0x10000000u);
        Put(inode, 40, 2);
        Entry(inode[44..], 12, "a"u8);
        Entry(inode[56..], 12, [], 0);
        Entry(inode[68..], 32, "b"u8);
        Put(inode, 160, 0xea020000);
        InodeAttributeTest.Entry(inode[164..], 7, "data"u8, tail == 0 ? ushort.MaxValue : (ushort)(Tail - 164), (uint)tail);
        inode[Tail..].Fill(0xcc);
        if (tail >= 12)
        {
            Entry(inode[Tail..], (ushort)tail, "c"u8);
        }

        if (checksum)
        {
            Protect(image);
        }

        return image;
    }

    private static void Protect(byte[] image)
        => InodeChecksumTest.UpdateChecksum(Record(image), 11, Seed);

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void SeparateRegionsWorkThroughBothAliases(bool feature, bool checksum)
    {
        var image = Image(feature: feature, checksum: checksum);
        var original = image.ToArray();
        using var raw = new IndirectFileReadTest.LimitedImage(image) { Maximum = 3 };
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(12, fs.GetUnixFileInfo("file/c").Inode);
        Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("alias/a"));
        Assert.False(fs.FileExists("file/missing"));
        Assert.Empty(fs.PathToClusters("file"));
        Assert.Empty(fs.PathToExtents("alias"));
        Assert.Equal(0, fs.GetAllocatedClustersCount("alias"));
        Assert.Throws<IOException>(() => fs.OpenFile("file", FileMode.Open, FileAccess.Read));
        Assert.Throws<UnauthorizedAccessException>(() => fs.OpenRawFile(["file"u8.ToArray()]));
        Assert.Equal(Record(image).Slice(Tail, 12).ToArray(), fs.GetExtendedAttributeNoFollow("file", 7, "data"u8.ToArray()));
        Assert.Equal(12, fs.GetRawFileInfoNoFollow(["alias"u8.ToArray(), "b"u8.ToArray()]).UnixInfo.Inode);
        raw.Seeks = 0;
        var entries = fs.GetRawDirectoryEntries(["file"u8.ToArray()]).ToArray();
        Assert.Equal(new[] { "a", "b", "c" }, entries.Select(e => Encoding.UTF8.GetString(e.GetNameBytes())));
        Assert.All(entries, e => Assert.Equal(12, e.Inode));
        entries[0].GetNameBytes()[0] = 0;
        Assert.Equal("a"u8.ToArray(), entries[0].GetNameBytes());
        Assert.Equal(new[] { "a", "b", "c" }, fs.GetFileSystemEntries("alias").Select(Path.GetFileName));
        Assert.Equal(0, raw.Seeks);
        Assert.Equal(original, image);
    }

    [Fact]
    public void FullLengthNameFitsEntirelyInTheSecondRegionWithUuidSeed()
    {
        const int size = 512;
        var image = InodeChecksumTest.CreateImage(size, 32, false, 0);
        var header = image.AsSpan(Block, Block);
        header[97] |= 0x80;
        SuperBlockChecksumTest.UpdateChecksum(header);
        var seed = SuperBlockChecksumTest.ReferenceCrc32C(uint.MaxValue, header.Slice(104, 16));
        var root = image.AsSpan((4 * Block) + size, size);
        Put(root, 4, 324);
        Put(root, 28, 0);
        Put(root, 32, 0x10000000);
        Put(root, 40, 2);
        Entry(root[44..], 56, [], 0);
        Put(root, 160, 0xea020000);
        InodeAttributeTest.Entry(root[164..], 7, "data"u8, 84, 264);
        var name = new string('x', 255);
        var bytes = Encoding.ASCII.GetBytes(name);
        Entry(root[248..], 264, bytes);
        InodeChecksumTest.UpdateChecksum(root, 2, seed);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(12, fs.GetUnixFileInfo(name).Inode);
        Assert.Equal(bytes, Assert.Single(fs.GetRawDirectoryEntries([])).GetNameBytes());
        Assert.Equal(12, fs.GetRawFileInfoNoFollow([bytes]).UnixInfo.Inode);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(2, 60)]
    [InlineData(2, 120)]
    [InlineData(uint.MaxValue, uint.MaxValue)]
    public void ParentAndSizeCannotRedirectOrResizeTheScan(uint parent, uint size)
    {
        var image = Image();
        Put(Record(image), 40, parent);
        Put(Record(image), 4, size);
        Put(Record(image), 108, uint.MaxValue);
        Protect(image);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(size, fs.GetFileInfoNoFollow("file").Length);
        Assert.Equal(12, fs.GetUnixFileInfo("file/c").Inode);
        Assert.Equal(12, fs.GetUnixFileInfo("alias/../other").Inode);
    }

    [Theory]
    [InlineData(0, true, true)]
    [InlineData(1, true, true)]
    [InlineData(2, true, true)]
    [InlineData(7, true, true)]
    [InlineData(8, true, false)]
    [InlineData(11, true, false)]
    [InlineData(2, false, false)]
    [InlineData(12, true, true)]
    public void OnlyAnUnclaimedSubHeaderFragmentCanBeIgnored(int length, bool outside, bool valid)
    {
        var image = Image(length);
        var inode = Record(image);
        Entry(inode[44..], 56, [], 0);
        if (outside)
        {
            Put(inode, 4, 60);
        }

        Protect(image);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(inode.Slice(Tail, length).ToArray(), fs.GetExtendedAttributeNoFollow("alias", 7, "data"u8.ToArray()));
        if (valid)
        {
            Assert.Equal(length == 12, fs.FileExists("file/c"));
            Assert.False(fs.FileExists("alias/missing"));
            Assert.Equal(length == 12 ? new[] { "c" } : Array.Empty<string>(), fs.GetFileSystemEntries("file").Select(Path.GetFileName));
        }
        else
        {
            Assert.Throws<IOException>(() => fs.FileExists("file/c"));
            Assert.Throws<IOException>(() => fs.GetFileSystemEntries("alias").ToArray());
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    [InlineData(11)]
    [InlineData(30)]
    [InlineData(36)] // Fits the combined bytes, crosses the region boundary.
    [InlineData(252)]
    [InlineData(65535)]
    public void DamagedRecordPreservesOnlyEarlierPositiveLookups(int length)
    {
        var image = Image();
        BinaryPrimitives.WriteUInt16LittleEndian(Record(image)[72..], (ushort)length);
        Protect(image);
        foreach (var positiveFirst in new[] { true, false })
        {
            using var raw = new MemoryStream(image, writable: false);
            using var fs = new ExtFileSystem(raw);
            if (positiveFirst)
            {
                Assert.True(fs.FileExists("alias/a"));
            }
            else
            {
                Assert.Throws<IOException>(() => fs.FileExists("file/missing"));
            }

            Assert.Throws<IOException>(() => fs.GetFileSystemEntries("alias").ToArray());
            Assert.Throws<IOException>(() => fs.GetRawDirectoryEntries(["file"u8.ToArray()]).ToArray());
            Assert.Equal(12, fs.GetRawFileInfoNoFollow(["alias"u8.ToArray(), "a"u8.ToArray()]).UnixInfo.Inode);
            Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("file/a"));
            foreach (var name in new[] { "b", "c", "missing" })
            {
                Assert.Throws<IOException>(() => fs.FileExists("alias/" + name));
                Assert.Throws<IOException>(() => fs.GetRawFileInfoNoFollow(["file"u8.ToArray(), Encoding.UTF8.GetBytes(name)]));
            }

            Assert.Throws<IOException>(() => fs.GetFileSystemEntries("file").ToArray());
        }
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(13, false)]
    [InlineData(13, true)]
    public void ShortTailCannotHideBehindOtherPrimaryLayouts(int length, bool live)
    {
        var image = Image(length);
        var inode = Record(image);
        Put(inode, 4, 60);
        if (!live)
        {
            Put(inode, 44, 0);
            Put(inode, 68, 0);
        }

        if (length == 13)
        {
            Entry(inode[Tail..], 12, "c"u8);
        }

        Protect(image);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.GetFileSystemEntries("alias").ToArray());
        Assert.Throws<IOException>(() => fs.FileExists("file/missing"));
        if (live)
        {
            Assert.True(fs.FileExists("file/b"));
        }

        if (length == 13)
        {
            Assert.True(fs.FileExists("alias/c"));
        }
    }

    [Theory]
    [InlineData(0, 17)]
    [InlineData(6, 0)]
    [InlineData(6, 5)]
    [InlineData(8, 0)]
    [InlineData(8, 47)]
    public void InvalidChildCannotEstablishAPresenceOrAbsence(int offset, int value)
    {
        var image = Image();
        Record(image)[Tail + offset] = (byte)value;
        Protect(image);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("file/a"));
        Assert.Throws<IOException>(() => fs.FileExists("file/c"));
        Assert.Throws<IOException>(() => fs.GetRawDirectoryEntries(["file"u8.ToArray()]).ToArray());
    }

    [Theory]
    [InlineData(68, false)]
    [InlineData(Tail, false)]
    [InlineData(Tail, true)]
    public void MatchingPrefixCannotHideDuplicates(int second, bool displayOnly)
    {
        var image = Image();
        var inode = Record(image);
        inode[52] = displayOnly ? (byte)0xfe : (byte)'a';
        inode[second + 8] = displayOnly ? (byte)0xff : (byte)'a';
        Protect(image);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var key = displayOnly ? "\ufffd" : "a";
        Assert.Contains("Duplicate", Assert.Throws<IOException>(() => fs.FileExists("file/" + key)).Message);
        Assert.Throws<IOException>(() => fs.GetFileSystemEntries("alias").ToArray());
        if (displayOnly)
        {
            Assert.Equal(new byte[] { 0xfe, 98, 0xff }, fs.GetRawDirectoryEntries(["alias"u8.ToArray()]).Select(e => e.GetNameBytes()[0]));
            Assert.Equal(12, fs.GetRawFileInfoNoFollow(["file"u8.ToArray(), new byte[] { 0xff }]).UnixInfo.Inode);
        }
        else
        {
            Assert.Throws<IOException>(() => fs.GetRawDirectoryEntries(["file"u8.ToArray()]).ToArray());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IndexConflictOnlyRefusesListing(bool populated)
    {
        var image = Image(populated ? 12 : 0, index: true);
        if (!populated)
        {
            Entry(Record(image)[44..], 56, [], 0);
            Protect(image);
        }

        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(populated, fs.FileExists("file/c"));
        Assert.Throws<IOException>(() => fs.GetFileSystemEntries("alias").ToArray());
        Assert.Throws<IOException>(() => fs.GetRawDirectoryEntries(["file"u8.ToArray()]).ToArray());
        Assert.False(fs.FileExists("alias/missing"));
        Assert.Equal(populated, fs.FileExists("alias/a"));
        Assert.Throws<IOException>(() => fs.GetFileSystemEntries("file").ToArray());
    }

    [Theory]
    [InlineData(40)]
    [InlineData(52)]
    [InlineData(Tail + 8)]
    public void InodeChecksumFailurePrecedesAnyPositiveLookup(int offset)
    {
        var image = Image();
        Record(image)[offset] ^= 1;
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.FileExists("file/a"));
        Assert.Throws<IOException>(() => fs.GetRawDirectoryEntries(["alias"u8.ToArray()]).ToArray());
        Record(image)[offset] ^= 1;
        Assert.True(fs.FileExists("alias/c"));
    }

    [Theory]
    [InlineData(0x41ed)]
    [InlineData(0x81a4)]
    public void AdvertisedStorageRequiresALocalMarkerAtFullLoad(int mode)
    {
        var image = Image();
        var inode = Record(image);
        BinaryPrimitives.WriteUInt16LittleEndian(inode, (ushort)mode);
        inode[165] = 1;
        Protect(image);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(mode == 0x41ed, fs.DirectoryExists("alias"));
        Assert.Throws<IOException>(() => fs.GetFileInfoNoFollow("file"));
        Assert.Throws<IOException>(() => fs.PathToExtents("alias").ToArray());
        Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("other"));
    }

    [Fact]
    public void ZeroSizeIsInvalidEvenWithReadableInlineRootEntries()
    {
        var image = Image();
        var root = Record(image, 2);
        Record(image).CopyTo(root);
        Put(root, 4, 0);
        InodeChecksumTest.UpdateChecksum(root, 2, Seed);
        using var raw = new MemoryStream(image, writable: false);
        Assert.Contains("Zero directory size for ext root inode 2", Assert.Throws<IOException>(() => new ExtFileSystem(raw)).Message);
    }

    [Fact]
    public void InlineRootCanListAMappedChildWithoutFollowingDotEntries()
    {
        var image = Image();
        var root = Record(image, 2);
        Record(image).CopyTo(root);
        Entry(root[44..], 12, "."u8, 2);
        Entry(root[56..], 12, ".."u8, 2);
        Entry(root[68..], 32, "file"u8, 11);
        InodeChecksumTest.UpdateChecksum(root, 2, Seed);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(new[] { "file", "c" }, fs.GetRawDirectoryEntries([]).Select(e => Encoding.UTF8.GetString(e.GetNameBytes())));
        Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("file/c"));
        Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("c"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void FullOwnerValidationCannotBeBypassedByAPrimaryMatch(int damage)
    {
        var image = Image();
        var inode = Record(image);
        switch (damage)
        {
            case 0:
                Put(inode, 168, 12); // Nonlocal system.data
                break;
            case 1:
                Put(inode, 172, 49); // One past inode end
                break;
            default:
                Put(inode, 32, 0x10000800); // Encrypted
                break;
        }

        Protect(image);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        if (damage == 2)
        {
            Assert.Throws<NotSupportedException>(() => fs.FileExists("file/a"));
        }
        else
        {
            Assert.Throws<IOException>(() => fs.FileExists("file/a"));
        }
    }

    [Fact]
    public void NameListingDoesNotReadExternalAttributesOrChildMetadata()
    {
        var image = Image();
        Put(Record(image), 104, 27);
        Put(Record(image), 28, 2);
        Protect(image);
        Record(image, 12)[0] ^= 1;
        using var raw = new IndirectFileReadTest.LimitedImage(image) { StopAt = 27 * Block };
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(new[] { "a", "b", "c" }, fs.GetFileSystemEntries("file").Select(Path.GetFileName));
        Assert.Empty(fs.PathToClusters("alias"));
        Assert.Throws<IOException>(() => fs.FileExists("file/c"));
        Assert.ThrowsAny<IOException>(() => fs.GetExtendedAttributeNamesNoFollow("file"));
        Assert.Equal(12, fs.GetRawDirectoryEntries(["file"u8.ToArray()]).Last().Inode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IndexWithoutDirectoryIndexPreservesExistingHeaderChecks(bool checksum)
    {
        var image = Image(checksum: checksum, index: true);
        image[Block + 92] &= 0xdf;
        if (checksum)
        {
            SuperBlockChecksumTest.UpdateChecksum(image.AsSpan(Block, Block));
        }

        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        if (checksum)
        {
            Assert.Throws<IOException>(() => fs.DirectoryExists("file"));
        }
        else
        {
            Assert.True(fs.FileExists("file/c"));
            Assert.Throws<IOException>(() => fs.GetFileSystemEntries("alias").ToArray());
        }
    }

    private static void AddLink(byte[] image, string target)
    {
        var link = Record(image, 13);
        Record(image, 12).CopyTo(link);
        BinaryPrimitives.WriteUInt16LittleEndian(link, 0xa1ff);
        Put(link, 4, (uint)target.Length);
        Put(link, 28, 0);
        link.Slice(40, 60).Clear();
        Encoding.ASCII.GetBytes(target).CopyTo(link[40..]);
        InodeChecksumTest.UpdateChecksum(link, 13, Seed);
        Entry(Record(image)[Tail..], 12, "c"u8, 13);
        Protect(image);
    }

    [Fact]
    public void LinkToParentCannotReenterTheInlineDirectory()
    {
        var image = Image();
        AddLink(image, ".");
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(".", fs.ReadLink("alias/c"));
        Assert.Throws<IOException>(() => fs.GetFileSystemEntries("", "*", SearchOption.AllDirectories).ToArray());
        Assert.True(fs.FileExists("file/a"));
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, "../other")]
    [InlineData(false, "/other")]
    [InlineData(false, "absent")]
    public void RecursiveSearchMatchesSuccessiveListingsWithWarmAlias(bool damaged, string target)
    {
        var image = Image();
        if (target.Length != 0)
        {
            AddLink(image, target);
        }

        if (damaged)
        {
            Record(image)[72] = 252;
            Protect(image);
        }

        foreach (var pattern in new[] { "*", "file", "c", "absent" })
        {
            foreach (var (dirs, files) in new[] { (true, false), (false, true), (true, true) })
            {
                using var original = new MemoryStream(image, writable: false);
                using var reference = new ExtFileSystem(original);
                using var raw = new MemoryStream(image, writable: false);
                using var fs = new ExtFileSystem(raw);
                Assert.True(fs.FileExists("alias/a"));
                var results = (dirs, files) switch
                {
                    (true, false) => fs.GetDirectories("", pattern, SearchOption.AllDirectories),
                    (false, true) => fs.GetFiles("", pattern, SearchOption.AllDirectories),
                    _ => fs.GetFileSystemEntries("", pattern, SearchOption.AllDirectories)
                };
                if (dirs && pattern == "file")
                {
                    using var partial = results.GetEnumerator();
                    Assert.True(partial.MoveNext());
                    Assert.Equal("file", Path.GetFileName(partial.Current));
                }

                var expected = new List<string>();
                var actual = new List<string>();
                var walk = DirectoryChecksumTest.Walk(reference, "", pattern, dirs, files);
                if (damaged)
                {
                    var error = Assert.Throws<IOException>(() => expected.AddRange(walk));
                    Assert.Equal(error.Message, Assert.Throws<IOException>(() => actual.AddRange(results)).Message);
                }
                else
                {
                    expected.AddRange(walk);
                    actual.AddRange(results);
                }

                Assert.Equal(expected, actual);
            }
        }
    }
}