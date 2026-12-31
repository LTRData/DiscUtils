using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using DiscUtils;
using DiscUtils.Ext;
using static LibraryTests.Ext.DirectoryRecordTest;

namespace LibraryTests.Ext;

/// <summary>Separate final inode access, reading the stored value and following the target.</summary>
public class SymbolicLinkTest
{
    private const int Block = 4096;
    private const int Inode = (4 * Block) + (13 * 128);
    private const int RootData = 7 * 1024;

    private static byte[][] Parts(string path) => path.Split('/').Select(Encoding.UTF8.GetBytes).ToArray();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EncryptedLinkNeverInterpretsAPlainLookingTarget(bool slow)
    {
        var image = LinkImage("file", slow, false);
        image[Inode + 33] |= 8;
        using var raw = new LinkStream(image);
        using var fs = new ExtFileSystem(raw);
        var path = Parts("link");
        Assert.Throws<NotSupportedException>(() => fs.GetFileInfoNoFollow("link"));
        Assert.Throws<NotSupportedException>(() => fs.GetRawFileInfoNoFollow(path));
        Assert.Throws<NotSupportedException>(() => fs.ReadLink("link"));
        Assert.Throws<NotSupportedException>(() => fs.ReadRawLink(path));
        Assert.Throws<NotSupportedException>(() => fs.GetUnixFileInfo("link"));
        Assert.Throws<NotSupportedException>(() => fs.OpenRawFile(path));
        Assert.Empty(fs.GetRawExtendedAttributeNamesNoFollow(path));
        Assert.Equal(0, raw.DataReads);
        Assert.Equal(0, raw.ReferentReads);
        Assert.True(fs.FileExists("file"));
    }

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(4, true, true)]
    [InlineData(59, false, true)]
    [InlineData(60, true, false)]
    [InlineData(100, true, true)]
    [InlineData(4095, true, false)]
    public void MetadataAndTargetRemainIndependent(int size, bool slow, bool ea)
    {
        var target = new string('x', size);
        var image = LinkImage(target, slow, ea);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(Inode + 12), 17);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(Inode + 2), 123);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(Inode + 24), 456);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(Inode + 16), 31);
        using var stream = new MemoryStream(image, writable: false);
        using (var fs = new ExtFileSystem(stream))
        {
            var path = Parts("link");
            Assert.False(fs.GetFileInfo("link").Exists);
            var info = fs.GetFileInfoNoFollow("/link");
            Assert.Equal(14, info.UnixInfo.Inode);
            Assert.Equal(UnixFileType.Link, info.UnixInfo.FileType);
            Assert.Equal(511, (int)info.UnixInfo.Permissions);
            Assert.Equal(123u, info.RawUserId);
            Assert.Equal(456u, info.RawGroupId);
            Assert.Null(info.BirthTimeUtc);
            Assert.Equal(new DateTime(1970, 1, 1, 0, 0, 17, DateTimeKind.Utc), info.ChangeTimeUtc);
            Assert.Equal(123, info.UnixInfo.UserId);
            Assert.Equal(456, info.UnixInfo.GroupId);
            Assert.Equal(1, info.UnixInfo.LinkCount);
            Assert.Equal(new DateTime(1970, 1, 1, 0, 0, 31, DateTimeKind.Utc), info.LastWriteTimeUtc);
            info.UnixInfo.Inode = 0;
            var exact = fs.GetRawFileInfoNoFollow(path);
            Assert.Equal(info.ChangeTimeUtc, exact.ChangeTimeUtc);
            Assert.Equal(info.RawUserId, exact.RawUserId);
            Assert.Equal(14, exact.UnixInfo.Inode);
            Assert.Equal(size, exact.Length);
            fs.ReadRawLink(path)[0] = 0;
            Assert.Equal(Encoding.ASCII.GetBytes(target), fs.ReadRawLink(path));
            Assert.Equal(target, fs.ReadLink("link"));
            Assert.Throws<FileNotFoundException>(() => fs.GetUnixFileInfo("link"));
            Assert.True(fs.FileExists("file"));
        }

        Assert.True(stream.CanRead);
    }

    [Theory]
    [InlineData("link")]
    [InlineData("file")]
    [InlineData("/")]
    [InlineData("//a/../b/")]
    public void FinalLinkDoesNotRequireReferent(string target)
    {
        var image = LinkImage(target, false, false);
        image[(4 * Block) + (10 * 128) + 1] = 0;
        using var stream = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(stream);
        Assert.Throws<IOException>(() => fs.GetUnixFileInfo("file"));
        Assert.Equal(target, fs.ReadLink("link"));
        Assert.Equal(14, fs.GetRawFileInfoNoFollow(Parts("link")).UnixInfo.Inode);
        Assert.Equal(Encoding.ASCII.GetBytes(target), fs.ReadRawLink(Parts("link")));
    }

    private sealed class LinkStream(byte[] image) : MemoryStream(image, writable: false)
    {
        internal int DataReads { get; private set; }
        internal int ReferentReads { get; private set; }

        public override long Position
        {
            get => base.Position;
            set
            {
                if (value == 8 * Block)
                {
                    DataReads++;
                }

                if (value == (4 * Block) + (10 * 128))
                {
                    ReferentReads++;
                }

                base.Position = value;
            }
        }
    }

    [Fact]
    public void MetadataAndReadLinkNeverLoadTheReferent()
    {
        using var stream = new LinkStream(LinkImage("file", true, true));
        using var fs = new ExtFileSystem(stream);
        Assert.Equal(14, fs.GetFileInfoNoFollow("link").UnixInfo.Inode);
        Assert.Equal(14, fs.GetRawFileInfoNoFollow(Parts("link")).UnixInfo.Inode);
        Assert.Equal(0, stream.DataReads);
        Assert.Equal("file", fs.ReadLink("link"));
        Assert.True(stream.DataReads > 0);
        Assert.Equal(0, stream.ReferentReads);
        Assert.True(fs.FileExists("link"));
        Assert.True(stream.ReferentReads > 0);
    }

    [Fact]
    public void ReservedSlowLinkMappingFailsBeforeFollowingTarget()
    {
        var image = LinkImage("file", true, false);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(Inode + 40), 4);
        using var stream = new LinkStream(image);
        using var fs = new ExtFileSystem(stream);
        Assert.Contains("reserved metadata", Assert.Throws<IOException>(() => fs.GetFileInfoNoFollow("link")).Message);
        Assert.Throws<IOException>(() => fs.GetRawFileInfoNoFollow(Parts("link")));
        Assert.Throws<IOException>(() => fs.ReadRawLink(Parts("link")));
        Assert.Throws<IOException>(() => fs.OpenFile("link", FileMode.Open, FileAccess.Read));
        Assert.Equal(0, stream.DataReads);
        Assert.Equal(0, stream.ReferentReads);
    }

    [Fact]
    public void SlowTargetRequiresAllDeclaredBytes()
    {
        var image = LinkImage("file", true, false);
        using var stream = new MemoryStream(image);
        using var fs = new ExtFileSystem(stream);
        // Keep the declared volume length intact during mount, then simulate a short backing read.
        stream.SetLength((8 * Block) + 3);
        Assert.Equal(4, fs.GetFileInfoNoFollow("link").Length);
        Assert.ThrowsAny<IOException>(() => fs.ReadLink("link"));
        Assert.ThrowsAny<IOException>(() => fs.ReadRawLink(Parts("link")));
        Assert.True(fs.FileExists("file"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(32769)]
    public void EmptyAndUnwrittenMappingsCannotSupplyTargets(int length)
    {
        var image = LinkImage("file", true, false);
        var inode = image.AsSpan(Inode);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[32..], 0x80000);
        BinaryPrimitives.WriteUInt16LittleEndian(inode[40..], 0xf30a);
        BinaryPrimitives.WriteUInt16LittleEndian(inode[42..], (ushort)(length == 0 ? 0 : 1));
        BinaryPrimitives.WriteUInt16LittleEndian(inode[44..], 4);
        BinaryPrimitives.WriteUInt16LittleEndian(inode[56..], (ushort)length);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[60..], 8);
        using var stream = new LinkStream(image);
        using var fs = new ExtFileSystem(stream);
        Assert.Equal(4, fs.GetFileInfoNoFollow("link").Length);
        Assert.Throws<IOException>(() => fs.ReadRawLink(Parts("link")));
        Assert.Equal(0, stream.DataReads);
    }

    [Fact]
    public void OverlongTargetComponentIsDataUntilTraversed()
    {
        var target = new string('x', 256);
        using var stream = new MemoryStream(LinkImage(target, true, false), writable: false);
        using var fs = new ExtFileSystem(stream);
        Assert.Equal(target, fs.ReadLink("link"));
        Assert.Throws<IOException>(() => fs.GetRawFileInfoNoFollow(Parts("link/file")));
        Assert.Equal(256, fs.ReadRawLink(Parts("link")).Length);
    }

    [Fact]
    public void LegacyEncodingOnlyAffectsText()
    {
        var image = LinkImage("x", false, false);
        image[Inode + 40] = 0xff;
        using var stream = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(stream, new FileSystemParameters
        {
            FileNameEncoding = DiscUtils.Streams.EncodingUtilities.GetLatin1Encoding()
        });
        Assert.Equal("ÿ", fs.ReadLink("link"));
        Assert.Equal(new byte[] { 255 }, fs.ReadRawLink(Parts("link")));
    }

    [Fact]
    public void CycleOnlyFailsWhenFollowed()
    {
        var image = TreeImage();
        Entry(image, RootData + 12, 14, 7, "a", 12);
        Entry(image, RootData + 24, 15, 7, "b");
        Link(image, 14, "b");
        Link(image, 15, "a");
        using var stream = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(stream);
        Assert.Equal("b", fs.ReadLink("a"));
        Assert.Throws<IOException>(() => fs.ReadLink("a/b"));
        Assert.Throws<IOException>(() => fs.ReadRawLink(Parts("b/a")));
        Assert.Equal("a"u8.ToArray(), fs.ReadRawLink(Parts("b")));
    }

    [Fact]
    public void PrefixAndFinalFailuresAreDistinct()
    {
        using var stream = new MemoryStream(LinkImage("file", false, false), writable: false);
        using var fs = new ExtFileSystem(stream);
        Assert.Throws<ArgumentNullException>(() => fs.ReadLink(null!));
        Assert.Throws<ArgumentNullException>(() => fs.GetRawFileInfoNoFollow(null!));
        Assert.Throws<ArgumentException>(() => fs.ReadRawLink(["absent"u8.ToArray(), [0]]));
        Assert.Throws<ArgumentException>(() => fs.GetRawFileInfoNoFollow([".."u8.ToArray()]));
        Assert.Throws<FileNotFoundException>(() => fs.ReadLink("absent"));
        Assert.Throws<FileNotFoundException>(() => fs.GetRawFileInfoNoFollow(Parts("absent")));
        Assert.Throws<DirectoryNotFoundException>(() => fs.ReadLink("absent/file"));
        Assert.Throws<DirectoryNotFoundException>(() => fs.ReadRawLink(Parts("link/file")));
        Assert.Throws<DirectoryNotFoundException>(() => fs.GetFileInfoNoFollow("link/"));
        Assert.Throws<IOException>(() => fs.ReadLink("file"));
        Assert.Throws<IOException>(() => fs.ReadRawLink([]));
        Assert.Equal(2, fs.GetFileInfoNoFollow("").UnixInfo.Inode);
        Assert.Equal(2, fs.GetRawFileInfoNoFollow([]).UnixInfo.Inode);
        Assert.Equal(11, fs.GetFileInfoNoFollow("file").UnixInfo.Inode);
        Assert.Equal(11, fs.GetUnixFileInfo("link").Inode);
        Assert.Equal(14, fs.GetFileInfoNoFollow("link").UnixInfo.Inode);
        Assert.Throws<NotSupportedException>(() => fs.GetRawFileInfo(Parts("link")));
    }

    [Theory]
    [InlineData(39)]
    [InlineData(40)]
    [InlineData(41)]
    public void AbsoluteNestedTargetsShareTheWholePrefixBudget(int count)
    {
        var image = TreeImage();
        Entry(image, RootData + 12, 14, 7, "a", 12);
        Entry(image, RootData + 24, 15, 7, "b");
        Link(image, 14, "/b");
        Link(image, 15, "/");
        var prefix = string.Concat(Enumerable.Repeat("a/", count / 2)) + (count % 2 == 0 ? "" : "b/");
        var path = prefix + "a";
        using var stream = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(stream);
        if (count > 40)
        {
            Assert.Throws<IOException>(() => fs.ReadLink(path));
            Assert.Throws<IOException>(() => fs.GetRawFileInfoNoFollow(Parts(path)));
        }
        else
        {
            Assert.Equal("/b", fs.ReadLink(path));
            Assert.Equal(14, fs.GetRawFileInfoNoFollow(Parts(path)).UnixInfo.Inode);
            Assert.Equal("/b"u8.ToArray(), fs.ReadRawLink(Parts(path)));
        }

        Assert.Equal(2, fs.GetFileInfoNoFollow("a/").UnixInfo.Inode);
    }

    [Fact]
    public void RelativeAliasUsesItsOwnParent()
    {
        var image = TreeImage();
        Entry(image, RootData + 12, 12, 2, "one", 12);
        Entry(image, RootData + 24, 14, 7, "alias", 16);
        Entry(image, RootData + 40, 15, 7, "jump");
        Entry(image, 8192, 13, 2, "sub", 12);
        Entry(image, 8192 + 12, 14, 7, "alias");
        Link(image, 14, ".");
        Link(image, 15, "../../one//./sub/../alias");
        using var stream = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(stream);
        Assert.Equal(12, fs.GetFileInfoNoFollow("alias/one").UnixInfo.Inode);
        Assert.Equal(13, fs.GetRawFileInfoNoFollow(Parts("one/alias/sub")).UnixInfo.Inode);
        Assert.Equal(11, fs.GetFileInfoNoFollow("jump/sub/file").UnixInfo.Inode);
        Assert.Equal(11, fs.GetRawFileInfoNoFollow(Parts("jump/sub/file")).UnixInfo.Inode);
        Assert.Throws<DirectoryNotFoundException>(() => fs.ReadRawLink(Parts("alias/sub/alias")));
        Assert.Equal(".", fs.ReadLink("one/alias"));
    }

    [Theory]
    [InlineData(255)]
    [InlineData(92)]
    [InlineData(42)]
    [InlineData(58)]
    public void IntermediateByteTargetIsNeverDecodedOrSplitByHost(int value)
    {
        var image = TreeImage();
        Entry(image, RootData + 12, 12, 2, "x", 12);
        image[RootData + 20] = (byte)value;
        Entry(image, RootData + 24, 14, 7, "go");
        Link(image, 14, "x");
        image[4096 + (13 * 128) + 40] = (byte)value;
        using var stream = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(stream, new FileSystemParameters { FileNameEncoding = new UTF8Encoding(false, true) });
        Assert.Equal(new byte[] { (byte)value }, fs.ReadRawLink(Parts("go")));
        Assert.Equal(11, fs.GetRawFileInfoNoFollow(Parts("go/sub/file")).UnixInfo.Inode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DecodingAndResidentValidationHaveDifferentBoundaries(bool slow)
    {
        var image = LinkImage("link", slow, false);
        var offset = slow ? 8 * Block : Inode + 40;
        image[offset] = 255;
        using var stream = new MemoryStream(image, writable: false);
        using (var fs = new ExtFileSystem(stream, new FileSystemParameters { FileNameEncoding = new UTF8Encoding(false, true) }))
        {
            Assert.Throws<IOException>(() => fs.ReadLink("link"));
            Assert.Equal(255, fs.ReadRawLink(Parts("link"))[0]);
            Assert.Equal(4, fs.GetFileInfoNoFollow("link").Length);
        }

        image[offset] = 0;
        using var reopened = new ExtFileSystem(stream);
        if (slow)
        {
            Assert.Equal(4, reopened.GetFileInfoNoFollow("link").Length);
        }
        else
        {
            Assert.Throws<IOException>(() => reopened.GetFileInfoNoFollow("link"));
        }

        Assert.Throws<IOException>(() => reopened.ReadRawLink(Parts("link")));
        Assert.True(reopened.FileExists("file"));
    }
}