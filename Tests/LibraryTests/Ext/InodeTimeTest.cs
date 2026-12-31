using DiscUtils.Ext;
using System;
using System.Buffers.Binary;
using System.IO;

namespace LibraryTests.Ext;

public class InodeTimeTest
{
    private const int Block = 1024;
    private const int Table = 4 * Block;
    private const int FileOffset = Table + (10 * 256);
    private static readonly DateTime Epoch = new(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(128, 0)]
    [InlineData(256, 0)]
    [InlineData(256, 4)]
    [InlineData(256, 8)]
    [InlineData(256, 12)]
    [InlineData(256, 16)]
    [InlineData(256, 20)]
    [InlineData(256, 24)]
    [InlineData(256, 32)]
    [InlineData(256, 128)]
    public void EachFieldRequiresItsOwnDeclaredSpace(int inodeSize, int extraSize)
    {
        var image = Image(inodeSize);
        var offset = Table + (10 * inodeSize);
        Put(image, offset + 8, -1);
        Put(image, offset + 12, -2);
        Put(image, offset + 16, -3);
        // Deliberately write plausible values past the declared fields, even in the next inode.
        Put(image, offset + 128, inodeSize == 128 ? 24 : extraSize);
        Put(image, offset + 132, 401);
        Put(image, offset + 136, 802);
        Put(image, offset + 140, 1203);
        Put(image, offset + 144, 0);
        Put(image, offset + 148, 1601);

        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var change = extraSize >= 8 ? Utc(4294967294, 1) : Utc(-2);
        var birth = extraSize >= 24 ? Utc(4294967296, 4) : Epoch;
        var metadata = fs.GetFileInfoNoFollow("file");
        Check(change, metadata.ChangeTimeUtc);
        Assert.Equal(extraSize >= 20 ? birth : (DateTime?)null, metadata.BirthTimeUtc);
        Check(extraSize >= 20 ? birth : change, metadata.CreationTimeUtc);
        Check(metadata.CreationTimeUtc, fs.GetCreationTimeUtc("file"));
        Check(extraSize >= 12 ? Utc(8589934589, 2) : Utc(-3), fs.GetLastWriteTimeUtc("file"));
        Check(extraSize >= 16 ? Utc(12884901887, 3) : Utc(-1), fs.GetLastAccessTimeUtc("file"));
    }

    [Theory]
    [InlineData(int.MinValue, 0, -2147483648L)]
    [InlineData(-1, 0, -1L)]
    [InlineData(int.MaxValue, 0, 2147483647L)]
    [InlineData(int.MinValue, 1, 2147483648L)]
    [InlineData(0, 1, 4294967296L)]
    [InlineData(int.MinValue, 2, 6442450944L)]
    [InlineData(0, 2, 8589934592L)]
    [InlineData(-1, 3, 12884901887L)]
    [InlineData(int.MaxValue, 3, 15032385535L)]
    public void SignedSecondsAndEpochs(int low, int epoch, long expected)
    {
        var image = Image(256);
        SetTimes(image, FileOffset, low, epoch);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var metadata = fs.GetRawFileInfo(["file"u8.ToArray()]);
        Check(Utc(expected), metadata.ChangeTimeUtc);
        Check(Utc(expected), Assert.IsType<DateTime>(metadata.BirthTimeUtc));
        Check(Utc(expected), fs.GetCreationTimeUtc("file"));
        Check(Utc(expected), fs.GetLastAccessTimeUtc("file"));
        Check(Utc(expected), fs.GetLastWriteTimeUtc("file"));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(99, 0)]
    [InlineData(100, 1)]
    [InlineData(101, 1)]
    [InlineData(199, 1)]
    [InlineData(999999999, 9999999)]
    [InlineData(1000000000, 10000000)]
    [InlineData(1073741823, 10737418)] // TIME-021
    public void FractionTruncatesWithinTheSignedSecond(int nanoseconds, int ticks)
    {
        var image = Image(256);
        SetTimes(image, FileOffset, -1, nanoseconds << 2);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var metadata = fs.GetRawFileInfoNoFollow(["file"u8.ToArray()]);
        Check(Utc(-1, ticks), metadata.ChangeTimeUtc);
        Check(Utc(-1, ticks), Assert.IsType<DateTime>(metadata.BirthTimeUtc));
        var file = fs.GetFileInfo("file");
        Check(Utc(-1, ticks), file.CreationTimeUtc);
        Check(Utc(-1, ticks), file.LastWriteTimeUtc);
        Check(Utc(-1, ticks), file.LastAccessTimeUtc);
    }

    [Theory]
    [InlineData("", 2)]
    [InlineData("file", 11)]
    [InlineData("dir", 12)]
    public void MetadataChangesDoNotMoveBirthTime(string path, int number)
    {
        var image = Image(256);
        var offset = Table + ((number - 1) * 256);
        SetTimes(image, offset, 0, 0);
        Put(image, offset + 8, 1);
        Put(image, offset + 16, 2);
        for (var i = 0; i < 2; i++)
        {
            Put(image, offset + 12, 100 + i);
            Put(image, offset + 132, 400 + i);
            image[offset] ^= 1; // Change a permission bit without changing the file type.
            using var raw = new MemoryStream(image, writable: false);
            using var fs = new ExtFileSystem(raw);
            var metadata = fs.GetFileInfoNoFollow(path);
            Check(Utc(100 + i + ((long)i << 32), 1), metadata.ChangeTimeUtc);
            Check(Epoch, Assert.IsType<DateTime>(metadata.BirthTimeUtc));
            Check(Epoch, fs.GetCreationTimeUtc(path));
            Check(Utc(1), fs.GetLastAccessTimeUtc(path));
            Check(Utc(2), fs.GetLastWriteTimeUtc(path));
            Check(Epoch, number == 11 ? fs.GetFileInfo(path).CreationTimeUtc : fs.GetDirectoryInfo(path).CreationTimeUtc);
        }
    }

