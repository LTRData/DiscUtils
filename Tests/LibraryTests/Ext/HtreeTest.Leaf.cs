using System;
using System.IO;
using System.Reflection;
using System.Text;
using DiscUtils;
using DiscUtils.Ext;
using DiscUtils.Vfs;

namespace LibraryTests.Ext;

public partial class HtreeTest
{
    // Observe the actual entry and its decoded name separately from inode resolution.
    private static Func<string, VfsDirEntry> RootLookup(ExtFileSystem fs)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var vfs = typeof(VfsFileSystemFacade).GetField("_wrapped", flags)?.GetValue(fs)
            ?? throw new MissingFieldException("_wrapped");
        var root = vfs.GetType().GetMethod("GetDirectory", flags)?.Invoke(vfs, [""])
            ?? throw new MissingMethodException("GetDirectory");
        var method = root.GetType().GetMethod("GetEntryByName")
            ?? throw new MissingMethodException("GetEntryByName");
        return (Func<string, VfsDirEntry>)method.CreateDelegate(typeof(Func<string, VfsDirEntry>), root);
    }

    private static byte[] SingleLeaf(int size, int count)
    {
        var image = Image(size);
        var header = image.AsSpan(Block, Block);
        var log = 0u;
        for (var bytes = size; bytes > Block; bytes >>= 1)
        {
            log++;
        }

        Put32(header, 24, log);
        Put32(header, 28, log);
        SuperBlockChecksumTest.UpdateChecksum(header);
        Slots(Data(image, 0, size), 32, true, 1);
        var leaf = Data(image, 1, size);
        leaf.Clear();
        Put16(leaf, 4, size - 12);
        for (var i = 0; i < count; i++)
        {
            var record = leaf[(12 * i)..];
            Put32(record, 0, 11);
            Put16(record, 4, i == count - 1 ? record.Length - 12 : 12);
            record[6] = 3;
            Encoding.ASCII.GetBytes($"n{i:D2}").CopyTo(record[8..]);
        }

        DirectoryChecksumTest.Protect(leaf, Seed, 2, 17);
        return image;
    }

    [Theory]
    [InlineData(1024, 63, true)]
    [InlineData(2048, 64, true)]
    [InlineData(4096, 64, true)]
    [InlineData(4096, 65, false)]
    [InlineData(8192, 2, false)]
    [InlineData(16384, 2, false)]
    [InlineData(65536, 2, false)]
    public void ReuseOnlyBoundedDecodedNamesAfterSecondVisit(int size, int count, bool eligible)
    {
        using var raw = new TraceStream(SingleLeaf(size, count), size);
        using var fs = new ExtFileSystem(raw);
        var lookup = RootLookup(fs);
        var first = lookup("n00");
        var second = lookup("n01");
        var third = lookup("n00");
        var fourth = lookup("n01");
        Assert.NotSame(first.FileName, third.FileName);
        Assert.NotSame(second, fourth);
        Assert.Equal(eligible, ReferenceEquals(second.FileName, fourth.FileName));
        Assert.Equal(new[] { 0, 1, 1, 1, 1 }, raw.Blocks);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void WarmMissStillRequiresCompleteFreshLeaf(int count)
    {
        var image = SingleLeaf(Block, count);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.False(fs.Exists("absent"));
        Assert.False(fs.Exists("absent"));
        var leaf = Data(image, 1);
        leaf[99] ^= 1;
        Assert.Throws<IOException>(() => fs.Exists("absent"));
        Name(image, 1, "absent"u8);
        Assert.True(fs.FileExists("absent"));
        Assert.Equal(new[] { 0, 1, 1, 1, 1 }, raw.Blocks);
    }

    [Fact]
    public void ChangedBytesRequireRevalidationAndCannotPoisonPriorRecords()
    {
        var image = SingleLeaf(Block, 2);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        var lookup = RootLookup(fs);
        Assert.False(fs.Exists("absent"));
        var original = lookup("n00");
        var leaf = Data(image, 1);
        leaf[22] = (byte)'0';
        DirectoryChecksumTest.Protect(leaf, Seed, 2, 17);
        Assert.Contains("Duplicate", Assert.Throws<IOException>(() => fs.Exists("absent")).Message);
        leaf[22] = (byte)'1';
        DirectoryChecksumTest.Protect(leaf, Seed, 2, 17);
        Assert.True(fs.FileExists("n01"));
        Assert.Same(original.FileName, lookup("n00").FileName);
        leaf[99] ^= 1;
        DirectoryChecksumTest.Protect(leaf, Seed, 2, 17);
        Assert.True(fs.FileExists("n01"));
        Assert.NotSame(original.FileName, lookup("n00").FileName);
    }

    [Fact]
    public void FailedThirdLeafCannotEvictEitherDecodedLeaf()
    {
        var image = Image(node: true);
        var root = Data(image, 0);
        root[30] = 0;
        Slots(root, 32, true, 1, 2, 3);
        Put32(root, 40, 0x80000000);
        Put32(root, 48, 0xc0000000);
        Seal(root, 32);
        Name(image, 1, "n00"u8);
        Name(image, 2, "n03"u8);
        Name(image, 3, "n05"u8);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        var lookup = RootLookup(fs);
        Assert.True(fs.FileExists("n00"));
        Assert.True(fs.FileExists("n03"));
        var left = lookup("n00");
        var right = lookup("n03");
        Assert.Same(left.FileName, lookup("n00").FileName);
        raw.FailBlock = 3;
        Assert.Throws<EndOfStreamException>(() => fs.FileExists("n05"));
        Assert.Same(right.FileName, lookup("n03").FileName);
        Assert.True(fs.FileExists("n05"));
        Assert.NotSame(left.FileName, lookup("n00").FileName);
        Assert.Equal(new[] { 0, 1, 2, 1, 2, 1, 3, 2, 3, 1 }, raw.Blocks);
    }

    [Fact]
    public void DecodedAliasesResolveTheirOwnTypeAndRetryFailures()
    {
        var image = SingleLeaf(Block, 2);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        var lookup = RootLookup(fs);
        Assert.False(fs.Exists("absent"));
        var original = lookup("n00");
        Assert.False(original.IsDirectory);
        Assert.True(fs.FileExists("n01"));
        var again = lookup("n00");
        Assert.Same(original.FileName, again.FileName);
        var checksum = (5 * Block) + (10 * 128) + 124;
        image[checksum] ^= 1;
        Assert.Throws<IOException>(() => again.IsDirectory);
        image[checksum] ^= 1;
        Assert.False(again.IsDirectory);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RawViewRequiresItsOwnVisitsAndTheDefaultDecoder(bool standard)
    {
        using var raw = new TraceStream(SingleLeaf(Block, 2), Block);
        var encoding = standard ? Encoding.UTF8 : (Encoding)Encoding.UTF8.Clone();
        using var fs = new ExtFileSystem(raw, new FileSystemParameters { FileNameEncoding = encoding });
        var lookup = RootLookup(fs);
        var root = lookup.Target ?? throw new MissingMemberException();
        var method = root.GetType().GetMethod("GetRawEntry", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException("GetRawEntry");
        var bytes = (Func<byte[], bool, VfsDirEntry>)method.CreateDelegate(typeof(Func<byte[], bool, VfsDirEntry>), root);
        if (standard)
        {
            Assert.True(fs.FileExists("n01"));
            Assert.True(fs.FileExists("n00"));
            raw.Blocks.Clear();
        }

        var first = bytes("n00"u8.ToArray(), false);
        var second = bytes("n01"u8.ToArray(), false);
        Assert.NotSame(first.FileName, bytes("n00"u8.ToArray(), false).FileName);
        Assert.Equal(standard, ReferenceEquals(second.FileName, bytes("n01"u8.ToArray(), false).FileName));
        Assert.Equal(new[] { 0, 1, 1, 1, 1 }, raw.Blocks);
    }

    [Fact]
    public void WarmFirstLeafStillParticipatesInCollisionDuplicateChecks()
    {
        // debugfs half-MD4 for c with the continuation bit set.
        var image = TwoNodes(0x9306c15b);
        Name(image, 1, "x"u8);
        Name(image, 2, "x"u8);
        using var raw = new TraceStream(image, Block);
        using var fs = new ExtFileSystem(raw);
        Assert.False(fs.Exists("b"));
        Assert.False(fs.Exists("b"));
        raw.Blocks.Clear();
        Assert.Contains("offset 2048", Assert.Throws<IOException>(() => fs.Exists("c")).Message);
        Assert.Equal(new[] { 1, 4, 2 }, raw.Blocks);
        Name(image, 2, "c"u8);
        Assert.True(fs.FileExists("c"));
        Assert.Equal(new[] { 1, 4, 2, 1, 4, 2 }, raw.Blocks);
    }
}
