using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using DiscUtils.Ext;

namespace LibraryTests.Ext;

public partial class HtreeTest
{
    private const int Block = 1024;
    private const int First = 8;
    private const uint Seed = 0x12345678;

    [Fact]
    public void EncryptedRootRefusesLookupBeforeIndexParsing()
    {
        var image = Image(node: true);
        var root = RootInode(image);
        root[33] |= 8;
        InodeChecksumTest.UpdateChecksum(root, 2, Seed);
        Data(image, 0, Block)[28] = 6;
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(2, fs.GetRawFileInfo([]).UnixInfo.Inode);
        Assert.Throws<NotSupportedException>(() => fs.FileExists("a"));
        Assert.Throws<NotSupportedException>(() => fs.GetFileSystemEntries("").ToArray());
        Assert.Throws<NotSupportedException>(() => fs.GetRawDirectoryEntries([]).ToArray());
        Assert.Throws<NotSupportedException>(() => fs.GetRawFileInfo(["a"u8.ToArray()]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReservedIndexedNamesRemainListableRegardlessOfLookupOrder(bool listFirst)
    {
        var image = Image();
        Put32(image, Block + 84, 12);
        SuperBlockChecksumTest.UpdateChecksum(image.AsSpan(Block, Block));
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        if (listFirst)
        {
            Assert.Equal(new[] { "b", "c" }, fs.GetFileSystemEntries("").Select(Path.GetFileName));
        }

        Assert.False(fs.Exists("a"));
        Assert.Equal("Invalid ext inode number", Assert.Throws<IOException>(() => fs.FileExists("b")).Message);
        Assert.Equal("Invalid ext inode number", Assert.Throws<IOException>(() => fs.GetUnixFileInfo("c")).Message);
        Assert.Equal(new[] { "b", "c" }, fs.GetFileSystemEntries("").Select(Path.GetFileName));
        Assert.Throws<IOException>(() => fs.GetFiles("", "*", SearchOption.AllDirectories).ToArray());
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(5, 2)]
    public void DirectoryRootSelectsItsOwnHashDespiteDifferentDefault(int version, int flags)
    {
        var image = Image();
        image[Block + 252] = (byte)version;
        Put32(image, Block + 352, (uint)flags);
        SuperBlockChecksumTest.UpdateChecksum(image.AsSpan(Block, Block));
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("b"));
        Assert.True(fs.FileExists("c"));
        Assert.False(fs.Exists("a"));
    }

    [Theory]
    [InlineData(1024, true, 1024)]
    [InlineData(4096, false, 4096)]
    [InlineData(65536, true, 65535)]
    [InlineData(65536, false, 0)]
    public void ReachedLeavesAreReadOnceInLogicalOrder(int size, bool checksum, int encoding)
    {
        var image = Image(size, checksum, true);
        var node = Data(image, 3, size);
        Put16(node, 4, encoding);
        if (checksum)
        {
            Seal(node, 8);
        }

        var original = (byte[])image.Clone();
        using var raw = new TraceStream(image, size);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("c"));
        Assert.Equal(new[] { 0, 3, 2 }, raw.Blocks);
        raw.Blocks.Clear();
        Assert.Equal(new[] { "b", "c" }, fs.GetFileSystemEntries("").Select(Path.GetFileName));
        Assert.Equal(new[] { 0, 3, 1, 2 }, raw.Blocks);
        Assert.False(fs.Exists("a"));
        Assert.Single(fs.Root.GetFiles("b"));
        Assert.Equal(4, raw.Blocks.Count);
        Assert.Equal(original, image);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnreferencedLeafIsInvisibleEvenAfterLookup(bool listFirst)
    {
        var image = Image();
        var root = Data(image, 0);
        Put16(root, 34, 1);
        Put32(root, 36, 0xf0000001);
        Seal(root, 32);
        Data(image, 2).Clear();
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        if (listFirst)
        {
            Assert.Single(fs.GetFileSystemEntries(""));
        }

        Assert.False(fs.Exists("c"));
        Assert.True(fs.FileExists("b"));
        Assert.Equal("b", Path.GetFileName(Assert.Single(fs.GetFiles("", "*", SearchOption.AllDirectories))));
        Assert.DoesNotContain(2, raw.Blocks);
        Assert.Equal(listFirst ? new[] { 0, 1 } : new[] { 0, 1, 1, 0, 1 }, raw.Blocks);
    }

    [Theory]
    [InlineData(0, 1020)]
    [InlineData(0, 1016)]
    [InlineData(0, 36)]
    [InlineData(3, 1023)]
    [InlineData(3, 1017)]
    [InlineData(3, 12)]
    [InlineData(2, 1022)]
    [InlineData(2, 1000)]
    public void DamagedReachableBlockNeverPublishesPartialResults(int block, int offset)
    {
        var image = Image(node: true);
        var data = Data(image, block);
        data[offset] ^= 1;
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.GetFileSystemEntries("").First());
        Assert.Throws<IOException>(() => fs.FileExists("c"));
        if (block == 2)
        {
            Assert.True(fs.FileExists("b"));
            Assert.False(fs.Exists("missing"));
        }
        else
        {
            Assert.Throws<IOException>(() => fs.FileExists("b"));
            Assert.Throws<IOException>(() => fs.Exists("missing"));
        }

        data[offset] ^= 1;
        Assert.Equal(2, fs.GetFiles("").Count());
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 4)]
    [InlineData(0, 6)]
    [InlineData(0, 8)]
    [InlineData(0, 12)]
    [InlineData(0, 16)]
    [InlineData(0, 18)]
    [InlineData(0, 21)]
    [InlineData(0, 24)]
    [InlineData(0, 29)]
    [InlineData(0, 31)]
    [InlineData(0, 32)]
    [InlineData(0, 34)]
    [InlineData(3, 0)]
    [InlineData(3, 4)]
    [InlineData(3, 6)]
    [InlineData(3, 7)]
    [InlineData(3, 8)]
    public void MatchingChecksumCannotAuthorizeInvalidHeader(int block, int offset)
    {
        var image = Image(node: true);
        var data = Data(image, block);
        data[offset] ^= 1;
        if (offset == 12)
        {
            data[offset] = 0;
        }

        Seal(data, block == 0 ? 32 : 8);
        Reject(image);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void CountAndCapacityCheckedBeforeSlicing(int block)
    {
        foreach (var field in new[] { 0, 2 })
        {
            var image = Image(node: true);
            Put16(Data(image, block), (block == 0 ? 32 : 8) + field, ushort.MaxValue);
            Reject(image);
        }
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(16)]
    [InlineData(18)]
    public void LegacyFallbackRestartsOnce(int reason)
    {
        var image = Image(checksum: false, node: reason == 16);
        var root = Data(image, 0);
        switch (reason)
        {
            case 4:
                root[28] = 3;
                break;
            case 5:
                root[28] = 6;
                break;
            case 6:
                root[31] = 1;
                break;
            case 7:
                root[30] = 2;
                break;
            case 9:
                Put16(root, 32, 500);
                break;
            case 10:
                Put16(root, 34, 0);
                break;
            case 16:
                Put32(Data(image, 3), 12, 3);
                break;
            case 18:
                Slots(root, 32, false, 1, 2, 2);
                Put32(root, 48, 2);
                break;
        }

        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(2, fs.GetFiles("").Count());
        Assert.Equal(reason == 16 ? new[] { 0, 3, 0, 1, 2, 3 } : new[] { 0, 0, 1, 2 }, raw.Blocks);
        Assert.Equal(reason != 18, fs.FileExists("b"));
    }

    [Theory]
    [InlineData(8, 0)]
    [InlineData(8, 4)]
    [InlineData(12, 0)]
    public void LegacyHeaderUsesDeclaredInfoLengthAndBoundedPadding(int length, int padding)
    {
        var image = Image(checksum: false);
        var root = Data(image, 0);
        Put16(root, 16, Block - 12 - padding);
        root[24] = 1;
        root[29] = (byte)length;
        root[31] = 0xfe;
        Slots(root, 24 + length, false, 1);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.Single(fs.GetFileSystemEntries(""));
        Assert.Equal(new[] { 0, 1 }, raw.Blocks);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void InvalidLegacyRootCannotBeRecovered(int fault)
    {
        var image = Image(checksum: false);
        var root = Data(image, 0);
        Put16(root, 16, Block - 16);
        switch (fault)
        {
            case 0:
                root[^1] = 1;
                break;
            case 1:
                Put16(root, 16, Block - 20);
                break;
            case 2:
                root[29] = 7;
                break;
            case 3:
                Put16(root, 34, 124);
                break;
        }

        Reject(image);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InvalidChildDoesNotTriggerRecovery(bool checksum)
    {
        var image = Image(checksum: checksum);
        var root = Data(image, 0);
        Slots(root, 32, checksum, 1, 3);
        Reject(image);
        Slots(root, 32, checksum, 1, 2);
        Data(image, 2).Clear();
        Reject(image);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StaleIndexFlagOnLegacyLinearDirectory(bool listFirst)
    {
        var image = LinearRootWithIndexFlag();
        var original = (byte[])image.Clone();
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        if (listFirst)
        {
            Assert.Equal(new[] { "a", "b", "c" }, fs.GetFileSystemEntries("").Select(Path.GetFileName));
        }

        Assert.True(fs.FileExists("a"));
        Assert.True(fs.FileExists("c"));
        Assert.False(fs.Exists("missing"));
        Assert.Equal(11, fs.GetRawFileInfo(["a"u8.ToArray()]).UnixInfo.Inode);
        Assert.Equal(new[] { "a", "b", "c" }, fs.GetFileSystemEntries("").Select(Path.GetFileName));
        Assert.Equal(new[] { "a", "b", "c" },
            fs.GetRawDirectoryEntries([]).Select(entry => Encoding.UTF8.GetString(entry.GetNameBytes())));
        Assert.Equal(original, image);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StaleIndexFlagDoesNotSkipDamagedLaterRecords(bool rawLookup)
    {
        var image = LinearRootWithIndexFlag();
        var leaf = Data(image, 2);
        var length = BinaryPrimitives.ReadUInt16LittleEndian(leaf[4..]);
        Put16(leaf, 4, 0);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.GetFileSystemEntries("").ToArray());
        if (rawLookup)
        {
            Assert.Throws<IOException>(() => fs.GetRawFileInfo(["a"u8.ToArray()]));
        }
        else
        {
            Assert.Throws<IOException>(() => fs.FileExists("a"));
        }

        Put16(leaf, 4, length);
        Assert.True(fs.FileExists("a"));
        Assert.Equal(3, fs.GetFileSystemEntries("").Count());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void MalformedLinearRootDoesNotAuthorizeFallback(int fault)
    {
        var image = LinearRootWithIndexFlag();
        var root = Data(image, 0);
        switch (fault)
        {
            case 0:
                Put32(root, 24, 0);
                break;
            case 1:
                Put16(root, 28, 0);
                break;
            case 2:
                root[32] = 0;
                break;
        }

        Reject(image);
    }

    [Fact]
    public void StaleIndexFlagDoesNotAuthorizeChecksummedLinearRoot()
    {
        var image = LinearRootWithIndexFlag(checksum: true);
        Reject(image);
    }

    /// <summary>Replace the root's dx information with an ordinary live directory entry.</summary>
    private static byte[] LinearRootWithIndexFlag(bool checksum = false)
    {
        var image = Image(checksum: checksum);
        var root = Data(image, 0);
        Put16(root, 16, 12);
        root[24..].Clear();
        Put32(root, 24, 11);
        Put16(root, 28, Block - 24 - (checksum ? 12 : 0));
        root[30] = 1;
        root[31] = 1;
        root[32] = (byte)'a';
        if (checksum)
        {
            DirectoryChecksumTest.Protect(root, Seed, 2, 17);
        }

        return image;
    }

    [Fact]
    public void FullUnusedLeafDoesNotExposeDescendants()
    {
        var image = Image(checksum: false, node: true);
        Data(image, 0)[30] = 0;
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.Empty(fs.GetFileSystemEntries(""));
        Assert.Equal(new[] { 0, 3 }, raw.Blocks);
    }

    [Fact]
    public void RetryAfterLateIoErrorStartsAtRoot()
    {
        var image = Image();
        using var raw = new TraceStream(image, Block) { FailBlock = 2 };
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<EndOfStreamException>(() => fs.GetFileSystemEntries("").First());
        Assert.Equal(2, fs.GetFileSystemEntries("").Count());
        Assert.Equal(new[] { 0, 1, 2, 0, 1, 2 }, raw.Blocks);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FullRootAndNodeAcceptContinuedBoundaries(bool checksum)
    {
        var image = Image(checksum: checksum, node: true);
        var root = Data(image, 0);
        var node = Data(image, 3);
        Slots(node, 8, checksum, Enumerable.Repeat(1u, checksum ? 126 : 127).ToArray());
        using (var raw = new MemoryStream(image, writable: false))
        using (var fs = new ExtFileSystem(raw))
        {
            Assert.True(fs.FileExists("b"));
            Assert.False(fs.FileExists("c"));
        }

        root[30] = 0;
        Slots(root, 32, checksum, Enumerable.Repeat(2u, checksum ? 123 : 124).ToArray());
        using var reopened = new MemoryStream(image, writable: false);
        using var second = new ExtFileSystem(reopened);
        Assert.True(second.FileExists("c"));
        Assert.False(second.FileExists("b"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IndexRequiresCompatibleDirectoryFeatureForChecksums(bool checksum)
    {
        var image = Image(checksum: checksum);
        var header = image.AsSpan(Block, Block);
        Put32(header, 92, 0);
        if (checksum)
        {
            SuperBlockChecksumTest.UpdateChecksum(header);
            using var raw = new MemoryStream(image, writable: false);
            var error = Assert.Throws<IOException>(() => new ExtFileSystem(raw));
            Assert.Contains("without DIR_INDEX", error.Message);
        }
        else
        {
            Slots(Data(image, 0), 32, false, 1);
            using var raw = new MemoryStream(image, writable: false);
            using var fs = new ExtFileSystem(raw);
            Assert.Equal(2, fs.GetFiles("").Count());
        }
    }

    [Fact]
    public void LegacyGroupChecksumsDoNotRequireIndexTail()
    {
        var image = Image(checksum: false);
        var header = image.AsSpan(Block, Block);
        Put32(header, 100, 0x10);
        GroupDescriptorChecksumTest.UpdateLegacyChecksum(image.AsSpan(2 * Block, 32), header.Slice(104, 16), 0);
        Slots(Data(image, 0), 32, false, 1);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Single(fs.GetFiles(""));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IndexUsesDirectoryIdentityAndEffectiveSeed(bool explicitZero)
    {
        var image = Image();
        var header = image.AsSpan(Block, Block);
        Put32(header, 96, explicitZero ? 0x2002u : 2u);
        Put32(header, 0x270, 0);
        "0123456789ABCDEF"u8.CopyTo(header[104..]);
        var seed = explicitZero ? 0 : SuperBlockChecksumTest.ReferenceCrc32C(uint.MaxValue, header.Slice(104, 16));
        SuperBlockChecksumTest.UpdateChecksum(header);
        GroupDescriptorChecksumTest.UpdateMetadataChecksum(image.AsSpan(2 * Block, 32), 0, seed);
        InodeChecksumTest.UpdateChecksum(RootInode(image), 2, seed);
        for (var i = 1; i <= 2; i++)
        {
            DirectoryChecksumTest.Protect(Data(image, i), seed, 2, 17);
        }

        var root = Data(image, 0);
        root[100] = 42;
        Seal(root, 32, seed);
        root[100] ^= 1;
        using (var raw = new MemoryStream(image, writable: false))
        using (var fs = new ExtFileSystem(raw))
        {
            Assert.Equal(2, fs.GetFileSystemEntries("").Count());
        }

        Seal(root, 32, seed, 3);
        Reject(image);
        Seal(root, 32, seed, 2, 18);
        Reject(image);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InteriorBlocksCannotHaveMultipleRolesOrParents(bool repeated)
    {
        var image = Image(checksum: false, node: true);
        Slots(Data(image, 0), 32, false, 3, repeated ? 3u : 2u);
        Reject(image);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DuplicateNamesAcrossNodesRemainInvalid(bool checksum)
    {
        var image = Image(checksum: checksum, node: true);
        var inode = RootInode(image);
        Put32(inode, 4, 5 * Block);
        Put32(inode, 56, First + 4);
        InodeChecksumTest.UpdateChecksum(inode, 2, Seed);
        Slots(Data(image, 0), 32, checksum, 3, 4);
        Slots(Data(image, 3), 8, checksum, 1);
        var second = Data(image, 4);
        Put16(second, 4, Block);
        Slots(second, 8, checksum, 1, 2);
        using (var raw = new MemoryStream(image, writable: false))
        using (var fs = new ExtFileSystem(raw))
        {
            Assert.Equal(2, fs.GetFiles("").Count());
        }

        Data(image, 1).CopyTo(Data(image, 2));
        using var duplicate = new MemoryStream(image, writable: false);
        using var reader = new ExtFileSystem(duplicate);
        Assert.Throws<IOException>(() => reader.GetFileSystemEntries("").First());
        Assert.True(reader.Exists("b"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void ChecksummedCyclesNeverFallBack(int target)
    {
        var image = Image(node: true);
        Slots(Data(image, 3), 8, true, (uint)target);
        Reject(image);
    }

    [Fact]
    public void ChecksummedIndexCannotUseLegacyRecovery()
    {
        var image = Image();
        var root = Data(image, 0);
        root[30] = 2;
        Seal(root, 32);
        Reject(image);
        root[30] = 0;
        Slots(root, 32, true, 1, 2, 2);
        Put32(root, 48, 2);
        Seal(root, 32);
        Reject(image);
        Put32(root, 48, 6);
        Put16(root, 16, Block - 16);
        Seal(root, 32);
        Reject(image);
    }

    [Fact]
    public void SparseDirectoryReadsOnlySelectedBlocks()
    {
        var image = Image(4096, false);
        var inode = image.AsSpan((5 * 4096) + 128, 128);
        Put32(inode, 4, 0x80000000);
        using (var raw = new TraceStream(image, 4096))
        using (var fs = new ExtFileSystem(raw))
        {
            Assert.Equal(2, fs.GetFiles("").Count());
            Assert.Equal(new[] { 0, 1, 2 }, raw.Blocks);
        }

        Put32(inode, 4, (3 * 4096) - 1);
        Reject(image);
        Put32(inode, 4, 0);
        using var empty = new TraceStream(image, 4096);
        Assert.Equal("Zero directory size for ext root inode 2", Assert.Throws<IOException>(() => new ExtFileSystem(empty)).Message);
        Assert.Empty(empty.Blocks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HolesAndUnwrittenLeavesCannotFormEmptyDirectories(bool unwritten)
    {
        var image = Image(65536, false);
        var inode = image.AsSpan((5 * 65536) + 128, 128);
        if (unwritten)
        {
            Put32(image, Block + 96, 0x40);
            Put32(inode, 32, 0x81000);
            var extent = inode.Slice(40, 60);
            extent.Clear();
            Put16(extent, 0, 0xf30a);
            Put16(extent, 2, 2);
            Put16(extent, 4, 4);
            Put16(extent, 16, 2);
            Put32(extent, 20, First);
            Put32(extent, 24, 2);
            Put16(extent, 28, 0x8001);
            Put32(extent, 32, First + 2);
        }
        else
        {
            Put32(inode, 48, 0);
        }

        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Contains("leaf in inode 2 at block 2",
            Assert.Throws<IOException>(() => fs.GetFileSystemEntries("").ToArray()).Message);
    }

    [Fact]
    public void FailedFallbackDiscardsNamesAndPreservesRetry()
    {
        var image = Image(checksum: false);
        Data(image, 0)[28] = 4;
        var last = Data(image, 2);
        Put16(last, 4, 0);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.FileExists("b"));
        Assert.Equal(new[] { 0, 0, 1, 2 }, raw.Blocks);
        Put16(last, 4, Block - 12);
        Assert.True(fs.FileExists("b"));
        Assert.Equal(2, fs.GetFiles("").Count());
        Assert.Equal(new[] { 0, 0, 1, 2, 0, 0, 1, 2 }, raw.Blocks);
    }

    [Fact]
    public void InvalidChildIndexFailsOnlyOnDescent()
    {
        var image = DirectoryChecksumTest.Image(directory: true);
        var child = image.AsSpan((5 * Block) + (11 * 128), 128);
        Put32(child, 4, Block);
        Put32(child, 32, 0x1000);
        Put32(child, 40, First + 3);
        InodeChecksumTest.UpdateChecksum(child, 12, Seed);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal("c", fs.Root.GetDirectories("*", SearchOption.AllDirectories).First().Name);
        Assert.DoesNotContain(3, raw.Blocks);
        using var iterator = fs.GetDirectories("", "*", SearchOption.AllDirectories).GetEnumerator();
        Assert.True(iterator.MoveNext());
        Assert.Equal("c", Path.GetFileName(iterator.Current));
        Assert.Contains("inode 12", Assert.Throws<IOException>(() => iterator.MoveNext()).Message);
        Assert.True(fs.FileExists("a"));
        Assert.Equal(3, fs.GetFileSystemEntries("").Count());
    }

    // Independent libext2fs vectors with zero seed put b below the split and c above it.
    private static void Split(Span<byte> table, int offset, bool checksum, uint boundary = 0x80000000)
    {
        Slots(table, offset, checksum, 1, 2);
        Put32(table, offset + 8, boundary);
        if (checksum)
        {
            Seal(table, offset);
        }
    }

    private static void Name(byte[] image, int block, ReadOnlySpan<byte> bytes, uint inode = 11)
    {
        var leaf = Data(image, block);
        leaf.Clear();
        Put32(leaf, 0, inode);
        Put16(leaf, 4, Block - 12);
        leaf[6] = (byte)bytes.Length;
        bytes.CopyTo(leaf[8..]);
        DirectoryChecksumTest.Protect(leaf, Seed, 2, 17);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ListedNameDoesNotAuthorizeLookup(bool listFirst)
    {
        var image = Image();
        Name(image, 1, "a"u8);
        Name(image, 2, "b"u8);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        if (listFirst)
        {
            Assert.Single(fs.GetFiles("", "a"));
        }

        Assert.False(fs.FileExists("a"));
        Assert.Throws<FileNotFoundException>(() => fs.GetUnixFileInfo("a"));
        Assert.False(fs.Exists("b"));
        Assert.Equal("a", Path.GetFileName(Assert.Single(fs.GetFileSystemEntries(""))));
        var reads = raw.Blocks.Count;
        Assert.False(fs.Exists("b"));
        Assert.False(fs.Exists("a"));
        Assert.Equal(reads, raw.Blocks.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnrelatedLeafDamageDoesNotInvalidatePointLookup(bool enumerateFirst)
    {
        var image = Image(node: true);
        Data(image, 2)[100] ^= 1;
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        if (enumerateFirst)
        {
            Assert.Throws<IOException>(() => fs.GetFiles("").ToArray());
        }

        raw.Blocks.Clear();
        Assert.True(fs.FileExists("b"));
        Assert.DoesNotContain(2, raw.Blocks);
        Assert.Throws<IOException>(() => fs.GetUnixFileInfo("c"));
        Assert.Throws<IOException>(() => fs.GetRawDirectoryEntries([]).First());
        Assert.Equal(11, fs.GetRawFileInfo(["b"u8.ToArray()]).UnixInfo.Inode);
        Assert.Throws<IOException>(() => fs.GetRawFileInfo(["c"u8.ToArray()]));
        Assert.Throws<IOException>(() => fs.GetFiles("").First());
        Assert.False(fs.Exists("missing"));
        Assert.True(fs.Exists("b"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DecreasingKeysKeepOriginalLookupSlots(bool listFirst)
    {
        var image = Image(checksum: false);
        var root = Data(image, 0);
        Slots(root, 32, false, 1, 2, 2);
        Put32(root, 40, uint.MaxValue);
        Put32(root, 48, 0x80000000);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        if (listFirst)
        {
            Assert.Equal(2, fs.GetFiles("").Count());
        }

        Assert.False(fs.FileExists("c"));
        Assert.True(fs.FileExists("b"));
        Assert.Equal(2, fs.GetFiles("").Count());
        Assert.Throws<FileNotFoundException>(() => fs.GetUnixFileInfo("c"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MixedDisplayIdentitiesReuseVerifiedRoutes(bool listFirst)
    {
        var image = Image();
        Name(image, 1, "x"u8);
        Name(image, 2, "a:b"u8);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        if (listFirst)
        {
            Assert.Equal(2, fs.GetFiles("").Count());
        }

        Assert.True(fs.Exists("a_b"));
        Assert.False(fs.Exists("a:b"));
        Assert.True(fs.Exists("x"));
        Assert.False(fs.Exists("not_here"));
        Assert.True(fs.FileExists("a_b"));
        Assert.Equal(new[] { 0, 1, 2 }, raw.Blocks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StoredLengthControlsLossyLookup(bool listFirst)
    {
        var image = Image();
        Name(image, 2, Enumerable.Repeat((byte)0xfe, 255).ToArray());
        var display = new string('\ufffd', 255);
        Assert.True(Encoding.UTF8.GetByteCount(display) > 255);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        if (listFirst)
        {
            Assert.Contains(display, fs.GetFiles("").Select(Path.GetFileName));
        }

        Assert.True(fs.FileExists(display));
        Assert.False(fs.Exists(display + "x"));
        Assert.True(fs.Exists(display));
        Assert.False(fs.Exists(new string('x', 256)));
        using var exact = new MemoryStream(image, writable: false);
        using var byteFs = new ExtFileSystem(exact);
        Assert.Equal(11, byteFs.GetRawFileInfo([Enumerable.Repeat((byte)0xfe, 255).ToArray()]).UnixInfo.Inode);
        Assert.Equal(new[] { 0, 1, 2 }, raw.Blocks);
    }

    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(1, 1, 2)]
    [InlineData(2, 1, 1)]
    [InlineData(0, 2, 2)]
    [InlineData(1, 2, 1)]
    [InlineData(2, 2, 2)]
    [InlineData(1, 3, 1)]
    [InlineData(1, 0, 2)]
    public void RootVersionAndSignednessSelectLeaf(int version, int flags, int block)
    {
        var image = Image();
        var header = image.AsSpan(Block, Block);
        header[252] = (byte)((version + 1) % 3);
        Put32(header, 352, (uint)flags);
        SuperBlockChecksumTest.UpdateChecksum(header);
        var root = Data(image, 0);
        root[28] = (byte)version;
        Seal(root, 32);
        Name(image, block, "ä"u8);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.False(fs.Exists("absent"));
        raw.Blocks.Clear();
        Assert.True(fs.FileExists("ä"));
        Assert.Equal(new[] { block }, raw.Blocks);
        Assert.Contains("ä", fs.GetFiles("").Select(Path.GetFileName));
        Assert.True(fs.FileExists("ä"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ContinueOnlyAcrossMatchingMajor(bool damaged)
    {
        var image = Image();
        Split(Data(image, 0), 32, true, 0x039c796d);
        Name(image, 1, "x"u8);
        Name(image, 2, "b"u8);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        if (damaged)
        {
            Data(image, 2)[90] ^= 1;
            Assert.Throws<IOException>(() => fs.Exists("b"));
        }
        else
        {
            Assert.True(fs.Exists("b"));
            Assert.Equal(new[] { 0, 1, 2 }, raw.Blocks);
            Assert.Equal(2, fs.GetFiles("").Count());
            Assert.True(fs.Exists("b"));
            Assert.False(fs.Exists("x"));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MatchingLeafStopsBeforeDamagedContinuation(bool match)
    {
        var image = Image();
        Split(Data(image, 0), 32, true, 0x039c796d);
        if (!match)
        {
            Name(image, 1, "x"u8);
        }

        Data(image, 2)[90] ^= 1;
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        if (match)
        {
            Assert.True(fs.Exists("b"));
            Assert.Equal(new[] { 0, 1 }, raw.Blocks);
        }
        else
        {
            Assert.Throws<IOException>(() => fs.Exists("b"));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void IndexedRecursionMatchesSuccessiveParentListings(int scenario)
    {
        var image = Image();
        Name(image, 1, "a"u8, 12);
        Name(image, 2, "c"u8, 12);
        var child = image.AsSpan((5 * Block) + (11 * 128), 128);
        Put32(child, 4, Block);
        Put32(child, 40, First + 3);
        InodeChecksumTest.UpdateChecksum(child, 12, Seed);
        Name(image, 3, "x"u8);
        DirectoryChecksumTest.Protect(Data(image, 3), Seed, 12, 0);
        switch (scenario)
        {
            case 2:
                Name(image, 1, "b"u8, 12);
                Data(image, 3)[99] ^= 1;
                break;
            case 3:
                Name(image, 1, "a_b"u8);
                Name(image, 2, "a:b"u8, 12);
                break;
        }

        foreach (var pattern in new[] { "*", "a", "x", "z" })
        {
            foreach (var (directories, files) in new[] { (true, false), (false, true), (true, true) })
            {
                using var referenceStream = new MemoryStream(image, writable: false);
                using var reference = new ExtFileSystem(referenceStream);
                using var raw = new TraceStream(image, Block);
                using var fs = new ExtFileSystem(raw);
                if (scenario == 1)
                {
                    Assert.Single(fs.GetFiles("c"));
                    Assert.Single(reference.GetFiles("c"));
                }

                var expected = new List<string>();
                var actual = new List<string>();
                var refusal = Record.Exception(() => expected.AddRange(
                    DirectoryChecksumTest.Walk(reference, "", pattern, directories, files)));
                var error = Record.Exception(() =>
                {
                    var results = (directories, files) switch
                    {
                        (true, false) => fs.GetDirectories("", pattern, SearchOption.AllDirectories),
                        (false, true) => fs.GetFiles("", pattern, SearchOption.AllDirectories),
                        _ => fs.GetFileSystemEntries("", pattern, SearchOption.AllDirectories)
                    };
                    actual.AddRange(results);
                });
                Assert.Equal(expected, actual);
                Assert.Equal(refusal?.Message, error?.Message);
                Assert.Equal(refusal?.GetType(), error?.GetType());
                if (scenario < 2)
                {
                    Assert.IsType<DirectoryNotFoundException>(error);
                    Assert.False(fs.DirectoryExists("a"));
                    Assert.Throws<FileNotFoundException>(() => fs.GetUnixFileInfo("a"));
                    Assert.True(fs.DirectoryExists("c"));
                }
                else
                {
                    Assert.IsType<IOException>(error);
                    if (scenario == 3)
                    {
                        Assert.Empty(actual);
                        Assert.Throws<IOException>(() => fs.DirectoryExists("a_b"));
                        Assert.DoesNotContain(3, raw.Blocks);
                    }
                }
            }
        }
    }

    [Fact]
    public void DisposalBeforeIndexedDescentDoesNotProbeTheChild()
    {
        var image = Image();
        Name(image, 1, "a"u8, 12);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        using (var partial = fs.GetDirectories("", "*", SearchOption.AllDirectories).GetEnumerator())
        {
            Assert.True(partial.MoveNext());
            Assert.Equal("a", Path.GetFileName(partial.Current));
        }

        Assert.Single(fs.Root.GetDirectories("a"));
        Assert.False(fs.DirectoryExists("a"));
        Assert.Throws<DirectoryNotFoundException>(() => fs.GetFiles("", "z", SearchOption.AllDirectories).ToArray());
        Assert.True(fs.FileExists("c"));
        Assert.Equal(new[] { 0, 1, 2 }, raw.Blocks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DisplayConflictsIncludeFilteredRecords(bool sameInode)
    {
        var image = Image();
        Name(image, 1, "a:b"u8);
        Name(image, 2, "a_b"u8, sameInode ? 11u : 12u);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.Exists("a_b"));
        Assert.Throws<IOException>(() => fs.GetFileSystemEntries("").ToArray());
        Assert.Throws<IOException>(() => fs.GetUnixFileInfo("a_b"));
        // a:b is physically in leaf 1 but hashes to leaf 2. A display match cannot rescue it.
        Assert.Throws<FileNotFoundException>(() => fs.GetRawFileInfo(["a:b"u8.ToArray()]));
        Assert.Contains(fs.GetRawDirectoryEntries([]), entry => entry.GetNameBytes().SequenceEqual("a:b"u8.ToArray()));
        Assert.Throws<FileNotFoundException>(() => fs.GetRawFileInfo(["a:b"u8.ToArray()]));
        Assert.Throws<IOException>(() => fs.Exists("a_b"));
    }

    [Theory]
    [InlineData(0x039c796b, 2)]
    [InlineData(0x039c796c, 2)]
    [InlineData(0x039c796d, 1)]
    [InlineData(0x039c796e, 1)]
    public void ProbePreservesTheLowBoundaryBit(int boundary, int expected)
    {
        var image = Image();
        Split(Data(image, 0), 32, true, (uint)boundary);
        if (expected == 2)
        {
            Name(image, 1, "x"u8);
            Name(image, 2, "b"u8);
        }

        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("b"));
        Assert.Equal(new[] { 0, expected }, raw.Blocks);
        Assert.Equal(2, fs.GetFiles("").Count());
        Assert.True(fs.FileExists("b"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RawIndexedAliasesCannotAuthorizeAnUnreachableChild(bool warm)
    {
        var image = Image();
        Name(image, 1, "a"u8, 12);
        Name(image, 2, "c"u8, 12);
        var child = image.AsSpan((5 * Block) + (11 * 128), 128);
        Put32(child, 4, Block);
        Put32(child, 40, First + 3);
        InodeChecksumTest.UpdateChecksum(child, 12, Seed);
        Name(image, 3, "x"u8);
        DirectoryChecksumTest.Protect(Data(image, 3), Seed, 12, 0);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        if (warm)
        {
            Assert.Single(fs.GetFiles("c"));
            Assert.Single(fs.GetRawDirectoryEntries(["c"u8.ToArray()]));
        }

        raw.Blocks.Clear();
        var first = fs.GetRawDirectoryEntries([]).First();
        Assert.Equal("a"u8.ToArray(), first.GetNameBytes());
        Assert.Equal(12, first.Inode);
        Assert.Throws<FileNotFoundException>(() => fs.GetRawExtendedAttributesNoFollow([first.GetNameBytes()]));
        Assert.Throws<FileNotFoundException>(() => fs.GetExtendedAttributeNoFollow("a", 1, []));
        Assert.Throws<DirectoryNotFoundException>(() => fs.GetRawDirectoryEntries([first.GetNameBytes()]));
        Assert.Throws<FileNotFoundException>(() => fs.GetRawFileInfo([first.GetNameBytes()]));
        Assert.Throws<FileNotFoundException>(() => fs.ReadRawLink([first.GetNameBytes()]));
        Assert.Throws<FileNotFoundException>(() => fs.GetFileInfoNoFollow("a"));
        Assert.Throws<DirectoryNotFoundException>(() => fs.GetRawFileInfoNoFollow([first.GetNameBytes(), "x"u8.ToArray()]));
        Assert.DoesNotContain(3, raw.Blocks);
        Assert.Equal(11, fs.GetRawFileInfo(["c"u8.ToArray(), "x"u8.ToArray()]).UnixInfo.Inode);
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(4096)]
    [InlineData(65536)]
    public void DeepProbesRetainOnlyTwoNodesAndAlwaysReadCandidateLeaves(int size)
    {
        var image = DeepIndex(size);
        var original = (byte[])image.Clone();
        using var raw = new TraceStream(image, size);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("b"));
        Assert.Equal(new[] { 0, 5, 3, 1 }, raw.Blocks);
        raw.Blocks.Clear();
        Assert.True(fs.FileExists("c"));
        Assert.True(fs.FileExists("b"));
        Assert.Equal(new[] { 6, 4, 2, 5, 3, 1 }, raw.Blocks);

        // A failed switch of views cannot evict the successful string probe.
        raw.Blocks.Clear();
        raw.FailBlock = 2;
        Assert.Throws<EndOfStreamException>(() => fs.GetRawFileInfo(["c"u8.ToArray()]));
        Assert.Equal(new[] { 0, 6, 4, 2 }, raw.Blocks);
        raw.Blocks.Clear();
        Assert.False(fs.Exists("a"));
        Assert.DoesNotContain(0, raw.Blocks);
        var miss = raw.Blocks.ToArray();
        raw.Blocks.Clear();
        Assert.False(fs.Exists("a"));
        Assert.Equal(miss.Last(), Assert.Single(raw.Blocks));
        Assert.Equal(original, image);
    }

    [Fact]
    public void SharedLowerNodeMustBeValidatedAgainstEachInheritedBoundary()
    {
        var image = DeepIndex();
        Slots(Data(image, 6), 8, true, 3);
        Split(Data(image, 3), 8, true, 0x7fffffff);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("b"));
        for (var pass = 0; pass < 2; pass++)
        {
            raw.Blocks.Clear();
            Assert.Contains("decreasing", Assert.Throws<IOException>(() => fs.FileExists("c")).Message);
            Assert.Equal(new[] { 6, 3 }, raw.Blocks);
        }
    }

    [Fact]
    public void WarmProbeFailurePreservesPriorNodesAndRetriesUnpublishedOnes()
    {
        using var raw = new TraceStream(TwoNodes(0x80000000), Block);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("b"));
        raw.Blocks.Clear();
        raw.FailBlock = 2;
        Assert.Throws<EndOfStreamException>(() => fs.FileExists("c"));
        Assert.True(fs.FileExists("c"));
        Assert.Equal(new[] { 4, 2, 4, 2 }, raw.Blocks);

        raw.Blocks.Clear();
        raw.FailBlock = 0;
        Assert.True(fs.FileExists("b"));
        Assert.True(fs.FileExists("c"));
        Assert.Equal(new[] { 1, 2 }, raw.Blocks);
        Assert.Throws<EndOfStreamException>(() => fs.GetFiles("").ToArray());
        Assert.Equal(new[] { 1, 2, 0 }, raw.Blocks);
        raw.Blocks.Clear();
        Assert.True(fs.FileExists("b"));
        Assert.Equal(new[] { 1 }, raw.Blocks);
        Assert.Equal(2, fs.GetFiles("").Count());
    }

    [Fact]
    public void WarmCollisionMissRevalidatesBothLeavesAndRetriesAfterFailure()
    {
        var image = TwoNodes(0x039c796d);
        Name(image, 1, "x"u8);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.False(fs.Exists("b"));
        Assert.Equal(new[] { 0, 3, 1, 4, 2 }, raw.Blocks);
        raw.Blocks.Clear();
        raw.FailBlock = 2;
        Assert.Throws<EndOfStreamException>(() => fs.Exists("b"));
        Assert.False(fs.Exists("b"));
        Assert.Equal(new[] { 1, 2, 1, 2 }, raw.Blocks);
    }

    private static byte[] TwoNodes(uint boundary, bool checksum = true)
    {
        var image = Image(checksum: checksum, node: true);
        var inode = RootInode(image);
        Put32(inode, 4, 5 * Block);
        Put32(inode, 56, First + 4);
        InodeChecksumTest.UpdateChecksum(inode, 2, Seed);
        var root = Data(image, 0);
        Slots(root, 32, checksum, 3, 4);
        Put32(root, 40, boundary);
        if (checksum)
        {
            Seal(root, 32);
        }

        Slots(Data(image, 3), 8, checksum, 1);
        var other = Data(image, 4);
        Put16(other, 4, Block);
        Slots(other, 8, checksum, 2);
        return image;
    }

    [Theory]
    [InlineData(3, 0x80000001u, "b", "c")]
    [InlineData(4, 0x7fffffffu, "c", "b")]
    public void SelectedNodeMustRespectBothParentBoundaries(int node, uint boundary, string selected, string unrelated)
    {
        var image = TwoNodes(0x80000000);
        Split(Data(image, node), 8, true, boundary);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        for (var pass = 0; pass < 2; pass++)
        {
            raw.Blocks.Clear();
            Assert.Throws<IOException>(() => fs.GetRawFileInfo([Encoding.ASCII.GetBytes(selected)]));
            Assert.Equal(11, fs.GetRawFileInfo([Encoding.ASCII.GetBytes(unrelated)]).UnixInfo.Inode);
            raw.Blocks.Clear();
            Assert.Contains("decreasing", Assert.Throws<IOException>(() => fs.FileExists(selected)).Message);
            // The second raw hit uses lastMatch and leaves the string view warm.
            Assert.Equal(pass == 0 ? new[] { 0, node } : new[] { node }, raw.Blocks);
            raw.Blocks.Clear();
            Assert.True(fs.FileExists(unrelated));
            Assert.DoesNotContain(node, raw.Blocks);
            Assert.Throws<IOException>(() => fs.GetFiles("").ToArray());
        }
    }

    [Theory]
    [InlineData(0x039c796cu, true)]
    [InlineData(0x039c796du, false)]
    public void ContinuationInheritsTheUnmaskedParentBoundary(uint boundary, bool decreasing)
    {
        var image = TwoNodes(0x039c796d);
        Name(image, 1, "x"u8);
        Name(image, 2, "b"u8);
        var node = Data(image, 4);
        Slots(node, 8, true, 2, 2);
        Put32(node, 16, boundary);
        Seal(node, 8);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        if (decreasing)
        {
            Assert.Throws<IOException>(() => fs.FileExists("b"));
            Assert.Equal(new[] { 0, 3, 1, 4 }, raw.Blocks);
            Assert.Throws<IOException>(() => fs.GetFiles("").ToArray());
        }
        else
        {
            Assert.True(fs.FileExists("b"));
            Assert.Equal(new[] { 0, 3, 1, 4, 2 }, raw.Blocks);
            Assert.Equal(2, fs.GetFiles("").Count());
            Assert.True(fs.FileExists("b"));
        }
    }

    [Fact]
    public void LegacyInheritedDecreaseRestartsOnlyEnumeration()
    {
        var image = TwoNodes(0x80000000, false);
        var node = Data(image, 4);
        Slots(node, 8, false, 2, 1);
        Put32(node, 16, 0x7fffffff);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.False(fs.FileExists("c"));
        Assert.Equal(new[] { 0, 4, 1 }, raw.Blocks);
        Assert.Equal(2, fs.GetFiles("").Count());
        raw.Blocks.Clear();
        Assert.False(fs.FileExists("c"));
        Assert.Equal(new[] { 0, 4, 1 }, raw.Blocks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CollisionCanCrossAnInteriorBoundary(bool failNext)
    {
        var image = TwoNodes(0x039c796d);
        Name(image, 1, "x"u8);
        Name(image, 2, "b"u8);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        if (failNext)
        {
            raw.FailBlock = 4;
            Assert.Throws<EndOfStreamException>(() => fs.FileExists("b"));
            Assert.Equal(new[] { 0, 3, 1, 4 }, raw.Blocks);
            raw.Blocks.Clear();
        }

        Assert.True(fs.FileExists("b"));
        Assert.Equal(new[] { 0, 3, 1, 4, 2 }, raw.Blocks);
        Assert.Equal(2, fs.GetFiles("").Count());
        Assert.True(fs.FileExists("b"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MatchingCandidateChecksWholeVisitedPrefix(bool sameLeaf)
    {
        var image = Image();
        Split(Data(image, 0), 32, true, 0x039c796d);
        Name(image, 1, "x"u8);
        Name(image, 2, "b"u8);
        var leaf = Data(image, 2);
        Put16(leaf, 4, 12);
        Put32(leaf, 12, 11);
        Put16(leaf, 16, Block - 24);
        leaf[18] = 1;
        leaf[20] = (byte)(sameLeaf ? 'b' : 'x');
        DirectoryChecksumTest.Protect(leaf, Seed, 2, 17);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.FileExists("b"));
        Assert.Throws<IOException>(() => fs.GetFiles("").ToArray());
        Assert.Throws<IOException>(() => fs.GetRawFileInfo(["b"u8.ToArray()]));
        Assert.Throws<IOException>(() => fs.FileExists("b"));
    }

    // libext2fs 1.47.2 major keys for the byte sequence 80,81,... with seed 00..0f.
    // Only the exact even major selects block 2. This also exercises repeated leaf IDs.
    [Theory]
    [InlineData(0, 255, 0xc8044ef2u)]
    [InlineData(1, 31, 0x3499aea0u)]
    [InlineData(1, 32, 0x982ecac2u)]
    [InlineData(1, 33, 0x340c0bccu)]
    [InlineData(2, 15, 0x7e943cceu)]
    [InlineData(2, 16, 0x6c04c21cu)]
    [InlineData(2, 17, 0x624c0ea4u)]
    [InlineData(3, 255, 0x5ced7eb8u)]
    [InlineData(4, 31, 0xb5b43d64u)]
    [InlineData(4, 32, 0x380b3718u)]
    [InlineData(4, 33, 0x5f84e51eu)]
    [InlineData(5, 15, 0xa73406e4u)]
    [InlineData(5, 16, 0x0d3671c6u)]
    [InlineData(5, 17, 0x3c41a2bau)]
    public void SeededHashUsesStoredBytes(int version, int length, uint major)
    {
        var image = Image();
        var header = image.AsSpan(Block, Block);
        for (var i = 0; i < 16; i++)
        {
            header[236 + i] = (byte)i;
        }

        Put32(header, 352, version < 3 ? 1u : 2u);
        SuperBlockChecksumTest.UpdateChecksum(header);
        var root = Data(image, 0);
        root[28] = (byte)(version % 3);
        Slots(root, 32, true, 1, 2, 1);
        Put32(root, 40, major);
        Put32(root, 48, major + 2);
        Seal(root, 32);
        var bytes = Enumerable.Range(0, length).Select(i => (byte)(128 + (i % 100))).ToArray();
        Name(image, 2, bytes);
        var encoding = Encoding.GetEncoding(28591);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw, new DiscUtils.FileSystemParameters { FileNameEncoding = encoding });
        using var exact = new TraceStream(image, Block);
        using var byteFs = new ExtFileSystem(exact);
        Assert.Equal(11, byteFs.GetRawFileInfo([bytes]).UnixInfo.Inode);
        Assert.Equal(new[] { 0, 2 }, exact.Blocks);
        Assert.Contains(byteFs.GetRawDirectoryEntries([]), entry => entry.GetNameBytes().SequenceEqual(bytes));
        Assert.Equal(11, byteFs.GetRawFileInfo([bytes]).UnixInfo.Inode);
        var name = encoding.GetString(bytes);
        Assert.True(fs.FileExists(name));
        Assert.Contains(name, fs.GetFiles("").Select(Path.GetFileName));
        Assert.True(fs.Exists(name));
        Assert.Equal(new[] { 0, 1, 2 }, raw.Blocks);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(47)]
    public void InvalidStoredNameIsScopedToRequiredLeaves(int value)
    {
        var image = Image();
        Name(image, 2, new byte[] { (byte)value });
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("b"));
        Assert.Throws<IOException>(() => fs.FileExists("c"));
        Assert.Throws<IOException>(() => fs.GetFiles("").ToArray());
        Assert.Throws<IOException>(() => fs.FileExists("_"));
        Assert.True(fs.FileExists("b"));
    }

    [Fact]
    public void EmptyBatchKeepsItsLowerBound()
    {
        var image = Image();
        var inode = RootInode(image);
        Put32(inode, 4, Block * 4);
        Put32(inode, 52, First + 3);
        InodeChecksumTest.UpdateChecksum(inode, 2, Seed);
        var root = Data(image, 0);
        Slots(root, 32, true, 1, 2, 3);
        Put32(root, 40, 0x40000000);
        Put32(root, 48, 0x80000000);
        Seal(root, 32);
        Name(image, 2, "c"u8, 0);
        Name(image, 3, "x"u8);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.False(fs.Exists("x"));
        Assert.Equal(new[] { "b", "x" }, fs.GetFiles("").Select(Path.GetFileName));
        Assert.False(fs.Exists("x"));
    }

    [Fact]
    public void DecreasingLegacyListingCannotAuthorizeSanitizedIdentity()
    {
        var image = Image(checksum: false);
        var root = Data(image, 0);
        Slots(root, 32, false, 1, 2, 2);
        Put32(root, 40, uint.MaxValue);
        Put32(root, 48, 0x80000000);
        Name(image, 2, "a:b"u8);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.False(fs.Exists("a_b"));
        Assert.Contains("a_b", fs.GetFiles("").Select(Path.GetFileName));
        Assert.Contains(fs.GetRawDirectoryEntries([]), entry => entry.GetNameBytes().SequenceEqual("a:b"u8.ToArray()));
        Assert.Throws<FileNotFoundException>(() => fs.GetRawFileInfo(["a:b"u8.ToArray()]));
        Assert.False(fs.Exists("a_b"));
        Assert.True(fs.FileExists("b"));
    }

    [Fact]
    public void CleanCollisionMissExhaustsOnlyApplicableLeaves()
    {
        var image = Image();
        Split(Data(image, 0), 32, true, 0x039c796d);
        Name(image, 1, "x"u8);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.False(fs.Exists("b"));
        Assert.Equal(new[] { 0, 1, 2 }, raw.Blocks);
        raw.Blocks.Clear();
        Assert.Throws<FileNotFoundException>(() => fs.OpenFile("b", FileMode.Open, FileAccess.Read));
        Assert.Equal(new[] { 1, 2 }, raw.Blocks);
        raw.Blocks.Clear();
        Assert.Throws<FileNotFoundException>(() => fs.OpenRawFile(["b"u8.ToArray()]));
        Assert.Equal(new[] { 0, 1, 2 }, raw.Blocks);
        raw.Blocks.Clear();
        Assert.True(fs.FileExists("c"));
        Assert.True(fs.FileExists("c"));
        Assert.Equal(new[] { 0, 2 }, raw.Blocks);
    }

    [Fact]
    public void SelectedPathAvoidsInvalidSiblingPointer()
    {
        var image = Image();
        var root = Data(image, 0);
        Put32(root, 44, 3);
        Seal(root, 32);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.Exists("b"));
        Assert.False(fs.Exists("missing"));
        Assert.Throws<IOException>(() => fs.Exists("c"));
        Assert.Throws<IOException>(() => fs.GetFiles("").ToArray());
        Assert.True(fs.FileExists("b"));
        Assert.DoesNotContain(3, raw.Blocks);
    }

    [Fact]
    public async Task PointOpenRetainsOrdinaryReadSemantics()
    {
        var image = Image();
        Data(image, 2)[100] ^= 1;
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        using var stream = fs.OpenFile("b", FileMode.Open, FileAccess.Read);
        var data = new byte[1];
        Assert.Equal(0, stream.Read(data, 0, 1));
        Assert.Equal(0, await stream.ReadAsync(data, 0, 1));
        Assert.Throws<IOException>(() => fs.OpenFile("c", FileMode.Open, FileAccess.Read));
    }

    private static byte[] DeepIndex(int size = Block, bool checksum = true, uint boundary = 0x80000000)
    {
        var image = Image(size, checksum, true);
        var header = image.AsSpan(Block, Block);
        Put32(header, 96, checksum ? 0x6000u : 0x4000u);
        SuperBlockChecksumTest.UpdateChecksum(header);
        var inode = image.AsSpan((5 * size) + 128, 128);
        Put32(inode, 4, (uint)(7 * size));
        for (var i = 4; i <= 6; i++)
        {
            Put32(inode, 40 + (4 * i), (uint)(First + i));
            Put16(Data(image, i, size), 4, size);
        }

        InodeChecksumTest.UpdateChecksum(inode, 2, Seed);
        var root = Data(image, 0, size);
        root[30] = 2;
        Slots(root, 32, checksum, 5, 6);
        Put32(root, 40, boundary);
        if (checksum)
        {
            Seal(root, 32);
        }

        Slots(Data(image, 5, size), 8, checksum, 3);
        Slots(Data(image, 6, size), 8, checksum, 4);
        Slots(Data(image, 3, size), 8, checksum, 1);
        Slots(Data(image, 4, size), 8, checksum, 2);
        return image;
    }

    [Theory]
    [InlineData(1024, true)]
    [InlineData(1024, false)]
    [InlineData(4096, true)]
    [InlineData(4096, false)]
    [InlineData(65536, true)]
    [InlineData(65536, false)]
    public void LargeDirectoryUsesOnlySelectedPath(int size, bool checksum)
    {
        var image = DeepIndex(size, checksum);
        using var raw = new TraceStream(image, size);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("c"));
        Assert.Equal(new[] { 0, 6, 4, 2 }, raw.Blocks);
        Assert.Equal(new[] { "b", "c" }, fs.GetFiles("").Select(Path.GetFileName));
        Assert.True(fs.FileExists("b"));
        Assert.False(fs.Exists("a"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(3)]
    [InlineData(1)]
    public void LargeDirectoryCorruptionIsScopedToVisitedBlocks(int block)
    {
        var image = DeepIndex();
        Data(image, block)[^1] ^= 1;
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.GetFiles("").First());
        Assert.Throws<IOException>(() => fs.FileExists("b"));
        if (block != 0)
        {
            Assert.True(fs.FileExists("c"));
        }
    }

    [Fact]
    public void LargeDirectoryCollisionClimbsTwoLevels()
    {
        var image = DeepIndex(boundary: 0x039c796d);
        Name(image, 1, "x"u8);
        Name(image, 2, "b"u8);
        using var raw = new TraceStream(image, Block) { FailBlock = 4 };
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<EndOfStreamException>(() => fs.FileExists("b"));
        raw.Blocks.Clear();
        Assert.True(fs.FileExists("b"));
        Assert.Equal(new[] { 0, 5, 3, 1, 6, 4, 2 }, raw.Blocks);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(255, true)]
    public void LargeDirectoryDepthIsFeatureGated(int depth, bool large)
    {
        var image = DeepIndex();
        var header = image.AsSpan(Block, Block);
        Put32(header, 96, large ? 0x6000u : 0x2000u);
        SuperBlockChecksumTest.UpdateChecksum(header);
        var root = Data(image, 0);
        root[30] = (byte)depth;
        if (depth < 2)
        {
            Split(root, 32, true);
            if (depth == 1)
            {
                Put32(root, 36, 3);
                Put32(root, 44, 4);
            }
        }

        Seal(root, 32);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        if (depth < 2)
        {
            Assert.True(fs.FileExists("b"));
            Assert.Equal(2, fs.GetFiles("").Count());
        }
        else
        {
            Assert.Contains("depth", Assert.Throws<IOException>(() => fs.FileExists("b")).Message);
            Assert.Equal(new[] { 0 }, raw.Blocks);
            Assert.Throws<IOException>(() => fs.GetFiles("").ToArray());
        }
    }

    [Theory]
    [InlineData(0L, true)]
    [InlineData(2147483648L, true)]
    [InlineData(4294967295L, true)]
    [InlineData(4294967296L, true)]
    [InlineData(4294967297L, false)]
    [InlineData(17247252480L, true)]
    [InlineData(17247252481L, true)]
    [InlineData(long.MinValue, true)]
    public void LargeDirectorySizeUsesBothWordsOnlyWhenEnabled(long length, bool large)
    {
        var image = Image(checksum: false);
        Put32(image, Block + 96, large ? 0x4000u : 0u);
        var inode = image.AsSpan((5 * Block) + (11 * 128), 128);
        Put32(inode, 4, unchecked((uint)length));
        Put32(inode, 108, unchecked((uint)(length >> 32)));
        Name(image, 1, "b"u8, 12);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        if (length is < 0 or > 17247252480L)
        {
            Assert.Throws<IOException>(() => fs.GetRawFileInfo(["b"u8.ToArray()]));
        }
        else
        {
            Assert.Equal(large ? length : unchecked((uint)length), fs.GetRawFileInfo(["b"u8.ToArray()]).Length);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void LargeDirectoryRejectsAncestorNodeOrOutsideLeaf(int child)
    {
        var image = DeepIndex();
        Slots(Data(image, 3), 8, true, (uint)child);
        Reject(image);
    }

    [Theory]
    [InlineData(3, 0x80000001u, "b", "c")]
    [InlineData(4, 0x7fffffffu, "c", "b")]
    public void LargeDirectoryPropagatesBoundsThroughOnlyChild(int node, uint hash, string selected, string other)
    {
        var image = DeepIndex();
        Split(Data(image, node), 8, true, hash);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists(other));
        Assert.DoesNotContain(node, raw.Blocks);
        Assert.Throws<IOException>(() => fs.GetRawDirectoryEntries([]).ToArray());
        Assert.Contains("decreasing", Assert.Throws<IOException>(() => fs.FileExists(selected)).Message);
        Assert.True(fs.FileExists(other));
    }

    [Fact]
    public void LargeDirectoryLegacyDecreaseKeepsOriginalProbe()
    {
        var image = DeepIndex(checksum: false);
        var node = Data(image, 4);
        Slots(node, 8, false, 2, 1);
        Put32(node, 16, 0x7fffffff);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.False(fs.FileExists("c"));
        Assert.Equal(2, fs.GetFiles("").Count());
        Assert.False(fs.FileExists("c"));
    }

    [Fact]
    public void LargeDirectoryCollisionWithinParentExhaustsOnlyMatchingChain()
    {
        var image = DeepIndex();
        var node = Data(image, 5);
        Slots(node, 8, true, 3, 4);
        Put32(node, 16, 0x039c796d);
        Seal(node, 8);
        Name(image, 1, "x"u8);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.False(fs.FileExists("b"));
        Assert.Equal(new[] { 0, 5, 3, 1, 4, 2 }, raw.Blocks);
        // Full traversal also sees the repeated node through the unrelated parent.
        Assert.Throws<IOException>(() => fs.GetFiles("").First());
        Assert.False(fs.FileExists("b"));
    }

    [Theory]
    [InlineData(124)]
    [InlineData(125)]
    public void LargeDirectoryBoundsRepeatedRoutes(int count)
    {
        // 124 root slots times 127 node slots is the old 1 KiB fanout.
        // Map distinct logical nodes to one identical block to keep the image small.
        var image = DeepIndex(checksum: false);
        var inode = RootInode(image);
        Put32(inode, 4, (uint)((7 + count) * Block));
        for (var i = 7; i < 12; i++)
        {
            Put32(inode, 40 + (4 * i), First + 7);
        }

        Put32(inode, 88, 7);
        for (var i = 0; i < count - 5; i++)
        {
            Put32(image, (7 * Block) + (4 * i), First + 7);
        }

        Slots(Data(image, 0), 32, false, 5);
        var parent = Data(image, 5);
        Slots(parent, 8, false, Enumerable.Range(7, count).Select(i => (uint)i).ToArray());
        var node = Data(image, 7);
        Put16(node, 4, Block);
        Slots(node, 8, false, Enumerable.Repeat(1u, 127).ToArray());
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        if (count == 124)
        {
            Assert.Single(fs.GetFiles(""));
            Assert.Single(raw.Blocks, b => b == 1);
        }
        else
        {
            Assert.Contains("slot limit", Assert.Throws<IOException>(() => fs.GetFiles("").First()).Message);
            Assert.DoesNotContain(1, raw.Blocks);
        }

        Assert.True(fs.FileExists("b"));
    }

    [Fact]
    public void LargeDirectoryRetriesAfterBatchIoThenChecksumFailure()
    {
        var image = DeepIndex();
        Data(image, 1)[^1] ^= 1;
        using var raw = new TraceStream(image, Block) { FailBlock = 2 };
        using var fs = new ExtFileSystem(raw);
        // Both adjacent blocks are transferred before their records are parsed.
        Assert.Throws<EndOfStreamException>(() => fs.GetFiles("").ToArray());
        Assert.Throws<IOException>(() => fs.GetFiles("").ToArray());
        Assert.True(fs.FileExists("c"));
        Data(image, 1)[^1] ^= 1;
        Assert.Equal(2, fs.GetFiles("").Count());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void LargeDirectoryRejectsAnInteriorBlockUsedAsLeafInEitherOrder(int order)
    {
        var image = DeepIndex();
        Slots(Data(image, order == 0 ? 3 : 4), 8, true, order == 0 ? 4u : 3u);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.Contains("used as leaf", Assert.Throws<IOException>(() => fs.GetFiles("").First()).Message);
        Assert.True(fs.FileExists(order == 0 ? "c" : "b"));
    }

    [Fact]
    public void LargeDirectoryUsesMaskedAddressesInFileOrderAndKeepsHashOrder()
    {
        var image = DeepIndex();
        Slots(Data(image, 5), 8, true, 0xf0000004);
        Slots(Data(image, 6), 8, true, 3);
        Slots(Data(image, 4), 8, true, 1);
        Slots(Data(image, 3), 8, true, 2);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(new[] { "b", "c" }, fs.GetFiles("").Select(Path.GetFileName));
        Assert.Equal(new[] { 0, 5, 6, 3, 4, 1, 2 }, raw.Blocks);
        Assert.True(fs.FileExists("b"));
        Assert.True(fs.FileExists("c"));
    }

    [Theory]
    [InlineData(3, 0)]
    [InlineData(3, 127)]
    [InlineData(5, 0)]
    [InlineData(5, 127)]
    public void LargeDirectoryChecksBothNodeCountsBeforeReadingSlots(int node, int count)
    {
        var image = DeepIndex();
        Put16(Data(image, node), 10, count);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.Contains("capacity or count", Assert.Throws<IOException>(() => fs.FileExists("b")).Message);
        Assert.True(fs.FileExists("c"));
        Assert.Throws<IOException>(() => fs.GetFiles("").ToArray());
    }

    [Fact]
    public void LargeDirectoryKeepsResidualIncompatibility()
    {
        var image = DeepIndex();
        var header = image.AsSpan(Block, Block);
        Put32(header, 96, 0x80006000);
        SuperBlockChecksumTest.UpdateChecksum(header);
        using var raw = new TraceStream(image, Block);
        Assert.Contains("2147483648", Assert.Throws<IOException>(() => new ExtFileSystem(raw)).Message);
        Assert.Empty(raw.Blocks);
    }

    private static Span<byte> RootInode(byte[] image) => image.AsSpan((5 * Block) + 128, 128);

    private static void Reject(byte[] image)
    {
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.GetFileSystemEntries("").First());
        Assert.Throws<IOException>(() => fs.Exists("b"));
    }

    private sealed class TraceStream(byte[] image, int size) : MemoryStream(image, writable: false)
    {
        internal List<int> Blocks { get; } = new();
        internal int FailBlock { get; set; } = -1;

        public override long Position
        {
            get => base.Position;
            set
            {
                if (value >= First * size)
                {
                    var block = (int)(value / size) - First;
                    Blocks.Add(block);
                    if (block == FailBlock)
                    {
                        FailBlock = -1;
                        throw new EndOfStreamException();
                    }
                }

                base.Position = value;
            }
        }
    }

    private static Span<byte> Data(byte[] image, int block, int size = Block)
        => image.AsSpan((First + block) * size, size);

    private static void Put16(Span<byte> data, int offset, int value)
        => BinaryPrimitives.WriteUInt16LittleEndian(data[offset..], (ushort)value);

    private static void Put32(Span<byte> data, int offset, uint value)
        => BinaryPrimitives.WriteUInt32LittleEndian(data[offset..], value);

    /// <summary>Replace the first leaf with a root, optionally pointing through a fourth block.</summary>
    private static byte[] Image(int size = Block, bool checksum = true, bool node = false)
    {
        var image = DirectoryChecksumTest.Image(size);
        var inode = image.AsSpan((5 * size) + 128, 128);
        Put32(inode, 32, 0x1000);
        if (!checksum)
        {
            Put32(image, Block + 96, 0);
            Put32(image, Block + 100, 0);
        }

        var root = Data(image, 0, size);
        root.Clear();
        Put32(root, 0, 2);
        Put16(root, 4, 12);
        root[6] = 1;
        root[8] = (byte)'.';
        Put32(root, 12, 2);
        Put16(root, 16, size - 12);
        root[18] = 2;
        root[20] = (byte)'.';
        root[21] = (byte)'.';
        root[28] = 1;
        root[29] = 8;
        if (node)
        {
            Put32(inode, 4, (uint)(4 * size));
            Put32(inode, 52, First + 3);
            root[30] = 1;
            Slots(root, 32, checksum, 3);
            var interior = Data(image, 3, size);
            Put16(interior, 4, size == 65536 ? ushort.MaxValue : size);
            Split(interior, 8, checksum);
        }
        else
        {
            Split(root, 32, checksum);
        }

        InodeChecksumTest.UpdateChecksum(inode, 2, Seed);
        return image;
    }

    private static void Slots(Span<byte> block, int offset, bool checksum, params uint[] children)
    {
        Put16(block, offset, (block.Length - offset - (checksum ? 8 : 0)) / 8);
        Put16(block, offset + 2, children.Length);
        for (var i = 0; i < children.Length; i++)
        {
            if (i != 0)
            {
                Put32(block, offset + (8 * i), 5);
            }

            Put32(block, offset + (8 * i) + 4, children[i]);
        }

        if (checksum)
        {
            Put32(block, block.Length - 8, 0xde00000c);
            Seal(block, offset);
        }
    }

    /// <summary>Assemble only the used prefix and the actual tail, leaving the CRC field zero.</summary>
    private static void Seal(Span<byte> block, int offset, uint metadataSeed = Seed, uint owner = 2, uint generation = 17)
    {
        var length = offset + (8 * BinaryPrimitives.ReadUInt16LittleEndian(block[(offset + 2)..]));
        var input = new byte[length + 8];
        block[..length].CopyTo(input);
        block[^8..^4].CopyTo(input.AsSpan(length));
        var seed = DirectoryChecksumTest.OwnerSeed(metadataSeed, owner, generation);
        Put32(block, block.Length - 4, SuperBlockChecksumTest.ReferenceCrc32C(seed, input));
    }
}