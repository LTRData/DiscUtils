using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.Ext;

namespace LibraryTests.Ext;

/// <summary>Exercise inode validation separately from name publication and external block reads.</summary>
public class InodeValidationTest
{
    private const int Block = 1024;
    private const int Root = 4 * Block + 128;
    private const int FileOffset = 4 * Block + 10 * 128;
    private const uint Seed = 0x12345678;

    // Inode 11 has two names. Inode 12 is an independent, readable sibling.
    private static byte[] Image(bool checksum = false, uint creator = 0)
        => InodeChecksumTest.CreateImage(128, 0, checksum, Seed, checksum, creator);

    private static void Put16(byte[] image, int offset, int value)
        => BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(offset), checked((ushort)value));

    private static void Put32(byte[] image, int offset, uint value)
        => BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(offset), value);

    [Theory]
    [InlineData(false, 0u, 36)]
    [InlineData(true, 1u, 36)]
    [InlineData(true, 0u, 128)]
    public void TypeClassificationReadsOnePrefixOrOneChecksummedRecord(bool checksum, uint creator, int bytes)
    {
        var image = Image(checksum, creator);
        using var raw = new GuardedImage(image, 25 * Block);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(3, fs.GetFileSystemEntries("").Count());
        Assert.Equal(0, raw.InodeSeeks);
        Assert.True(fs.FileExists("file"));
        Assert.Equal(FileOffset + bytes, raw.Position);
        Assert.True(fs.FileExists("file"));
        Assert.Equal(1, raw.InodeSeeks);
        Assert.Equal(11, fs.GetUnixFileInfo("file").Inode);
        Assert.Equal(2, raw.InodeSeeks);
        Assert.Equal(FileOffset + 128, raw.Position);
        Assert.Equal(0, raw.Attempts);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(9)]
    [InlineData(11)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    public void InvalidModeNeverUsesRegularDirentHint(int type)
    {
        var image = Image();
        Put16(image, FileOffset, (type << 12) | 0xfff);
        CheckHeaderFailure(image, "Invalid ext mode");
    }

    [Theory]
    [InlineData(false, 0u)]
    [InlineData(true, 0u)]
    [InlineData(true, 1u)]
    public void ReferencedZeroLinksFailEvenWithRecoveryAndOrphanMarkers(bool checksum, uint creator)
    {
        var image = Image(checksum, creator);
        image[Block + 96] |= 4;
        Put32(image, Block + 232, 11);
        Put16(image, FileOffset + 26, 0);
        if (checksum)
        {
            SuperBlockChecksumTest.UpdateChecksum(image.AsSpan(Block, Block));
            if (creator == 0)
            {
                InodeChecksumTest.UpdateChecksum(image.AsSpan(FileOffset, 128), 11, Seed);
            }
        }

        CheckHeaderFailure(image, "Invalid ext link count");
    }

    [Fact]
    public void ThreeAliasesOfADeletedInodeStayListedAndRetryIndependently()
    {
        var image = Image();
        Put32(image, 24 * Block + 28, 11);
        Put16(image, FileOffset + 26, 0);
        using var raw = new GuardedImage(image, 25 * Block);
        using var fs = new ExtFileSystem(raw);
        var names = fs.GetFileSystemEntries("").ToArray();
        Assert.Equal(3, names.Length);
        foreach (var name in names.Concat(Enumerable.Reverse(names)))
        {
            Assert.Throws<IOException>(() => fs.GetUnixFileInfo(name));
        }

        Assert.Equal(6, raw.InodeSeeks);
        Assert.Equal(names, fs.GetFileSystemEntries(""));
    }

    [Fact]
    public void CorruptChecksumTakesPrecedenceOverModeAndLinks()
    {
        var image = Image(true);
        Put16(image, FileOffset, 0);
        Put16(image, FileOffset + 26, 0);
        CheckHeaderFailure(image, "Invalid ext inode checksum");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(65000)]
    [InlineData(65535)]
    public void PositiveCountsSurviveAliasesAndDeletionTime(int links)
    {
        var image = Image();
        Put16(image, Root + 26, 1);
        Put16(image, FileOffset, 0x8fff);
        Put16(image, FileOffset + 26, links);
        Put32(image, FileOffset + 20, 1700000000);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(1, fs.GetUnixFileInfo("").LinkCount);
        Assert.Equal(links, fs.GetUnixFileInfo("alias").LinkCount);
        Assert.Equal(0xfff, (int)fs.GetUnixFileInfo("file").Permissions);
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("file"));
    }

    [Theory]
    [InlineData(12u)]
    [InlineData(16u)]
    [InlineData(17u)]
    [InlineData(0x7fffffffu)]
    public void ReservedNamesRemainListedButCannotResolveTheirInodes(uint first)
    {
        var image = Image(checksum: true);
        Put32(image, Block + 84, first);
        SuperBlockChecksumTest.UpdateChecksum(image.AsSpan(Block, Block));
        using var raw = new GuardedImage(image, FileOffset);
        using (var fs = new ExtFileSystem(raw))
        {
            var names = fs.GetFileSystemEntries("").Select(Path.GetFileName).ToArray();
            Assert.Equal(new[] { "file", "alias", "other" }, names);
            Assert.False(fs.Exists("missing"));
            if (first == 12)
            {
                Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("other"));
            }
            else
            {
                Assert.Throws<IOException>(() => fs.GetUnixFileInfo("other"));
            }

            Assert.Throws<IOException>(() => fs.FileExists("alias"));
            Assert.Throws<IOException>(() => fs.GetUnixFileInfo("file"));
            Assert.Throws<IOException>(() => fs.GetFiles("").ToArray());
            Assert.Throws<IOException>(() => fs.GetFileSystemEntries("", "*", SearchOption.AllDirectories).ToArray());
            Assert.Throws<IOException>(() => fs.OpenFile("alias", FileMode.Open, FileAccess.Read));
            Assert.Equal(names, fs.GetFileSystemEntries("").Select(Path.GetFileName));
        }

        using var reopened = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => reopened.GetUnixFileInfo("alias"));
        Assert.Throws<IOException>(() => reopened.FileExists("file"));
        Assert.Equal(0, raw.Attempts);
    }

    [Fact]
    public void ReservedMappingPreservesTypeOnlyAliasesAndRecursiveBoundaries()
    {
        var image = Image();
        Put32(image, FileOffset + 40, 4);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("alias"));
        Assert.Contains("reserved metadata", Assert.Throws<IOException>(() => fs.GetUnixFileInfo("file")).Message);
        Assert.Throws<IOException>(() => fs.GetFileLength("alias"));
        Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("other"));

        image = Image();
        const int child = FileOffset + 128;
        Put16(image, child, 0x41ed);
        Put32(image, child + 40, 4);
        CheckRecursiveRefusal(image, false, "reserved metadata");
    }

    [Fact]
    public void ReservedDirectoryCannotBeEnteredOrReachedThroughALink()
    {
        var image = Image();
        Put32(image, Block + 84, 12);
        Put16(image, FileOffset, 0x41ed);
        Put32(image, FileOffset + 4, Block);
        const int link = FileOffset + 128;
        Put16(image, link, 0xa1ff);
        Put32(image, link + 4, 4);
        Put32(image, link + 28, 0);
        "file"u8.CopyTo(image.AsSpan(link + 40));
        using var raw = new GuardedImage(image, FileOffset);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(3, fs.GetFileSystemEntries("").Count());
        Assert.Throws<IOException>(() => fs.GetFileSystemEntries("file").ToArray());
        Assert.Throws<IOException>(() => fs.GetFileSystemEntries("other").ToArray());
        Assert.Throws<IOException>(() => fs.GetDirectories("", "*", SearchOption.AllDirectories).ToArray());
        Assert.Equal(0, raw.Attempts);
    }

    [Theory]
    [InlineData(0x240)]
    [InlineData(0x244)]
    [InlineData(0x26c)]
    [InlineData(0x280)]
    public void InternalFilesCannotBeOpenedByAnyOrdinaryName(int field)
    {
        var image = Image();
        Put32(image, Block + field, 11);
        CheckHeaderFailure(image, "Invalid ext inode number");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(8)]
    [InlineData(10)]
    public void ReservedNumberFailsBeforeSeekingToAnOtherwiseValidRecord(int number)
    {
        var image = Image();
        var offset = 4 * Block + (number - 1) * 128;
        Array.Copy(image, FileOffset, image, offset, 128);
        Put32(image, 24 * Block, (uint)number);
        using var raw = new GuardedImage(image, offset);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(3, fs.GetFileSystemEntries("").Count());
        Assert.True(fs.FileExists("alias"));
        Assert.Throws<IOException>(() => fs.GetUnixFileInfo("file"));
        Assert.Equal(0, raw.Attempts);
    }

    [Theory]
    [InlineData(0x81a4, 1)]
    [InlineData(0x41ed, 0)]
    public void RootMustBeALiveDirectory(int mode, int links)
    {
        var image = Image();
        Put16(image, Root, mode);
        Put16(image, Root + 26, links);
        using var raw = new MemoryStream(image, writable: false);
        Assert.Throws<IOException>(() => new ExtFileSystem(raw));
        DiscUtils.Ext.Formats.Register();
        using var other = new MemoryStream(image, writable: false);
        var detected = FileSystemManager.DetectFileSystems(other).Single(info => info.Name == "ext");
        Assert.Throws<IOException>(() => detected.Open(other));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ZeroSizeRootFailsEveryOpenBeforeReadingDirectoryData(bool checksummedExtents)
    {
        var image = Image(checksummedExtents);
        Put32(image, Root + 4, 0);
        if (checksummedExtents)
        {
            // One initialized extent mapping logical block zero to the original directory.
            Put32(image, Root + 32, 0x80000);
            Put16(image, Root + 40, 0xf30a);
            Put16(image, Root + 42, 1);
            Put16(image, Root + 44, 4);
            Put16(image, Root + 56, 1);
            Put32(image, Root + 60, 24);
            using var damaged = new GuardedImage(image, 24 * Block);
            Assert.StartsWith("Invalid ext inode checksum", Assert.Throws<IOException>(() => new ExtFileSystem(damaged)).Message);
            InodeChecksumTest.UpdateChecksum(image.AsSpan(Root, 128), 2, Seed);
        }
        else
        {
            Put32(image, Block + 76, 0); // Original revision, direct block pointer.
        }

        const string reason = "Zero directory size for ext root inode 2";
        var original = (byte[])image.Clone();
        using var raw = new GuardedImage(image, 24 * Block);
        Assert.Equal(reason, Assert.Throws<IOException>(() => new ExtFileSystem(raw)).Message);
        Assert.True(raw.CanRead);
        Assert.Equal(reason, Assert.Throws<IOException>(() => new ExtFileSystem(raw, new FileSystemParameters())).Message);
        Assert.True(raw.CanRead);
        Assert.Equal(0, raw.Attempts);

        DiscUtils.Ext.Formats.Register();
        using var other = new GuardedImage(image, 24 * Block);
        var detected = FileSystemManager.DetectFileSystems(other).Single(info => info.Name == "ext");
        Assert.Equal(reason, Assert.Throws<IOException>(() => detected.Open(other)).Message);
        Assert.True(other.CanRead);
        Assert.Equal(0, other.Attempts);
        Assert.Equal(original, image);

        Put32(original, Root + 4, Block);
        if (checksummedExtents)
        {
            InodeChecksumTest.UpdateChecksum(original.AsSpan(Root, 128), 2, Seed);
        }

        using var restored = new MemoryStream(original, writable: false);
        using var fs = new ExtFileSystem(restored);
        Assert.Equal(3, fs.GetRawDirectoryEntries([]).Count());
        Assert.True(fs.FileExists("file"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyLargeDirectoryMakesTheHighRootSizeWordEffective(bool largeDirectory)
    {
        var image = Image();
        Put32(image, Block + 96, largeDirectory ? 0x4002u : 2u);
        Put32(image, Root + 4, 0);
        Put32(image, Root + 108, 1);
        using var raw = new GuardedImage(image, 24 * Block);
        if (largeDirectory)
        {
            using var fs = new ExtFileSystem(raw);
            Assert.True(fs.DirectoryExists(""));
        }
        else
        {
            Assert.Equal("Zero directory size for ext root inode 2", Assert.Throws<IOException>(() => new ExtFileSystem(raw)).Message);
        }

        Assert.Equal(0, raw.Attempts);
    }

    [Fact]
    public void ZeroBlockCountDoesNotHideAMappedRootOrRejectAnEmptyChild()
    {
        var image = Image();
        Put32(image, Root + 28, 0);
        Put16(image, FileOffset, 0x41ed);
        Put32(image, FileOffset + 4, 0);
        using var raw = new GuardedImage(image, 25 * Block);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.DirectoryExists("file"));
        Assert.Empty(fs.GetFileSystemEntries("file"));
        Assert.Equal(0, raw.Attempts);
    }

    [Theory]
    [InlineData(0x41ed, 1)]
    [InlineData(0x81a4, 0)]
    public void JournalRequiresALiveRegularFileBeforeDataIo(int mode, int links)
    {
        var image = Image();
        Put32(image, Block + 92, 4);
        Put32(image, Block + 224, 8);
        const int journal = 4 * Block + 7 * 128;
        Put16(image, journal, mode);
        Put16(image, journal + 26, links);
        Put32(image, journal + 4, Block);
        Put32(image, journal + 40, 25);
        using var raw = new GuardedImage(image, 25 * Block);
        Assert.Throws<IOException>(() => new ExtFileSystem(raw));
        Assert.Equal(0, raw.Attempts);
    }

    [Theory]
    [InlineData(0x40000000u)]
    [InlineData(0x10080000u)]
    [InlineData(0x10u)]
    [InlineData(0x20u)]
    public void InvalidFlagsFailBeforeFollowingTheLinkOrMappingData(uint flags)
    {
        var image = Image();
        if (flags < 0x100)
        {
            Put16(image, FileOffset, 0xa1ff);
            Put32(image, FileOffset + 4, 5);
            Put32(image, FileOffset + 28, 0);
            "other"u8.CopyTo(image.AsSpan(FileOffset + 40));
        }

        Put32(image, FileOffset + 32, flags);
        CheckHeaderFailure(image, "Invalid ext flags");
    }

    private static void CheckHeaderFailure(byte[] image, string reason)
    {
        var original = (byte[])image.Clone();
        foreach (var first in new[] { "file", "alias" })
        {
            using var raw = new MemoryStream(image, writable: false);
            using var fs = new ExtFileSystem(raw);
            Assert.Equal(3, fs.GetFileSystemEntries("").Count());
            Assert.Single(fs.GetFileSystemEntries("", "file"));
            Assert.StartsWith(reason, Assert.Throws<IOException>(() => fs.FileExists(first)).Message);
            Assert.Throws<IOException>(() => fs.GetFiles("", "*").ToArray());
            Assert.Throws<IOException>(() => fs.GetDirectories("", "*").ToArray());
            Assert.Throws<IOException>(() => fs.GetUnixFileInfo("alias"));
            Assert.Throws<IOException>(() => fs.OpenFile("file", FileMode.Open, FileAccess.Read));
            Assert.Throws<IOException>(() => fs.GetFileLength(first));
            Assert.Throws<IOException>(() => fs.PathToExtents(first).ToArray());
            Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("other"));
            Assert.False(fs.FileExists("missing"));
            Assert.Equal(3, fs.GetFileSystemEntries("").Count());
        }

        Assert.Equal(original, image);
    }

    [Theory]
    [InlineData(2, 25u, 42u, 25u, 0x80000u)]
    [InlineData(6, 0u, 0xff123456u, 0xff123456u, 0u)]
    [InlineData(2, 0u, 0u, 0u, 0x1000u)]
    [InlineData(1, 25u, 42u, 0u, 0u)]
    [InlineData(1, 25u, 42u, 0u, 0x800u)]
    [InlineData(12, 25u, 42u, 0u, 0x80000u)]
    public void SpecialWordsAreNeverMappings(int type, uint first, uint second, uint expected, uint flags)
    {
        var image = Image();
        Put32(image, Block + 92, 0x20);
        Put16(image, FileOffset, (type << 12) | 0x1ff);
        Put32(image, FileOffset + 32, flags);
        Put32(image, FileOffset + 40, first);
        Put32(image, FileOffset + 44, second);
        Put32(image, FileOffset + 84, uint.MaxValue);
        Put32(image, FileOffset + 108, uint.MaxValue);
        foreach (var length in new[] { 0, Block })
        {
            Put32(image, FileOffset + 4, (uint)length);
            using var raw = new GuardedImage(image, 25 * Block);
            using var fs = new ExtFileSystem(raw);
            var info = fs.GetUnixFileInfo("file");
            Assert.Equal((UnixFileType)type, info.FileType);
            Assert.Equal((long)expected, info.DeviceId);
            Assert.Equal(length, fs.GetFileLength("alias"));
            Assert.Empty(fs.PathToClusters("file"));
            Assert.Empty(fs.PathToExtents("alias"));
            Assert.Equal(0, fs.GetAllocatedClustersCount("file"));
            if (length == 0)
            {
                using var stream = fs.OpenFile("file", FileMode.Open, FileAccess.Read);
                Assert.False(stream.CanWrite);
                Assert.Equal(-1, stream.ReadByte());
            }
            else
            {
                Assert.Throws<NotSupportedException>(() => fs.OpenFile("file", FileMode.Open, FileAccess.Read));
            }

            Assert.Equal(0, raw.Attempts);
            Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("other"));
        }
    }

    private sealed class GuardedImage(byte[] image, long forbidden) : MemoryStream(image, writable: false)
    {
        public int Attempts { get; private set; }
        public int InodeSeeks { get; private set; }

        public override long Position
        {
            get => base.Position;
            set
            {
                if (value == FileOffset)
                {
                    InodeSeeks++;
                }

                if (value == forbidden)
                {
                    Attempts++;
                    throw new InvalidOperationException("Unexpected access to guarded storage");
                }

                base.Position = value;
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClearedInlineFeatureRetainsMetadataWithoutMappingInlineBytes(bool directory)
    {
        var image = Image();
        Put16(image, FileOffset, directory ? 0x41ed : 0x81a4);
        Put32(image, FileOffset + 32, 0x10000000);
        Put32(image, FileOffset + 40, uint.MaxValue);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(directory ? UnixFileType.Directory : UnixFileType.Regular, fs.GetUnixFileInfo("file").FileType);
        if (directory)
        {
            Assert.Throws<NotSupportedException>(() => fs.GetFileSystemEntries("alias").ToArray());
        }
        else
        {
            Assert.Throws<NotSupportedException>(() => fs.OpenFile("alias", FileMode.Open, FileAccess.Read));
        }

        Assert.Throws<NotSupportedException>(() => fs.PathToExtents("file").ToArray());
        Assert.Throws<NotSupportedException>(() => fs.PathToClusters("alias").ToArray());
        Assert.Equal(new byte[] { 0x22 }, fs.ReadAllBytes("other"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecursionStopsAtTheSameHeaderOrPayloadAsAConsumer(bool header)
    {
        var image = Image();
        // Both valid aliases precede the bad directory. Type-only enumeration can yield
        // the directory before failing to load a direct pointer during descent.
        const int child = FileOffset + 128;
        Put16(image, child, 0x41ed);
        Put16(image, child + 26, header ? 0 : 1);
        Put32(image, child + 40, uint.MaxValue);
        CheckRecursiveRefusal(image, header, header ? "link count" : "block pointer");
    }

    internal static void CheckRecursiveRefusal(byte[] image, bool header, string reason)
    {
        foreach (var pattern in new[] { "*", "other", "absent" })
        {
            foreach (var (dirs, files) in new[] { (true, false), (false, true), (true, true) })
            {
                using var original = new MemoryStream(image, writable: false);
                using var reference = new ExtFileSystem(original);
                using var raw = new MemoryStream(image, writable: false);
                using var fs = new ExtFileSystem(raw);
                Assert.Equal(11, fs.GetUnixFileInfo("alias").Inode);
                var expected = new List<string>();
                var actual = new List<string>();
                var refusal = Assert.Throws<IOException>(() =>
                    expected.AddRange(DirectoryChecksumTest.Walk(reference, "", pattern, dirs, files)));
                var results = (dirs, files) switch
                {
                    (true, false) => fs.GetDirectories("", pattern, SearchOption.AllDirectories),
                    (false, true) => fs.GetFiles("", pattern, SearchOption.AllDirectories),
                    _ => fs.GetFileSystemEntries("", pattern, SearchOption.AllDirectories)
                };
                if (!header && dirs && pattern == "other")
                {
                    using var partial = results.GetEnumerator();
                    Assert.True(partial.MoveNext());
                    Assert.Equal("other", Path.GetFileName(partial.Current));
                }

                var error = Assert.Throws<IOException>(() => actual.AddRange(results));
                Assert.Equal(expected, actual);
                Assert.Equal(refusal.Message, error.Message);
                Assert.Contains(reason, error.Message);
                Assert.Equal(3, fs.GetFileSystemEntries("").Count());
                Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("file"));
            }
        }
    }

    [Fact]
    public void ExtentMagicIsAnOrdinaryDirectBlockWhenInRange()
    {
        var image = Image();
        const int pointer = 0xf30a;
        Put32(image, FileOffset + 40, pointer);
        Put32(image, FileOffset + 4, 0);
        using (var raw = new MemoryStream(image, writable: false))
        using (var fs = new ExtFileSystem(raw))
        {
            Assert.True(fs.FileExists("file"));
            Assert.Throws<IOException>(() => fs.GetUnixFileInfo("alias"));
        }

        // Eight groups, with the pointer at the very last legal block.
        Put32(image, Block, 8 * 16);
        Put32(image, Block + 4, pointer + 1);
        for (var i = 1; i < 8; i++)
        {
            Put32(image, 2 * Block + 32 * i + 8, (uint)(8192 * i + 4));
        }

        Put32(image, FileOffset + 4, 1);
        using var sparse = new DiscUtils.Streams.SparseMemoryStream();
        sparse.SetLength((pointer + 1) * Block);
        sparse.Write(image, 0, image.Length);
        sparse.Position = pointer * Block;
        sparse.WriteByte(0x5a);
        using var reopened = new ExtFileSystem(sparse);
        Assert.Equal(new byte[] { 0x5a }, reopened.ReadAllBytes("file"));
    }

    // Fixed byte ceilings calculated independently from Linux v7.3 ext4_max_size and ext4_max_bitmap_size.
    [Theory]
    [InlineData(1024, false, 2199023254528L, 17247252480L)]
    [InlineData(1024, true, 4398046510080L, 17247252480L)]
    [InlineData(2048, false, 2199023253504L, 275415851008L)]
    [InlineData(2048, true, 8796093020160L, 275415851008L)]
    [InlineData(4096, false, 2199023251456L, 2196873666560L)]
    [InlineData(4096, true, 17592186040320L, 4402345721856L)]
    [InlineData(8192, false, 2199023247360L, 2197948973056L)]
    [InlineData(8192, true, 35184372080640L, 70403120791552L)]
    [InlineData(16384, false, 2199023239168L, 2198486220800L)]
    [InlineData(16384, true, 70368744161280L, 1126174852055040L)]
    [InlineData(32768, false, 2199023222784L, 2198754754560L)]
    [InlineData(32768, true, 140737488322560L, 18016597801566208L)]
    [InlineData(65536, false, 2199023190016L, 2198888906752L)]
    [InlineData(65536, true, 281474976645120L, 288247969412284416L)]
    public void SparseSizesRespectTheMappingAndVolumeLimits(int blockSize, bool huge, long extentLimit, long legacyLimit)
    {
        foreach (var extent in new[] { false, true })
        {
            var limit = extent ? extentLimit : legacyLimit;
            var image = DirectoryRecordTest.Image(blockSize);
            var offset = 4 * blockSize + 10 * 128;
            Put32(image, Block + 100, huge ? 8u : 0u);
            // EXTENTS_FL still selects the mapping after the feature is cleared.
            Put32(image, Block + 96, extent ? 2u : 0x42u);
            if (extent)
            {
                Put32(image, offset + 32, 0x80000);
                Put16(image, offset + 40, 0xf30a);
                Put16(image, offset + 44, 4);
            }

            foreach (var length in new[] { limit - 1, limit, limit + 1, long.MinValue })
            {
                Put32(image, offset + 4, unchecked((uint)length));
                Put32(image, offset + 108, unchecked((uint)(length >> 32)));
                using var raw = new MemoryStream(image, writable: false);
                using var fs = new ExtFileSystem(raw);
                Assert.True(fs.FileExists("file"));
                if (length < 0 || length > limit)
                {
                    Assert.Throws<IOException>(() => fs.GetUnixFileInfo("file"));
                    Assert.Throws<IOException>(() => fs.GetFileLength("file"));
                    Assert.Throws<IOException>(() => fs.OpenFile("file", FileMode.Open, FileAccess.Read));
                    Assert.Throws<IOException>(() => fs.PathToClusters("file").ToArray());
                }
                else
                {
                    Assert.Equal(length, fs.GetFileLength("file"));
                    using var stream = fs.OpenFile("file", FileMode.Open, FileAccess.Read);
                    stream.Position = length - 1;
                    Assert.Equal(0, stream.ReadByte());
                    Assert.Equal(-1, stream.ReadByte());
                }
            }
        }
    }
}