    [Theory]
    [InlineData(128, 6)] // INV-INODES-001
    [InlineData(128, 132)]
    [InlineData(32, 0x200000)] // Attribute value inode
    public void InvalidInodeDoesNotExposeTimeOrBlockSibling(int field, int value)
    {
        var image = Image(256);
        Put(image, FileOffset + field, value);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.GetFileInfoNoFollow("file"));
        Assert.Throws<IOException>(() => fs.GetCreationTimeUtc("file"));
        Check(Epoch, fs.GetLastAccessTimeUtc("dir"));
        Assert.Throws<IOException>(() => fs.GetLastWriteTimeUtc("file"));
    }

    [Theory]
    [InlineData(0u, 65534u)]
    [InlineData(65535u, 65536u)]
    [InlineData(0x7fffffffu, 0x80000000u)]
    [InlineData(0x8000ffffu, 0xffff0000u)]
    [InlineData(uint.MaxValue, uint.MaxValue)]
    public void StoredIdsSurviveMutationAndDisposal(uint user, uint group)
    {
        var image = Image(256);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(FileOffset + 2), unchecked((ushort)user));
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(FileOffset + 24), unchecked((ushort)group));
        Put(image, FileOffset + 120, unchecked((int)((user >> 16) | (group & 0xffff0000))));
        ExtFileMetadata metadata;
        using (var raw = new MemoryStream(image, writable: false))
        using (var fs = new ExtFileSystem(raw))
        {
            metadata = fs.GetFileInfoNoFollow("file");
            Assert.Equal(unchecked((int)user), metadata.UnixInfo.UserId);
            Assert.Equal(unchecked((int)group), metadata.UnixInfo.GroupId);
            metadata.UnixInfo.UserId = 1;
            metadata.UnixInfo.GroupId = 2;
            Assert.Throws<FileNotFoundException>(() => fs.GetFileInfoNoFollow("missing"));
            var exact = fs.GetRawFileInfo(["file"u8.ToArray()]);
            Assert.Equal(user, exact.RawUserId);
            Assert.Equal(group, exact.RawGroupId);
        }

        Assert.Equal(user, metadata.RawUserId);
        Assert.Equal(group, metadata.RawGroupId);
    }

    private static DateTime Utc(long seconds, int ticks = 0)
        => Epoch.AddTicks((seconds * TimeSpan.TicksPerSecond) + ticks);

    private static void Check(DateTime expected, DateTime actual)
    {
        Assert.Equal(DateTimeKind.Utc, actual.Kind);
        Assert.Equal(expected, actual);
    }

    private static void SetTimes(byte[] image, int offset, int low, int extra)
    {
        Put(image, offset + 128, 24);
        Put(image, offset + 12, low);
        Put(image, offset + 132, extra);
        Put(image, offset + 8, low);
        Put(image, offset + 16, low);
        Put(image, offset + 144, low);
        Put(image, offset + 136, extra);
        Put(image, offset + 140, extra);
        Put(image, offset + 148, extra);
    }

    // One group with a root directory at block 10 and two named inodes.
    internal static byte[] Image(int inodeSize)
    {
        var image = new byte[16 * Block];
        Put(image, Block, 16);
        Put(image, Block + 4, 16);
        Put(image, Block + 20, 1);
        Put(image, Block + 32, 8192);
        Put(image, Block + 36, 8192);
        Put(image, Block + 40, 16);
        Put(image, Block + 56, 0xef53);
        Put(image, Block + 76, 1);
        Put(image, Block + 84, 11); // s_first_ino
        Put(image, Block + 88, inodeSize);
        Put(image, Block + 96, 2);
        Put(image, (2 * Block) + 8, Table / Block);
        var root = Table + inodeSize;
        Put(image, root, 0x41ed);
        image[root + 26] = 2;
        Put(image, root + 4, Block);
        Put(image, root + 40, 10);
        Put(image, Table + (10 * inodeSize), 0x81a4);
        image[Table + (10 * inodeSize) + 26] = 1;
        Put(image, Table + (11 * inodeSize), 0x41ed);
        image[Table + (11 * inodeSize) + 26] = 2;
        var entry = 10 * Block;
        Put(image, entry, 11);
        Put(image, entry + 4, 0x0104000c);
        "file"u8.CopyTo(image.AsSpan(entry + 8));
        Put(image, entry + 12, 12);
        Put(image, entry + 16, 0x02030000 | (Block - 12));
        "dir"u8.CopyTo(image.AsSpan(entry + 20));
        return image;
    }

    private static void Put(byte[] image, int offset, int value)
        => BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(offset), value);
}