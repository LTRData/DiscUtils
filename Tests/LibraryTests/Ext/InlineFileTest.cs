using DiscUtils;
using DiscUtils.Ext;
using DiscUtils.Streams;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LibraryTests.Ext;

/// <summary>Exercise resident content through a mapped root with the volume feature cleared.</summary>
public class InlineFileTest
{
    private const int Block = 1024;
    private const uint Seed = 0x12345678;
    private const int Size = 256;
    private const uint Inline = 0x10000000;

    private static Span<byte> Record(byte[] image, int number = 11)
        => image.AsSpan((4 * Block) + ((number - 1) * Size), Size);

    private static void Put(Span<byte> data, int offset, uint value)
        => BinaryPrimitives.WriteUInt32LittleEndian(data[offset..], value);

    private static byte[] Image(ReadOnlySpan<byte> bytes, bool link = false, bool checksum = true, bool ea = false)
    {
        var image = InodeChecksumTest.CreateImage(Size, 32, checksum, Seed, checksum);
        if (ea)
        {
            var header = image.AsSpan(Block, Block);
            Put(header, 96, checksum ? 0x2402u : 0x402u);
            if (checksum)
            {
                SuperBlockChecksumTest.UpdateChecksum(header);
            }
        }

        var inode = Record(image);
        if (link)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(inode, 0xa1ff);
            var directory = image.AsSpan(24 * Block, Block);
            directory[7] = directory[19] = 7;
            if (checksum)
            {
                DirectoryChecksumTest.Protect(directory, Seed, 2, 0x12340002);
            }
        }

        Put(inode, 4, (uint)bytes.Length);
        Put(inode, 28, 0);
        Put(inode, 32, Inline);
        inode.Slice(40, 60).Fill(0xcc);
        bytes[..Math.Min(bytes.Length, 60)].CopyTo(inode[40..]);
        Put(inode, 160, 0xea020000);
        var tail = Math.Max(0, bytes.Length - 60);
        var offset = (Size - tail) & ~3;
        InodeAttributeTest.Entry(inode[164..], 7, "data"u8, tail == 0 ? ushort.MaxValue : (ushort)(offset - 164), (uint)tail);
        if (tail > 0)
        {
            bytes[60..].CopyTo(inode[offset..]);
        }

        if (checksum)
        {
            InodeChecksumTest.UpdateChecksum(inode, 11, Seed);
        }

