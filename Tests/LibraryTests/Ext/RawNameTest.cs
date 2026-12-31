using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.Ext;

namespace LibraryTests.Ext;

/// <summary>Exercise the byte namespace without using the display spelling as an oracle.</summary>
public class RawNameTest
{
    private const int Block = 1024;

    /// <summary>Give each name a distinct inode and a two-byte payload identifying its record.</summary>
    internal static byte[] Image(params byte[][] names)
    {
        var image = DirectoryRecordTest.Image(Block);
        var offset = 7 * Block;
        for (var i = 0; i < names.Length; i++)
        {
            var name = names[i];
            var length = i == names.Length - 1 ? (8 * Block) - offset : (name.Length + 11) & ~3;
            var entry = image.AsSpan(offset, length);
            BinaryPrimitives.WriteUInt32LittleEndian(entry, (uint)(11 + i));
            BinaryPrimitives.WriteUInt16LittleEndian(entry[4..], (ushort)length);
            entry[6] = (byte)name.Length;
            entry[7] = 1;
            name.AsSpan().CopyTo(entry[8..]);
            var inode = image.AsSpan((4 * Block) + ((10 + i) * 128), 128);
            BinaryPrimitives.WriteUInt16LittleEndian(inode, 0x81a4);
            BinaryPrimitives.WriteUInt16LittleEndian(inode[26..], 1);
            BinaryPrimitives.WriteUInt32LittleEndian(inode[4..], 2);
            BinaryPrimitives.WriteUInt32LittleEndian(inode[40..], (uint)(8 + i));
            image[(8 + i) * Block] = (byte)(11 + i);
            image[((8 + i) * Block) + 1] = 0xff;
            offset += length;
        }

        return image;
    }

