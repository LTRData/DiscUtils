using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
#if NETCOREAPP
using System.Threading.Tasks;
#endif
using DiscUtils.Ext;
#if NETCOREAPP
using LibraryTests.Helpers;
#endif

namespace LibraryTests.Ext;

/// <summary>Exercise block-local directory parsing through the public filesystem.</summary>
public class DirectoryRecordTest
{
    private const int Block = 1024;
    private const int Root = (4 * Block) + 128;
    private const int Data = 7 * Block;

    [Fact]
    public void Full64KiBIndexBlockAdvancesToNextBlock() => CheckIndexBlock(0xffff);

    private static void CheckIndexBlock(int encoded)
    {
        const int size = 65536;
        var image = Image(size);
        var root = (4 * size) + 128;
        Write32(image, root + 4, 2 * size);
        Write32(image, root + 44, 8);
        Array.Copy(image, 7 * size, image, 8 * size, size);
        Array.Clear(image, 7 * size, size);
        Write16(image, (7 * size) + 4, encoded);
        CheckListing(image);
    }

    [Fact]
    public void MinimumEntryAndUnusedSpaceBeforeChecksumTail()
    {
        var image = Image(Block);
        Write16(image, Data + 16, Block - 24);
        Write16(image, Data + Block - 8, 12);
        image[Data + Block - 5] = 0xde;
        CheckListing(image);
    }

    [Theory]
    [InlineData(1020)]
    [InlineData(1028)]
    public void InvalidLiveRecordLength(int length)
    {
        var image = Image(Block);
        Write16(image, Data + 4, length);
        Reject(image);
    }

    [Theory]
    [InlineData(0, 17)] // beyond s_inodes_count
    [InlineData(6, 0)]
    [InlineData(6, 5)] // crosses into the next header
    public void InvalidLiveEntry(int offset, int value)
    {
        var image = Image(Block);
        image[Data + offset] = (byte)value;
        Reject(image);
    }