        return image;
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(59, true)]
    [InlineData(60, false)]
    [InlineData(61, true)]
    [InlineData(127, false)]
    [InlineData(128, true)]
    public async Task ResidentBytesAreDenseAndIndependentOfTheSource(int length, bool checksum)
    {
        var expected = Enumerable.Range(0, length).Select(i => (byte)(i * 13)).ToArray();
        var image = Image(expected, checksum: checksum);
        var original = image.ToArray();
        using var raw = new IndirectFileReadTest.LimitedImage(image) { Maximum = 3 };
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(expected, fs.ReadAllBytes("file"));
        Assert.Empty(fs.PathToExtents("alias"));
        Assert.Empty(fs.PathToClusters("file"));
        using var first = fs.OpenRawFile(["alias"u8.ToArray()]);
        using var second = fs.OpenFile("file", FileMode.Open, FileAccess.Read);
        Assert.False(first.CanWrite);
        Assert.Equal(length, first.Length);
        raw.Seeks = 0;
        if (length == 0)
        {
            Assert.Empty(first.Extents);
        }
        else
        {
            Assert.Equal(new StreamExtent(0, length), Assert.Single(first.Extents));
            Assert.Equal(new StreamExtent(length - 1, 1), Assert.Single(first.GetExtentsInRange(length - 1, long.MaxValue)));
        }

        Assert.Empty(first.GetExtentsInRange(length, long.MaxValue));
        Assert.Empty(first.GetExtentsInRange(0, 0));
        Assert.Empty(second.GetExtentsInRange(long.MaxValue, 1));
        foreach (var start in new[] { 0, 58, 59, 60, 61, length, length + 1 })
        {
            var wanted = expected.Skip(start).Take(4).ToArray();
            var bytes = Enumerable.Repeat((byte)0xfd, 6).ToArray();
            first.Position = start;
            Assert.Equal(wanted.Length, await first.ReadAsync(bytes, 1, 4));
            Assert.Equal(start + wanted.Length, first.Position);
            Assert.Equal(wanted, bytes.Skip(1).Take(wanted.Length));
            Assert.Equal(0xfd, bytes[0]);
            Assert.All(bytes.Skip(1 + wanted.Length), value => Assert.Equal(0xfd, value));
            Assert.Equal(0, second.Position);
#if NETCOREAPP
            first.Position = start;
            Assert.Equal(wanted.Length, first.Read(bytes.AsSpan(1, 4)));
            first.Position = start;
            Assert.Equal(wanted.Length, await first.ReadAsync(bytes.AsMemory(1, 4)));
            Assert.Equal(wanted, bytes.Skip(1).Take(wanted.Length));
#endif
        }

        second.Position = (long)int.MaxValue + 1;
        Assert.Equal(-1, second.ReadByte());
        first.Position = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.ReadAsync(new byte[1], 0, 1, new CancellationToken(true)));
        Assert.Equal(0, first.Position);
        Assert.Equal(length == 0 ? -1 : expected[0], first.ReadByte());
        Assert.Equal(0, raw.Seeks);
        Assert.Equal(original, image);
    }

    [Theory]
    [InlineData(4095)]
    [InlineData(4096)]
    [InlineData(4097)]
    [InlineData(5000)]
    [InlineData(8000)]
    public void LargeBodyHasNoReaderPageLimit(int length)
    {
        const int block = 16384;
        const int size = 16384;
        var image = new byte[32 * block];
        var header = SpaceAccountingTests.Header(4, 32, 128, 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(88), size);
        Put(header, 96, 2);
        header.CopyTo(image, Block);
        Put(image, block + 8, 4);
        var root = image.AsSpan((4 * block) + size, size);
        BinaryPrimitives.WriteUInt16LittleEndian(root, 0x41ed);
        BinaryPrimitives.WriteUInt16LittleEndian(root[26..], 2);
        Put(root, 4, block);
        Put(root, 40, 24);
        var directory = image.AsSpan(24 * block, block);
        Put(directory, 0, 11);
        BinaryPrimitives.WriteUInt16LittleEndian(directory[4..], block);
        directory[6] = 4;
        directory[7] = 1;
        "file"u8.CopyTo(directory[8..]);

        var inode = image.AsSpan((4 * block) + (10 * size), size);
        BinaryPrimitives.WriteUInt16LittleEndian(inode, 0x81a4);
        BinaryPrimitives.WriteUInt16LittleEndian(inode[26..], 1);
        Put(inode, 32, Inline);
        Put(inode, 128, 32);
        Put(inode, 160, 0xea020000);
        var expected = Enumerable.Range(0, length).Select(i => (byte)(i % 251)).ToArray();
        Put(inode, 4, (uint)length);
        expected.AsSpan(0, 60).CopyTo(inode[40..]);
        // Place the value after an unrelated entry with nonzero slack.
        InodeAttributeTest.Entry(inode[164..], 1, "x"u8, 48, 1);
        InodeAttributeTest.Entry(inode[184..], 7, "data"u8, 92, (uint)(length - 60));
        inode[212] = 1;
        inode[220..256].Fill(0xee);
        expected.AsSpan(60).CopyTo(inode[256..]);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(expected, fs.ReadAllBytes("file"));
        Assert.Equal(expected.Skip(60), fs.GetExtendedAttributeNoFollow("file", 7, "data"u8.ToArray()));
        Assert.Empty(fs.PathToExtents("file"));
    }

    [Theory]
    [InlineData(61, 0)]
    [InlineData(4096, 0)]
    [InlineData(1, 1)]
    public void ShortStorageCannotSupplyAPrefixOrAHole(int low, int high)
    {
        var image = Image([1, 2, 3]);
        var inode = Record(image);
        Put(inode, 4, (uint)low);
        Put(inode, 108, (uint)high);
        InodeChecksumTest.UpdateChecksum(inode, 11, Seed);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(((long)high << 32) + low, fs.GetFileInfoNoFollow("file").Length);
        Assert.Equal(Array.Empty<byte>(), fs.GetExtendedAttributeNoFollow("alias", 7, "data"u8.ToArray()));
        Assert.Contains("exceeds inline", Assert.Throws<IOException>(() => fs.OpenRawFile(["alias"u8.ToArray()])).Message);
        Assert.Throws<IOException>(() => fs.OpenFile("file", FileMode.Open, FileAccess.Read));
        Assert.Throws<IOException>(() => fs.PathToExtents("file").ToArray());
        Assert.Throws<IOException>(() => fs.PathToClusters("alias").ToArray());
        Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("other"));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(40, 1)]
    [InlineData(28, 2)]
    [InlineData(104, 31)]
    [InlineData(160, 0)]
    [InlineData(4, 1)]
    [InlineData(128, 0)]
    public void MissingMarkerOnlyAllowsTruncatedEmptyFile(int offset, int value)
    {
        var image = Image([], checksum: false);
        var inode = Record(image);
        inode.Slice(40, 60).Clear();
        inode[164..].Clear();
        if (offset != 0)
        {
            Put(inode, offset, (uint)value);
        }

        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        if (offset == 0)
        {
            Assert.Null(fs.GetExtendedAttributeNoFollow("file", 7, "data"u8.ToArray()));
            Assert.Empty(fs.ReadAllBytes("alias"));
            Assert.Empty(fs.PathToExtents("file"));
        }
        else
        {
            Assert.Throws<NotSupportedException>(() => fs.OpenRawFile(["file"u8.ToArray()]));
        }
    }

    [Theory]
    [InlineData(165, 1)]
    [InlineData(180, 68)]
    [InlineData(164, 3)]
    public void MarkerRequiresExactNamespaceAndSuffix(int offset, int value)
    {
        var image = Image([1], checksum: false);
        Record(image)[offset] = (byte)value;
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<NotSupportedException>(() => fs.OpenFile("file", FileMode.Open, FileAccess.Read));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void NonlocalBodyMarkerIsInvalidEvenWithTheFlagClear(bool flag, bool ea)
    {
        var image = Image([42], ea: ea);
        var inode = Record(image);
        Put(inode, 32, flag ? Inline : 0);
        Put(inode, 168, 13);
        Put(inode, 172, 1);
        InodeChecksumTest.UpdateChecksum(inode, 11, Seed);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("file"));
        Assert.Contains("value inode", Assert.Throws<IOException>(() => fs.GetFileInfoNoFollow("alias")).Message);
        Assert.Throws<IOException>(() => fs.GetExtendedAttributeNamesNoFollow("file"));
    }

    [Theory]
    [InlineData(166, 22)]
    [InlineData(166, 23)]
    [InlineData(166, 92)]
    [InlineData(172, 5)]
    [InlineData(180, 0)]
    public void CompleteBodyValidationPrecedesInlineReads(int offset, int value)
    {
        var image = Image(new byte[61]);
        var inode = Record(image);
        inode[offset] = (byte)value;
        InodeChecksumTest.UpdateChecksum(inode, 11, Seed);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("file"));
        Assert.Throws<IOException>(() => fs.GetFileInfoNoFollow("alias"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LocalDataAndExternalShadowRemainIndependent(bool damaged)
    {
        var image = Image(new byte[61]);
        var inode = Record(image);
        Put(inode, 28, 2);
        Put(inode, 104, 31);
        Put(inode, 176, 0x1234);
        InodeAttributeTest.Entry(inode[184..], 1, "x"u8, 84, 1);
        inode[248] = 42;
        InodeChecksumTest.UpdateChecksum(inode, 11, Seed);
        var block = image.AsSpan(31 * Block);
        Put(block, 0, 0xea020000);
        Put(block, 4, 1);
        Put(block, 8, 1);
        InodeAttributeTest.Entry(block[32..], 7, "data"u8, 1020, 1);
        block[1020] = 99;
        ExternalAttributeTest.Protect(block);
        if (damaged)
        {
            block[1020] ^= 1;
        }

        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(new byte[61], fs.ReadAllBytes("file"));
        Assert.Empty(fs.PathToClusters("alias"));
        Assert.Equal(new byte[] { 0 }, fs.GetExtendedAttributeNoFollow("alias", 7, "data"u8.ToArray()));
        if (damaged)
        {
            Assert.Throws<IOException>(() => fs.GetExtendedAttributeNamesNoFollow("file"));
        }
        else
        {
            var names = fs.GetRawExtendedAttributeNamesNoFollow(["alias"u8.ToArray()]);
            Assert.Equal(3, names.Count);
            Assert.Equal(new byte[] { 0 }, fs.GetExtendedAttribute(names[0]));
            Assert.Equal(new byte[] { 42 }, fs.GetExtendedAttribute(names[1]));
            Assert.Equal(new byte[] { 99 }, fs.GetExtendedAttribute(names[2]));
        }

        Assert.Equal(new byte[61], fs.ReadAllBytes("alias"));
    }

    [Theory]
    [InlineData(59, false)]
    [InlineData(60, true)]
    [InlineData(61, false)]
    [InlineData(80, true)]
    [InlineData(128, false)]
    public void LinkHasExactLengthAndPrivateStorage(int size, bool ea)
    {
        var target = new string('s', size);
        var bytes = Encoding.ASCII.GetBytes(target);
        var image = Image(bytes, link: true, ea: ea);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(size, fs.GetFileInfoNoFollow("file").Length);
        Assert.Equal(target, fs.ReadLink("alias"));
        var result = fs.ReadRawLink(["file"u8.ToArray()]);
        Assert.Equal(bytes, result);
        result[0] = 0;
        Assert.Equal(bytes, fs.ReadRawLink(["alias"u8.ToArray()]));
        Assert.Equal(bytes.Skip(60), fs.GetExtendedAttributeNoFollow("file", 7, "data"u8.ToArray()));
        Assert.Throws<NotSupportedException>(() => fs.OpenRawFile(["file"u8.ToArray()]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(59)]
    [InlineData(60)]
    public void InvalidEncodingRemainsRawButNulFailsResidentValidation(int index)
    {
        var bytes = Enumerable.Repeat((byte)'s', 61).ToArray();
        bytes[index] = 255;
        using var raw = new MemoryStream(Image(bytes, link: true), writable: false);
        using var fs = new ExtFileSystem(raw, new FileSystemParameters { FileNameEncoding = new UTF8Encoding(false, true) });
        Assert.Throws<IOException>(() => fs.ReadLink("file"));
        Assert.Equal(bytes, fs.ReadRawLink(["alias"u8.ToArray()]));
        bytes[index] = 0;
        using var bad = new MemoryStream(Image(bytes, link: true), writable: false);
        using var broken = new ExtFileSystem(bad);
        Assert.Throws<IOException>(() => broken.GetFileInfoNoFollow("alias"));
        Assert.Throws<IOException>(() => broken.ReadRawLink(["file"u8.ToArray()]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(61)]
    [InlineData(1024)]
    public void InvalidLinkLengthRefusesMetadata(int size)
    {
        var image = Image(new byte[60], link: true, checksum: false);
        Put(Record(image), 4, (uint)size);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.GetFileInfoNoFollow("file"));
        Assert.Throws<IOException>(() => fs.ReadLink("alias"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ShortEaInodeLinkStillUsesFastTerminator(bool ea, bool terminator)
    {
        var image = Image("other"u8, link: true, checksum: false, ea: ea);
        if (terminator)
        {
            Record(image)[45] = 0;
        }

        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        if (ea && !terminator)
        {
            Assert.Throws<IOException>(() => fs.ReadLink("file"));
        }
        else
        {
            Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("alias"));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DuplicateOrMissingLinkMarkerCannotFallBackToFastLink(bool duplicate)
    {
        var image = Image("other"u8, link: true, checksum: false);
        var inode = Record(image);
        inode[45] = 0;
        if (duplicate)
        {
            InodeAttributeTest.Entry(inode[184..], 7, "data"u8, 0, 0);
        }
        else
        {
            inode[164..].Clear();
        }

        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.GetFileInfoNoFollow("file"));
        Assert.Throws<IOException>(() => fs.ReadLink("alias"));
        Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("other"));
    }

    [Fact]
    public void LocalMarkerAloneDoesNotOverrideTheMap()
    {
        var image = Image([1], checksum: false);
        var inode = Record(image);
        Put(inode, 32, 0);
        inode.Slice(40, 60).Clear();
        Put(inode, 40, 25);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("file"));
        Assert.Single(fs.PathToExtents("alias"));
    }

    [Fact]
    public void ChecksumPrecedesFlagAndContentValidation()
    {
        var image = Image([1]);
        var inode = Record(image);
        Put(inode, 32, Inline | 0x800);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Contains("checksum", Assert.Throws<IOException>(() => fs.GetFileInfoNoFollow("file")).Message);
        InodeChecksumTest.UpdateChecksum(inode, 11, Seed);
        Assert.Throws<NotSupportedException>(() => fs.OpenRawFile(["alias"u8.ToArray()]));
        Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("other"));
    }

    [Theory]
    [InlineData("other", false)]
    [InlineData("/other", false)]
    [InlineData("absent", false)]
    [InlineData("other", true)]
    public void RecursionMatchesTopLevelWalkEvenAfterOpeningAnAlias(string target, bool barrier)
    {
        var image = Image(Encoding.ASCII.GetBytes(target), link: true);
        if (barrier)
        {
            MoveAliasBeyondBarrier(image);
        }

        foreach (var pattern in new[] { "*", "alias", "other", "none" })
        {
            using var raw = new MemoryStream(image, writable: false);
            using var fs = new ExtFileSystem(raw);
            using var referenceStream = new MemoryStream(image, writable: false);
            using var reference = new ExtFileSystem(referenceStream);
            Assert.Equal(target, fs.ReadLink("file"));
            Assert.Equal(target, reference.ReadLink("file"));
            if (barrier)
            {
                Assert.Equal("file", Path.GetFileName(fs.GetFiles("", "*", SearchOption.AllDirectories).First()));
            }

            foreach (var (directories, files) in new[] { (true, false), (false, true), (true, true) })
            {
                var expected = new List<string>();
                var actual = new List<string>();
                var failure = Xunit.Record.Exception(() =>
                    expected.AddRange(DirectoryChecksumTest.Walk(reference, "", pattern, directories, files)));
                var results = (directories, files) switch
                {
                    (true, false) => fs.GetDirectories("", pattern, SearchOption.AllDirectories),
                    (false, true) => fs.GetFiles("", pattern, SearchOption.AllDirectories),
                    _ => fs.GetFileSystemEntries("", pattern, SearchOption.AllDirectories)
                };
                var error = Xunit.Record.Exception(() => actual.AddRange(results));
                Assert.Equal(expected, actual);
                Assert.Equal(failure?.GetType(), error?.GetType());
                if (barrier)
                {
                    Assert.Contains("block 1", Assert.IsType<IOException>(error).Message);
                    Assert.Throws<IOException>(() => fs.ReadLink("alias"));
                }
                else if (target != "absent")
                {
                    Assert.Null(error);
                }
            }
        }
    }

    [Fact]
    public void CyclicInlineTargetCanBeReadWithoutFollowingIt()
    {
        using var raw = new MemoryStream(Image("file"u8, link: true), writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal("file", fs.ReadLink("alias"));
        Assert.Throws<IOException>(() => fs.OpenFile("file", FileMode.Open, FileAccess.Read));
        Assert.Equal("file"u8.ToArray(), fs.ReadRawLink(["file"u8.ToArray()]));
    }

    [Fact]
    public void OverlongStoredValueIsClippedOnlyForContent()
    {
        var image = Image(Enumerable.Repeat((byte)42, 64).ToArray());
        var inode = Record(image);
        Put(inode, 4, 61);
        InodeChecksumTest.UpdateChecksum(inode, 11, Seed);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(Enumerable.Repeat((byte)42, 61), fs.ReadAllBytes("file"));
        var entry = Assert.Single(fs.GetExtendedAttributeNamesNoFollow("alias"));
        Assert.Equal(new byte[] { 42, 42, 42, 42 }, fs.GetExtendedAttribute(entry));
        Assert.Equal(fs.GetExtendedAttribute(entry), Assert.Single(fs.GetRawExtendedAttributesNoFollow(["file"u8.ToArray()])).GetValueBytes());
    }

    // Keep file and other reachable in the first leaf. Both links share inode 11.
    private static void MoveAliasBeyondBarrier(byte[] image)
    {
        var header = image.AsSpan(Block, Block);
        Put(header, 92, 0x20);
        SuperBlockChecksumTest.UpdateChecksum(header);
        var root = Record(image, 2);
        Put(root, 4, 3 * Block);
        Put(root, 44, 27);
        Put(root, 48, 28);
        InodeChecksumTest.UpdateChecksum(root, 2, Seed);
        var first = image.AsSpan(24 * Block, Block);
        var last = image.AsSpan(28 * Block, Block);
        first.Slice(12, 16).CopyTo(last);
        BinaryPrimitives.WriteUInt16LittleEndian(last[4..], Block - 12);
        BinaryPrimitives.WriteUInt16LittleEndian(first[4..], 28);
        DirectoryChecksumTest.Protect(first, Seed, 2, 0x12340002);
        DirectoryChecksumTest.FormerNode(image.AsSpan(27 * Block, Block), generation: 0x12340002);
        DirectoryChecksumTest.Protect(last, Seed, 2, 0x12340002);
    }
}