    [Fact]
    public void EncryptedDirectoryRefusesNamesBeforeFoldingOrDecoding()
    {
        var image = Image("file"u8.ToArray(), [0xff]);
        image[Block + 98] |= 2;
        image[Block + 0x27c] = 1;
        image[Block + 0x27e] = 1;
        var root = image.AsSpan((4 * Block) + 128, 128);
        BinaryPrimitives.WriteUInt32LittleEndian(root[32..], 0x40000800);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw, new FileSystemParameters { FileNameEncoding = new UTF8Encoding(false, true) });
        Assert.Throws<NotSupportedException>(() => fs.GetRawFileInfo([[0xff]]));
        Assert.Throws<NotSupportedException>(() => fs.GetFileSystemEntries("").ToArray());
        Assert.Throws<NotSupportedException>(() => fs.FileExists("FILE"));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(Block, false)]
    [InlineData(Block + 1, true)]
    public void EncryptedFileCannotPublishAStream(int size, bool mapFirst)
    {
        var image = Image("file"u8.ToArray(), "other"u8.ToArray());
        var inode = image.AsSpan((4 * Block) + (10 * 128), 128);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[4..], (uint)size);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[32..], 0x800);
        var original = (byte[])image.Clone();
        using var raw = new MemoryStream(image, writable: false);
        for (var pass = 0; pass < 2; pass++)
        {
            using var fs = new ExtFileSystem(raw);
            byte[][] path = ["file"u8.ToArray()];
            Assert.True(fs.FileExists("file"));
            Assert.Equal(size, fs.GetRawFileInfo(path).Length);
            if (mapFirst)
            {
                Assert.Single(fs.PathToExtents("file"));
            }

            Assert.Throws<NotSupportedException>(() => fs.OpenFile("file", FileMode.Open, FileAccess.Read));
            Assert.Throws<NotSupportedException>(() => fs.OpenRawFile(path));
            Assert.Equal(fs.PathToClusters("file").Sum(range => range.Count), fs.GetAllocatedClustersCount("file"));
            Assert.Throws<NotSupportedException>(() => fs.ReadAllBytes("file"));
            Assert.Equal(new byte[] { 12, 0xff }, fs.ReadAllBytes("other"));
        }

        Assert.True(raw.CanRead);
        Assert.Equal(original, image);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisplayCollisionCannotChooseTheWrongFile(bool rawFirst)
    {
        byte[][] names = ["a_b"u8.ToArray(), "a\\b"u8.ToArray(), "a*b"u8.ToArray(), "a?b"u8.ToArray(), "a:b"u8.ToArray()];
        var image = Image(names);
        for (var i = 0; i < names.Length; i++)
        {
            image[(4 * Block) + ((10 + i) * 128) + 2] = (byte)(11 + i);
        }

        using var stream = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(stream);
        if (!rawFirst)
        {
            Assert.Throws<IOException>(() => fs.GetFileLength("a_b"));
        }

        var entries = fs.GetRawDirectoryEntries([]).ToArray();
        Assert.Equal(names.Length, entries.Length);
        for (var i = names.Length - 1; i >= 0; i--)
        {
            var entry = entries[i];
            Assert.Equal(names[i], entry.GetNameBytes());
            entry.GetNameBytes()[0] = 0;
            Assert.Equal(11 + i, entry.Inode);
            var info = fs.GetRawFileInfo([entry.GetNameBytes()]);
            Assert.Equal(entry.Inode, info.UnixInfo.Inode);
            Assert.Equal((uint)(11 + i), info.RawUserId);
            Assert.Equal(info.RawUserId, fs.GetRawFileInfoNoFollow([names[i]]).RawUserId);
            Assert.Equal(2, info.Length);
            info.UnixInfo.Inode = 0;
            Assert.Equal(entry.Inode, fs.GetRawFileInfo([names[i]]).UnixInfo.Inode);
            using var first = fs.OpenRawFile([names[i]]);
            using var second = fs.OpenRawFile([names[i]]);
            Assert.False(first.CanWrite);
            Assert.Equal(11 + i, first.ReadByte());
            Assert.Equal(0, second.Position);
            var buffer = new byte[3];
            Assert.Equal(2, await second.ReadAsync(buffer, 0, 3));
            Assert.Equal(new byte[] { (byte)(11 + i), 255, 0 }, buffer);
            Assert.Equal(1, second.Seek(-1, SeekOrigin.End));
            Assert.Equal(255, second.ReadByte());
            Assert.Equal(-1, second.ReadByte());
        }

        Assert.Throws<IOException>(() => fs.GetFileSystemEntries("").ToArray());
        Assert.Throws<DirectoryNotFoundException>(() => fs.GetRawFileInfo(["a"u8.ToArray(), "b"u8.ToArray()]));
        Assert.Equal(12, fs.GetRawFileInfo(["a\\b"u8.ToArray()]).UnixInfo.Inode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InvalidUtf8AndLiteralReplacementRemainIndependent(bool strict)
    {
        byte[][] names = [[0xfe], [0xff], "\ufffd"u8.ToArray(), "é"u8.ToArray(), "e\u0301"u8.ToArray()];
        using var raw = new MemoryStream(Image(names), writable: false);
        using var fs = new ExtFileSystem(raw, new FileSystemParameters { FileNameEncoding = new UTF8Encoding(false, strict) });
        if (strict)
        {
            Assert.Throws<DecoderFallbackException>(() => fs.GetFileSystemEntries("").ToArray());
        }
        else
        {
            Assert.Throws<IOException>(() => fs.GetFileSystemEntries("").ToArray());
        }

        for (var i = 0; i < names.Length; i++)
        {
            Assert.Equal(11 + i, fs.GetRawFileInfo([names[i]]).UnixInfo.Inode);
        }

        Assert.Equal(names, fs.GetRawDirectoryEntries([]).Select(e => e.GetNameBytes()).ToArray());
        Assert.Throws<FileNotFoundException>(() => fs.OpenRawFile([[0xfd]]));
    }

    [Fact]
    public void EveryLegalByteRoundTripsThroughFactory()
    {
        var bytes = Enumerable.Range(1, 255).Where(i => i != '/').Select(i => (byte)i).ToArray();
        byte[][] names = [bytes, [.. bytes, 255], "A"u8.ToArray(), "a"u8.ToArray(), "C:\\path. "u8.ToArray(), "\\\\host"u8.ToArray()];
        using var raw = new MemoryStream(Image(names), writable: false);
        DiscUtils.Ext.Formats.Register();
        var factory = FileSystemManager.DetectFileSystems(raw).Single(info => info.Name == "ext");
        using (var fs = Assert.IsType<ExtFileSystem>(factory.Open(raw)))
        {
            var listing = fs.GetRawDirectoryEntries([]);
            Assert.Equal(names, listing.Select(e => e.GetNameBytes()).ToArray());
            foreach (var entry in listing)
            {
                Assert.Equal(entry.Inode, fs.GetRawFileInfo([entry.GetNameBytes()]).UnixInfo.Inode);
            }
        }

        Assert.True(raw.CanRead);
    }

    [Fact]
    public void InvalidComponentFailsBeforeMissingAncestorOrEnumeration()
    {
        using var raw = new MemoryStream(Image([1]), writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<ArgumentNullException>(() => fs.GetRawFileInfo(null!));
        foreach (var invalid in new byte[][] { null!, [], new byte[256], [0], [1, 0], [47], [46], [46, 46] })
        {
            byte[][] path = [[2], invalid];
            Assert.Contains("component 1", Assert.Throws<ArgumentException>(() => fs.GetRawDirectoryEntries(path)).Message);
            Assert.Throws<ArgumentException>(() => fs.GetRawFileInfo(path));
            Assert.Throws<ArgumentException>(() => fs.OpenRawFile(path));
        }

        Assert.Equal(2, fs.GetRawFileInfo([]).UnixInfo.Inode);
        Assert.Throws<UnauthorizedAccessException>(() => fs.OpenRawFile([]));
        Assert.Throws<DirectoryNotFoundException>(() => fs.GetRawDirectoryEntries([[1]]));
        Assert.Throws<DirectoryNotFoundException>(() => fs.GetRawDirectoryEntries([[2]]));
        Assert.Throws<FileNotFoundException>(() => fs.GetRawFileInfo([[2]]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExactDuplicatesFailEvenForOneInode(bool sameInode)
    {
        var image = Image([0xff], [0xff]);
        if (sameInode)
        {
            image[(7 * Block) + 12] = 11;
        }

        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Contains("FF", Assert.Throws<IOException>(() => fs.GetRawFileInfo([[0xff]])).Message);
        Assert.Throws<IOException>(() => fs.GetRawDirectoryEntries([]).First());
    }
}