    [Theory]
    [InlineData(1024, 0)]
    [InlineData(1024, 65535)]
    [InlineData(4096, 0)]
    [InlineData(4096, 65535)]
    [InlineData(65536, 0)]
    [InlineData(65536, 65535)]
    public void LiveSentinelConsumesExactlyOneBlock(int size, int encoding)
    {
        var image = Image(size);
        var root = (4 * size) + 128;
        Write32(image, root + 4, 2 * size);
        Write32(image, root + 44, 8);
        Write16(image, (7 * size) + 4, encoding);
        // A plausible second record is slack, even when it would duplicate a live name.
        Array.Copy(image, 7 * size, image, (7 * size) + 12, 12);
        Array.Copy(image, 7 * size, image, 8 * size, size);
        image[(8 * size) + 8] = (byte)'m';
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("mile"));
        Assert.Equal(2, fs.GetFiles("").Count());
        Assert.True(fs.FileExists("file"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65535)]
    public void SentinelCannotConsumePartialBlockOrSmallUnusedRecord(int encoding)
    {
        var image = Image(Block);
        Write16(image, Data + 16, encoding);
        Write32(image, Data + 12, 11);
        image[Data + 18] = 1;
        image[Data + 20] = (byte)'x';
        Reject(image);
        Write32(image, Data, 0);
        Write16(image, Data + 4, encoding);
        Reject(image);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 2)]
    [InlineData(0, 3)]
    [InlineData(47, 0)]
    [InlineData(47, 2)]
    [InlineData(47, 3)]
    public void InvalidStoredComponentCannotBecomeAnAlias(int value, int index)
    {
        var image = Image(Block);
        image[Data + 8 + index] = (byte)value;
        Reject(image);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.FileExists("missing"));
    }

    [Fact]
    public void LegacyProjectionIgnoresDeletedNamesAndPadding()
    {
        var image = Image(Block);
        "a:b"u8.CopyTo(image.AsSpan(Data + 8));
        image[Data + 6] = 3;
        image[Data + 11] = (byte)'/';
        image[Data + 18] = 2;
        image[Data + 20] = (byte)'/';
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("a_b"));
        Assert.Single(fs.GetFiles(""));
    }

    [Theory]
    [InlineData(1024, false)]
    [InlineData(1024, true)]
    [InlineData(4096, false)]
    [InlineData(65536, true)]
    [InlineData(65536, false)]
    public void OnlyMappedInitializedRecordsCanEstablishAListing(int size, bool extent)
    {
        var image = Image(size);
        var root = (4 * size) + 128;
        Write32(image, root + 4, 5 * size);
        Write32(image, root + 40, 0);
        if (extent)
        {
            Write32(image, root + 32, 0x80000);
            Write16(image, root + 40, 0xf30a);
            Write16(image, root + 42, 1);
            Write16(image, root + 44, 4);
            Write32(image, root + 52, 2);
            Write16(image, root + 56, 1);
            Write32(image, root + 60, 7);
        }
        else
        {
            Write32(image, root + 48, 7);
        }

        CheckListing(image);
        if (extent)
        {
            Write16(image, root + 56, 0x8001);
            Reject(image);
            Write16(image, root + 42, 0);
        }
        else
        {
            Write32(image, root + 48, 0);
        }

        Reject(image);
    }

    [Fact]
    public void InitializedZeroBlockCannotBeSkippedAsAGap()
    {
        var image = Image(Block);
        Write32(image, Root + 4, 3 * Block);
        Write32(image, Root + 48, 8);
        Reject(image);
        Write16(image, (8 * Block) + 4, Block);
        CheckListing(image);
    }

    [Theory]
    [InlineData(12, 88, 1)]
    [InlineData(268, 92, 2)]
    [InlineData(65804, 96, 3)]
    public void LegacyGapEndsAtTheFirstMappedBranch(int logical, int pointer, int depth)
    {
        var image = Image(Block);
        Write32(image, Root + 4, (logical + 1) * Block);
        Write32(image, Root + 40, 0);
        Write32(image, Root + pointer, 8);
        for (var level = 0; level < depth; level++)
        {
            Write32(image, (8 + level) * Block, level + 1 == depth ? 7 : 9 + level);
        }

        CheckListing(image);
        Write32(image, Root + pointer, 16);
        Reject(image);
    }

    [Fact]
    public void ClearedFileTypeFlagAllowsRetainedAndZeroTypeBytes()
    {
        var image = Image(Block);
        Write32(image, Block + 96, 0);
        CheckListing(image);
        image[Data + 7] = 0;
        CheckListing(image);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedChildListingLeavesSiblingAccessible(bool duplicate)
    {
        var image = Image(Block);
        Write16(image, Data + 16, Block - 12);
        Write32(image, Data + 12, 12);
        image[Data + 18] = 3;
        image[Data + 19] = 2;
        "bad"u8.CopyTo(image.AsSpan(Data + 20));
        var child = Root + (10 * 128);
        Write16(image, child, 0x41ed);
        Write16(image, child + 26, 2);
        Write32(image, child + 4, Block);
        Write32(image, child + 40, 8);
        Array.Copy(image, Data, image, Data + Block, Block);
        if (duplicate)
        {
            Array.Copy(image, Data, image, Data + Block + 12, 12);
            Write16(image, Data + Block + 16, Block - 12);
        }
        else
        {
            Write16(image, Data + Block + 16, Block);
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var raw = new MemoryStream(image, writable: false);
            using var fs = new ExtFileSystem(raw);
            var first = Assert.Throws<IOException>(() => fs.GetFileSystemEntries("bad").ToArray());
            Assert.True(fs.FileExists("file"));
            var lookup = Assert.Throws<IOException>(() => fs.FileExists("bad/file"));
            var retry = Assert.Throws<IOException>(() => fs.GetFileSystemEntries("bad").ToArray());
            Assert.Equal(first.Message, lookup.Message);
            Assert.Equal(first.Message, retry.Message);
        }
    }

    [Theory]
    [InlineData(11)]
    [InlineData(12)]
    public void DuplicateInLaterBlockRejectsLookupAndListing(int inode)
    {
        var image = TwoBlocks();
        Write32(image, Data + Block, inode);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var lookup = Assert.Throws<IOException>(() => fs.FileExists("file"));
        Assert.Contains("Duplicate ext directory name 'file' in inode 2 at offset 1024", lookup.Message);
        Assert.Contains($"inodes 11 and {inode}", lookup.Message);
        var listing = Assert.Throws<IOException>(() => fs.GetFileSystemEntries("").ToArray());
        Assert.Equal(lookup.Message, listing.Message);
    }

    [Fact]
    public void DistinctNamesCanShareAnInodeAndUnusedNamesAreIgnored()
    {
        var image = TwoBlocks();
        Write32(image, Data + Block, 0);
        CheckListing(image);

        Write32(image, Data + Block, 11);
        "File"u8.CopyTo(image.AsSpan(Data + Block + 8));
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(2, fs.GetFileSystemEntries("").Count());
        Assert.True(fs.FileExists("file"));
        Assert.True(fs.FileExists("File"));
    }

    private static byte[] TwoBlocks()
    {
        var image = Image(Block);
        Write32(image, Root + 4, 2 * Block);
        Write32(image, Root + 44, 8);
        Array.Copy(image, Data, image, Data + Block, Block);
        return image;
    }

    [Fact]
    public void PartialFinalBlockCannotUsePooledBytes()
    {
        var image = Image(Block);
        Write32(image, Root + 4, Block - 1);
        Reject(image);
    }

    [Theory]
    [InlineData(13, "X")] // Renamed dot
    [InlineData(12, "X.")] // Renamed dot-dot
    [InlineData(2, "back")] // Non-immediate ancestor
    public void DirectoryCyclesAreVisibleButCannotBeEntered(int inode, string name)
    {
        var image = TreeImage();
        Entry(image, 9 * Block, inode, 2, name);
        var path = "one/sub/" + name;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var raw = new MemoryStream(image, writable: false);
            using var fs = new ExtFileSystem(raw);
            Assert.EndsWith(name, Assert.Single(fs.GetFileSystemEntries("one/sub")));
            Assert.Single(fs.GetDirectories("one/sub", name));
            Assert.Single(fs.GetDirectories("one/sub", "*"));
            Assert.Throws<IOException>(() => fs.GetUnixFileInfo(path));
            Assert.Throws<IOException>(() => fs.GetFileSystemEntries(path).ToArray());
            Assert.True(fs.FileExists("file"));
            Assert.Throws<IOException>(() => fs.GetDirectoryInfo(path).GetFiles().ToArray());
        }
    }

    [Theory]
    [InlineData(false, 0, 0, 0)]
    [InlineData(false, 1, 2, 1)]
    [InlineData(true, 0, 0, 0)]
    [InlineData(true, 1, 2, 1)]
    [InlineData(true, 7, 7, 2)]
    [InlineData(true, 255, 255, 255)]
    [InlineData(true, 2, 1, 7)]
    public void InodeModeDeterminesEntryType(bool fileType, byte directory, byte file, byte link)
    {
        var image = TreeImage();
        Write32(image, Block + 96, fileType ? 0x42 : 0x40);
        Entry(image, Data + 12, 12, directory, "one", 12);
        Entry(image, Data + 24, 14, link, "alias");
        Entry(image, 8 * Block, 13, directory, "sub");
        Entry(image, 9 * Block, 11, file, "file");
        Link(image, 14, "one/sub");
        var inode = Root + (9 * 128);
        Write32(image, inode + 4, 1);
        Write32(image, inode + 40, 10);
        image[10 * Block] = 0x5a;
        var original = (byte[])image.Clone();
        foreach (var first in new[] { "one/sub/file", "file" })
        {
            using var raw = new MemoryStream(image, writable: false);
            using var fs = new ExtFileSystem(raw);
            using var stream = fs.OpenFile(first, FileMode.Open, FileAccess.Read);
            Assert.Equal(0x5a, stream.ReadByte());
            Assert.True(fs.DirectoryExists("one/sub"));
            Assert.True(fs.DirectoryExists("alias"));
            Assert.True(fs.FileExists("alias/file"));
            Assert.False(fs.DirectoryExists("one/sub/file"));
            Assert.Single(fs.GetDirectories("", "on*"));
            Assert.Single(fs.GetFiles("one/sub", "fi*"));
            Assert.Equal(3, fs.Root.GetDirectories("*", SearchOption.AllDirectories).Count());
            Assert.Equal(3, fs.Root.GetFiles("fi*", SearchOption.AllDirectories).Count());
            using var nested = fs.GetFileInfo("alias/file").OpenRead();
            Assert.Equal(0x5a, nested.ReadByte());
        }

        Assert.Equal(original, image);
    }

    [Fact]
    public void FailedModeReadLeavesSiblingUsableAndRetriesOnlyUntilSuccess()
    {
        var image = TreeImage();
        image[Data + 19] = 0;
        using var raw = new ModeReadImage(image);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("file"));
        Assert.Equal(0, raw.Attempts);
        Assert.Throws<IOException>(() => fs.DirectoryExists("one"));
        Assert.True(fs.FileExists("file"));
        Assert.True(fs.DirectoryExists("one"));
        Assert.True(fs.DirectoryExists("one"));
        Assert.Equal(2, raw.Attempts);
    }

    private sealed class ModeReadImage(byte[] image) : MemoryStream(image, writable: false)
    {
        public int Attempts { get; private set; }

        public override long Position
        {
            get => base.Position;
            set
            {
                if (value == Root + (10 * 128) && ++Attempts == 1)
                {
                    throw new IOException("Transient inode seek failure");
                }

                base.Position = value;
            }
        }
    }

    [Fact]
    public void RecursiveSearchRevisitsSiblingAliasesAndHardLinks()
    {
        var image = TreeImage();
        Entry(image, Data + 12, 12, 2, "one", 12);
        Entry(image, Data + 24, 12, 2, "two");
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var paths = fs.GetFiles("", "fi*", SearchOption.AllDirectories).Select(p => p.Replace('\\', '/')).ToArray();
        Assert.Equal(new[] { "/file", "/one/sub/file", "/two/sub/file" }, paths);
        Assert.Equal(4, fs.GetDirectories("", "*", SearchOption.AllDirectories).Count());
        Assert.Equal(7, fs.GetFileSystemEntries("", "*", SearchOption.AllDirectories).Count());
        Assert.Equal(3, fs.Root.GetFiles("file", SearchOption.AllDirectories).Count());
    }

    [Fact]
    public void LinkBudgetSpansComponentsAndResetsBetweenLookups()
    {
        var image = TreeImage();
        Entry(image, 8 * Block, 14, 7, "up");
        Link(image, 14, "..");
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var path = string.Concat(Enumerable.Repeat("one/up/", 40));
        Assert.True(fs.FileExists(path + "file"));
        Assert.Throws<IOException>(() => fs.FileExists(path + "one/up/file"));
        Assert.True(fs.FileExists("one/up/file"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(Block + 1)]
    public void InvalidLinkSizeCannotExposeStoredTarget(int size)
    {
        var image = Image(Block);
        Entry(image, Data + 12, 14, 7, "link");
        Link(image, 14, "file");
        Write32(image, Root + (12 * 128) + 4, size);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.GetUnixFileInfo("link"));
        Assert.Throws<IOException>(() => fs.GetFiles("", "link").ToArray());
        Assert.True(fs.FileExists("file"));
    }

    [Fact]
    public void OrdinaryDirectoriesDoNotConsumeTheLinkBudget()
    {
        const int depth = 64;
        const int firstData = 16;
        var image = Image(Block);
        Array.Resize(ref image, (firstData + depth + 1) * Block);
        Write32(image, Block, 80);
        Write32(image, Block + 4, image.Length / Block);
        Write32(image, Block + 40, 80);
        for (var level = 0; level <= depth; level++)
        {
            // Keep the 64 descendants above the reserved inode range.
            var inode = level == 0 ? Root : Root + ((level + 8) * 128);
            Write16(image, inode, 0x41ed);
            Write16(image, inode + 26, 2);
            Write32(image, inode + 4, Block);
            Write32(image, inode + 40, firstData + level);
            var offset = (firstData + level) * Block;
            if (level == depth)
            {
                Entry(image, offset, 80, 1, "end");
                Write16(image, Root + (78 * 128), 0x81a4);
                Write16(image, Root + (78 * 128) + 26, 1);
            }
            else
            {
                Entry(image, offset, level + 11, 2, "sub");
            }
        }

        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var path = string.Concat(Enumerable.Repeat("/sub", depth)) + "/end";
        Assert.True(fs.FileExists(path));
        Assert.Equal(path, Assert.Single(fs.GetFiles("", "end", SearchOption.AllDirectories)).Replace('\\', '/'));
    }

    [Theory]
    [InlineData(4, false, false)]
    [InlineData(4, false, true)]
    [InlineData(59, false, true)]
    [InlineData(4, true, true)] // A short target may still be block-backed.
    [InlineData(60, true, false)]
    [InlineData(100, true, true)]
    [InlineData(4095, true, true)]
    public void LinkAllocationAndLengthAreIndependent(int length, bool externalData, bool externalAttributes)
    {
        var target = new string('/', length - 4) + "file";
        var image = LinkImage(target, externalData, externalAttributes);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(11, fs.GetUnixFileInfo("link").Inode);
        Assert.Single(fs.GetFiles("", "li*"));
        Assert.True(fs.FileExists("file"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DanglingLinkDoesNotReadTargetBytesAsPointers(bool externalAttributes)
    {
        var image = LinkImage("target-007", false, externalAttributes);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        for (var i = 0; i < 2; i++)
        {
            Assert.Throws<FileNotFoundException>(() => fs.GetUnixFileInfo("link"));
            Assert.False(fs.FileExists("link"));
            Assert.Equal(11, fs.GetUnixFileInfo("file").Inode);
        }
    }

    [Theory]
    [InlineData(0, 0, 8)]
    [InlineData(0x8, 0x40000, 1)] // HUGE_FILE stores filesystem blocks.
    [InlineData(0x200, 0, 32)] // BIGALLOC charges a full 16 KiB cluster.
    [InlineData(0x208, 0x40000, 4)]
    public void AttributeAllocationUsesOnDiskUnits(int features, int flags, int count)
    {
        var image = LinkImage("file", false, true);
        Write32(image, Block + 100, features);
        if ((features & 0x200) != 0)
        {
            Write32(image, Block + 28, 4);
            Write32(image, Block + 36, 2048);
        }

        Write32(image, LinkInode + 28, count);
        Write32(image, LinkInode + 32, flags);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(11, fs.GetUnixFileInfo("link").Inode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LinkUsesConfiguredNameEncoding(bool externalData)
    {
        var image = LinkImage("file", externalData, false);
        "éle"u8.CopyTo(image.AsSpan(LinkDirectory + 8));
        "éle"u8.CopyTo(image.AsSpan(externalData ? 8 * LinkBlock : LinkInode + 40));
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw, new DiscUtils.FileSystemParameters
        {
            FileNameEncoding = new System.Text.UTF8Encoding(false, true)
        });
        Assert.Equal(11, fs.GetUnixFileInfo("link").Inode);
    }

    [Fact]
    public void StrictDecoderRejectsMalformedLink()
    {
        var image = LinkImage("file", false, false);
        image[LinkInode + 40] = 0xff;
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw, new DiscUtils.FileSystemParameters
        {
            FileNameEncoding = new System.Text.UTF8Encoding(false, true)
        });
        Assert.Throws<IOException>(() => fs.FileExists("link"));
        Assert.True(fs.FileExists("file"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FastLinkTakesPrecedenceOverExtentsFlag(bool externalAttributes)
    {
        var image = LinkImage("file", false, externalAttributes);
        Write32(image, LinkInode + 32, 0x80000);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(11, fs.GetUnixFileInfo("link").Inode);
    }

    [Fact]
    public void ExtentBackedLinkWithAttributesUsesTheDataExtent()
    {
        var image = LinkImage("file", true, true);
        Write32(image, LinkInode + 32, 0x80000);
        Write16(image, LinkInode + 40, 0xf30a);
        Write16(image, LinkInode + 42, 1);
        Write16(image, LinkInode + 44, 4);
        Write16(image, LinkInode + 56, 1);
        Write32(image, LinkInode + 60, 8);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(11, fs.GetUnixFileInfo("link").Inode);
    }

    [Theory]
    [InlineData(4, 3)] // No terminator at the declared length
    [InlineData(4, 5)] // Early terminator
    [InlineData(4, 60)] // No room for a terminator
    [InlineData(28, 0)] // Missing charge for the external attribute block
    [InlineData(28, 7)] // Fewer sectors than the attribute cluster
    [InlineData(32, 0x10000000)] // Unsupported inline data
    [InlineData(104, 16)] // Attribute block past the volume
    public void RejectsMalformedFastLink(int field, int value)
    {
        var image = LinkImage("file", false, field is 28 or 104);
        Write32(image, LinkInode + field, value);
        RejectLink(image);
    }

    [Fact]
    public void HighAttributeAddressCannotAliasALowBlock()
    {
        var image = LinkImage("file", true, true);
        Write32(image, Block + 96, 0xc2);
        Write16(image, Block + 254, 64);
        Write16(image, LinkInode + 118, 1);
        RejectLink(image);
    }

    [Fact]
    public void HighSectorCountCannotAliasZero()
    {
        var image = LinkImage("file", false, false);
        Write32(image, Block + 100, 8);
        Write16(image, LinkInode + 116, 1);
        RejectLink(image);
    }

    [Fact]
    public void OneByteTargetResolvesToRoot()
    {
        var image = LinkImage("/", false, true);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(2, fs.GetUnixFileInfo("link").Inode);
    }

    [Fact]
    public void SlowLinkMustLeaveRoomForTerminator()
    {
        var image = LinkImage(new string('/', LinkBlock - 4) + "file", true, false);
        RejectLink(image);
    }

    [Fact]
    public void SlowLinkCannotResolveATruncatedPrefix()
    {
        var image = LinkImage("file", true, false);
        Write32(image, LinkInode + 4, 5);
        RejectLink(image);
    }

    private static void RejectLink(byte[] image)
    {
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.GetUnixFileInfo("link"));
        Assert.True(fs.FileExists("file"));
        Assert.Throws<IOException>(() => fs.FileExists("link"));
    }

    private const int LinkBlock = 4096;
    private const int LinkDirectory = 7 * LinkBlock;
    private const int LinkInode = (4 * LinkBlock) + (13 * 128);

    // Inode 14 stores the target inline or in block 8. Block 12 accounts for external attributes.
    internal static byte[] LinkImage(string target, bool externalData, bool externalAttributes)
    {
        var image = Image(LinkBlock);
        Entry(image, LinkDirectory + 12, 14, 7, "link", LinkBlock - 12);
        Write16(image, LinkInode, 0xa1ff);
        Write16(image, LinkInode + 26, 1);
        Write32(image, LinkInode + 4, target.Length);
        Write32(image, LinkInode + 28, (externalData ? 8 : 0) + (externalAttributes ? 8 : 0));
        Write32(image, LinkInode + 104, externalAttributes ? 12 : 0);
        if (externalData)
        {
            Write32(image, LinkInode + 40, 8);
        }

        System.Text.Encoding.ASCII.GetBytes(target, 0, target.Length, image, externalData ? 8 * LinkBlock : LinkInode + 40);
        return image;
    }

    [Fact]
    public void RawComponentsAreLiteralAndSnapshotTheirAncestry()
    {
        var image = TreeImage();
        Entry(image, Data + 12, 12, 2, "one", 12);
        Entry(image, Data + 24, 11, 1, @"one\one");
        Entry(image, 8 * Block, 13, 2, "one");
        Entry(image, 9 * Block, 11, 1, "file", 12);
        Entry(image, (9 * Block) + 12, 12, 2, "cycle");
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        byte[][] path = ["one"u8.ToArray(), "one"u8.ToArray()];
        var children = fs.GetRawDirectoryEntries(path);
        Assert.Equal(11, fs.GetRawFileInfo(["one\\one"u8.ToArray()]).UnixInfo.Inode);
        Assert.Equal(13, fs.GetRawFileInfo(path).UnixInfo.Inode);
        Assert.Equal(11, fs.GetRawFileInfo([.. path, "file"u8.ToArray()]).UnixInfo.Inode);
        Assert.Contains("cycle", Assert.Throws<IOException>(() => fs.GetRawDirectoryEntries([.. path, "cycle"u8.ToArray()])).Message);
        path[0][0] = 0;
        path[1] = [];
        Assert.Equal(new long[] { 11, 12 }, children.Select(e => e.Inode));
        Assert.Equal("file"u8.ToArray(), children.First().GetNameBytes());
    }

    [Fact]
    public void RawNamesListButNeverTraverseSymbolicLinks()
    {
        var image = TreeImage();
        Link(image, 12, "file");
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("one"));
        var link = fs.GetRawDirectoryEntries([]).Single(e => e.Inode == 12).GetNameBytes();
        Assert.Throws<NotSupportedException>(() => fs.GetRawFileInfo([link]));
        Assert.Throws<NotSupportedException>(() => fs.OpenRawFile([link]));
        Assert.Throws<NotSupportedException>(() => fs.GetRawDirectoryEntries([link]));
        Assert.Throws<NotSupportedException>(() => fs.GetRawFileInfo([link, link]));
        Assert.True(fs.FileExists("one"));
    }

    internal static byte[] TreeImage()
    {
        var image = Image(Block);
        Entry(image, Data + 12, 12, 2, "one");
        Entry(image, 8 * Block, 13, 2, "sub");
        Entry(image, 9 * Block, 11, 1, "file");
        for (var i = 0; i < 2; i++)
        {
            var inode = Root + ((10 + i) * 128);
            Write16(image, inode, 0x41ed);
            Write16(image, inode + 26, 2);
            Write32(image, inode + 4, Block);
            Write32(image, inode + 40, 8 + i);
        }

        return image;
    }

    internal static void Entry(byte[] image, int offset, int inode, byte type, string name, int length = 0)
    {
        Write32(image, offset, inode);
        Write16(image, offset + 4, length == 0 ? Block - (offset % Block) : length);
        image[offset + 6] = (byte)name.Length;
        image[offset + 7] = type;
        System.Text.Encoding.ASCII.GetBytes(name, 0, name.Length, image, offset + 8);
    }

    internal static void Link(byte[] image, int number, string target)
    {
        var inode = Root + ((number - 2) * 128);
        Write16(image, inode, 0xa1ff);
        Write16(image, inode + 26, 1);
        Write32(image, inode + 4, target.Length);
        System.Text.Encoding.ASCII.GetBytes(target, 0, target.Length, image, inode + 40);
    }

#if NETCOREAPP
    internal const string GroupName = "ext-directory";

    internal static IsolatedScenarioGroup Group { get; } = new(GroupName, typeof(ExtFileSystem).Assembly,
    [
        new("ancestor", "rejected", () => RejectCycle("ancestor"), true),
        new("parent-link", "rejected", () => RejectCycle("parent-link"), true),
        new("mutual", "rejected", () => RejectCycle("mutual"), true),
        new("self", "rejected", () => RejectCycle("self"), true),
        new("unwritten", "rejected", () => RejectZeroBlock(true), true),
        new("hole", "rejected", () => RejectZeroBlock(false), true),
        new("legacy", "listed", CheckLegacyBlock, true),
        new("short", "rejected", RejectShortRecords, true)
    ]);

    [Theory]
    [InlineData("unwritten")]
    [InlineData("hole")]
    [InlineData("legacy")]
    [InlineData("short")]
    public void ZeroLengthsTerminateInAChild(string scenario) => ChildProcessRunner.RunScenario(Group, scenario);

    [Theory]
    [InlineData("ancestor")]
    [InlineData("parent-link")]
    [InlineData("mutual")]
    [InlineData("self")]
    public void CyclesTerminateInAChild(string scenario) => ChildProcessRunner.RunScenario(Group, scenario);

    private static Task<string> RejectCycle(string scenario)
    {
        var image = TreeImage();
        if (scenario == "ancestor")
        {
            Entry(image, 9 * Block, 12, 2, "loop");
        }
        else
        {
            Entry(image, 9 * Block, 14, 7, "loop");
            if (scenario == "mutual")
            {
                Entry(image, 9 * Block, 14, 7, "loop", 12);
                Entry(image, (9 * Block) + 12, 15, 7, "next");
                Link(image, 14, "next");
                Link(image, 15, "/one/sub/loop");
            }
            else
            {
                Link(image, 14, scenario == "self" ? "loop" : "..");
            }
        }

        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        if (scenario == "parent-link")
        {
            Assert.True(fs.DirectoryExists("one/sub/loop"));
        }
        else
        {
            Assert.Throws<IOException>(() => fs.DirectoryExists("one/sub/loop"));
        }

        Assert.Throws<IOException>(() => fs.GetDirectories("", "*", SearchOption.AllDirectories).ToArray());
        Assert.Throws<IOException>(() => fs.GetFiles("", "missing", SearchOption.AllDirectories).ToArray());
        Assert.Throws<IOException>(() => fs.GetFileSystemEntries("", "*", SearchOption.AllDirectories).ToArray());
        Assert.Throws<IOException>(() => fs.Root.GetFiles("*", SearchOption.AllDirectories).ToArray());
        Assert.True(fs.FileExists("file"));
        return Task.FromResult("rejected");
    }

    private static Task<string> RejectZeroBlock(bool unwritten)
    {
        var image = Image(Block);
        Write32(image, Root + 40, 0);
        if (unwritten)
        {
            Write32(image, Root + 32, 0x80000);
            Write16(image, Root + 40, 0xf30a);
            Write16(image, Root + 42, 1);
            Write16(image, Root + 44, 4);
            Write16(image, Root + 56, 0x8001);
            Write32(image, Root + 60, 7);
        }

        Reject(image);
        return Task.FromResult("rejected");
    }

    private static Task<string> CheckLegacyBlock()
    {
        CheckIndexBlock(0);
        return Task.FromResult("listed");
    }

    private static Task<string> RejectShortRecords()
    {
        foreach (var length in new[] { 8, 14 })
        {
            var small = Image(Block);
            Write16(small, Data + 4, length);
            Reject(small);
        }

        var image = Image(65536);
        Write16(image, (7 * 65536) + 16, 0);
        Reject(image);
        return Task.FromResult("rejected");
    }
#endif

    private static void Reject(byte[] image)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var raw = new MemoryStream(image, writable: false);
            using var fs = new ExtFileSystem(raw);
            Assert.Throws<IOException>(() => fs.GetFileSystemEntries("").ToArray());
            Assert.Throws<IOException>(() => fs.GetFileSystemEntries("").ToArray());
        }
    }

    private static void CheckListing(byte[] image)
    {
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.EndsWith("file", Assert.Single(fs.GetFileSystemEntries("")));
        Assert.True(fs.FileExists("file"));
    }

    // One group, inode table at block four and root directory at block seven.
    internal static byte[] Image(int size)
    {
        var image = new byte[16 * size];
        var log = DiscUtils.Streams.MathUtilities.Log2(size / Block);
        var inodes = Math.Max(16, size / 128);
        Write32(image, Block, inodes);
        Write32(image, Block + 4, 16);
        Write32(image, Block + 20, size == Block ? 1 : 0);
        Write32(image, Block + 24, log);
        Write32(image, Block + 28, log);
        Write32(image, Block + 32, 8192);
        Write32(image, Block + 36, 8192);
        Write32(image, Block + 40, inodes);
        Write16(image, Block + 56, 0xef53);
        Write32(image, Block + 76, 1);
        Write32(image, Block + 84, 11); // s_first_ino
        Write16(image, Block + 88, 128);
        Write32(image, Block + 96, 0x42);
        Write32(image, Math.Max(2048, size) + 8, 4);
        var root = (4 * size) + 128;
        Write16(image, root, 0x41ed);
        Write16(image, root + 26, 2);
        Write32(image, root + 4, size);
        Write32(image, root + 40, 7);
        Write16(image, (4 * size) + (10 * 128), 0x81a4);
        Write16(image, (4 * size) + (10 * 128) + 26, 1);
        var entry = 7 * size;
        Write32(image, entry, 11);
        Write16(image, entry + 4, 12);
        image[entry + 6] = 4;
        image[entry + 7] = 1;
        "file"u8.CopyTo(image.AsSpan(entry + 8));
        Write16(image, entry + 16, size - 12);
        return image;
    }

    private static void Write16(byte[] image, int offset, int value)
        => BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(offset), (ushort)value);

    private static void Write32(byte[] image, int offset, int value)
        => BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(offset), (uint)value);
}