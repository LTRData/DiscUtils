using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DiscUtils.Ext;

namespace LibraryTests.Ext;

public class DirectoryChecksumTest
{
    private const int Block = 1024;
    private const int First = 8;
    private const int ChildInodeOffset = (5 * Block) + (11 * 128);
    private const int ChildBlock = First + 3;
    private const uint Seed = 0x12345678;
    private const uint Generation = 17;

    [Theory]
    [InlineData("*")]
    [InlineData("a")]
    [InlineData("x")]
    [InlineData("z")]
    public void EncryptedDirectoryRefusesDescentAfterYieldingTheParentEntry(string pattern)
    {
        var image = TraversalImage(true, false);
        var child = image.AsSpan(ChildInodeOffset, 128);
        child[33] |= 8;
        using (var damaged = new MemoryStream(image, writable: false))
        using (var fs = new ExtFileSystem(damaged))
        {
            Assert.Contains("checksum", Assert.Throws<IOException>(() => fs.FileExists("a/x")).Message);
        }

        InodeChecksumTest.UpdateChecksum(child, 12, Seed);
        foreach (var (directories, files) in new[] { (true, false), (false, true), (true, true) })
        {
            using var referenceStream = new MemoryStream(image, writable: false);
            using var reference = new ExtFileSystem(referenceStream);
            using var raw = new TrackingStream(image);
            using var fs = new ExtFileSystem(raw);
            Assert.Equal(12, fs.GetRawFileInfo(["a"u8.ToArray()]).UnixInfo.Inode);
            Assert.Throws<NotSupportedException>(() => fs.GetRawDirectoryEntries(["a"u8.ToArray()]).ToArray());
            Assert.Throws<NotSupportedException>(() => fs.FileExists("a/missing"));
            Assert.Throws<NotSupportedException>(() => fs.FileExists("a/x"));
            Assert.Throws<NotSupportedException>(() => fs.GetRawFileInfo(["a"u8.ToArray(), "x"u8.ToArray()]));
            using (var partial = fs.GetDirectories("", "*", SearchOption.AllDirectories).GetEnumerator())
            {
                Assert.True(partial.MoveNext());
                Assert.Equal("a", Path.GetFileName(partial.Current));
            }

            var expected = new List<string>();
            var actual = new List<string>();
            var refusal = Assert.Throws<NotSupportedException>(() =>
                expected.AddRange(Walk(reference, "", pattern, directories, files)));
            var results = (directories, files) switch
            {
                (true, false) => fs.GetDirectories("", pattern, SearchOption.AllDirectories),
                (false, true) => fs.GetFiles("", pattern, SearchOption.AllDirectories),
                _ => fs.GetFileSystemEntries("", pattern, SearchOption.AllDirectories)
            };
            var error = Assert.Throws<NotSupportedException>(() => actual.AddRange(results));
            Assert.Equal(expected, actual);
            Assert.Equal(refusal.Message, error.Message);
            Assert.Equal(0, raw.ChildBlockReads);
            Assert.True(fs.DirectoryExists("a"));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(11)]
    [InlineData(-1)]
    public void TailAndCoveredSlackAreCheckedBeforeLookup(int field)
    {
        var image = Image();
        image[(First + 1) * Block - 12 + field] ^= 1;
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.FileExists("a"));
        Assert.Throws<IOException>(() => fs.GetFileSystemEntries("").First());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void LookupStopsAfterCompleteMatchingLeafAndListingRetries(int damaged)
    {
        var image = Image();
        var offset = (First + damaged + 1) * Block - 1;
        image[offset] ^= 1;
        var original = (byte[])image.Clone();
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (damaged > 0)
            {
                Assert.True(fs.FileExists("a"));
            }

            Assert.Throws<IOException>(() => fs.FileExists("c"));
            Assert.Throws<IOException>(() => fs.FileExists("missing"));
            Assert.Throws<IOException>(() => fs.GetFileSystemEntries("").First());
            Assert.Throws<IOException>(() => fs.GetFiles("", "a").ToArray());
        }

        Assert.Equal(original, image);
        image[offset] ^= 1;
        Assert.Equal(3, fs.GetFileSystemEntries("").Count());
        Assert.False(fs.FileExists("missing"));
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(4096)]
    [InlineData(65536)]
    public void VerifiedLeavesAndCachedEnumeration(int size)
    {
        var image = Image(size);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("b"));
        Assert.Equal(3, fs.GetFileSystemEntries("").Count());
        raw.Position = 0;
        Assert.False(fs.Exists("missing"));
        Assert.Equal(3, fs.GetFileSystemEntries("").Count());
        Assert.Equal(0, raw.Position);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DuplicateCheckingIncludesTheWholeMatchingLeaf(bool sameLeaf)
    {
        var image = Image();
        var leaf = image.AsSpan((First + (sameLeaf ? 0 : 1)) * Block, Block);
        Entry(leaf, 11, 12, 'a');
        Entry(leaf[12..], 11, Block - 24, sameLeaf ? 'a' : 'b');
        Protect(leaf, Seed, 2, Generation);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (sameLeaf)
            {
                Assert.Throws<IOException>(() => fs.FileExists("a"));
            }
            else
            {
                Assert.True(fs.FileExists("a"));
            }

            Assert.Throws<IOException>(() => fs.FileExists("b"));
            Assert.Throws<IOException>(() => fs.GetFileSystemEntries("").ToArray());
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void FormerNodeSeparatesListingFromLookup(bool listFirst, bool directory)
    {
        var image = Image(directory: directory);
        FormerNode(image.AsSpan((First + 1) * Block, Block));
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        if (!listFirst)
        {
            Assert.Throws<IOException>(() => fs.Exists("c"));
        }

        Assert.Equal(new[] { "a", "c" }, fs.GetFileSystemEntries("").Select(Path.GetFileName));
        Assert.Equal(0, fs.GetFileLength("a"));
        Assert.Throws<IOException>(() => fs.GetFileLength("c"));
        Assert.Throws<IOException>(() => fs.Exists("missing"));
        if (directory)
        {
            Assert.Throws<IOException>(() => fs.GetDirectories("", "*", SearchOption.AllDirectories).ToArray());
            Assert.Throws<IOException>(() => fs.GetFiles("", "*", SearchOption.AllDirectories).ToArray());
            Assert.Throws<IOException>(() => fs.GetFileSystemEntries("", "*", SearchOption.AllDirectories).ToArray());
        }

        Assert.True(fs.FileExists("a"));
        Assert.Equal(2, fs.GetFileSystemEntries("").Count());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(1016)]
    [InlineData(1023)]
    public void InvalidFormerNodeCannotBeSkipped(int offset)
    {
        var image = Image();
        var node = image.AsSpan((First + 1) * Block, Block);
        FormerNode(node);
        node[offset] ^= 1;
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.GetFileSystemEntries("").ToArray());
        Assert.True(fs.FileExists("a"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void PrefixReadsEachLeafOnceAndRetriesFailedIo(int firstHit)
    {
        using var raw = new TrackingStream(Image());
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists(((char)('a' + firstHit)).ToString()));
        Assert.True(fs.FileExists("a"));
        Assert.Equal(firstHit + 1, raw.Reads);
        if (firstHit < 2)
        {
            raw.FailNext = true;
            Assert.Throws<IOException>(() => fs.GetFileSystemEntries("").First());
            Assert.True(fs.FileExists("a"));
        }

        Assert.False(fs.FileExists("missing"));
        var reads = raw.Reads;
        Assert.Equal(3, fs.GetFileSystemEntries("").Count());
        Assert.False(fs.FileExists("another"));
        Assert.Equal(reads, raw.Reads);
    }

    private sealed class TrackingStream(byte[] image) : MemoryStream(image, writable: false)
    {
        internal int Reads { get; private set; }
        internal int ChildInodeReads { get; private set; }
        internal int ChildBlockReads { get; private set; }
        internal bool FailNext { get; set; }

        public override long Position
        {
            get => base.Position;
            set
            {
                if (value == ChildInodeOffset)
                {
                    ChildInodeReads++;
                }
                else if (value == ChildBlock * Block)
                {
                    ChildBlockReads++;
                }
                else if (value >= First * Block && value < (First + 3) * Block)
                {
                    Reads++;
                    if (FailNext)
                    {
                        FailNext = false;
                        throw new IOException("Transient directory seek failure");
                    }
                }

                base.Position = value;
            }
        }
    }

    [Fact]
    public void WarmDirectoryAliasCannotAuthorizeRecursiveDescent()
    {
        var image = Image(directory: true);
        var first = image.AsSpan(First * Block, Block);
        Entry(first, 12, Block - 12, 'a');
        Protect(first, Seed, 2, Generation);
        FormerNode(image.AsSpan((First + 1) * Block, Block));
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Empty(fs.GetFileSystemEntries("a"));
        Assert.Equal(2, fs.GetDirectories("").Count());
        using var recursive = fs.GetDirectories("", "*", SearchOption.AllDirectories).GetEnumerator();
        Assert.True(recursive.MoveNext());
        Assert.Equal("a", Path.GetFileName(recursive.Current));
        Assert.True(recursive.MoveNext());
        Assert.Equal("c", Path.GetFileName(recursive.Current));
        Assert.Contains("block 1", Assert.Throws<IOException>(() => recursive.MoveNext()).Message);
        Assert.Throws<IOException>(() => fs.GetFileSystemEntries("c").ToArray());
        Assert.Empty(fs.GetFileSystemEntries("a"));
    }

    [Fact]
    public void DisposingAfterDirectoryMatchDoesNotOpenChild()
    {
        using var raw = new TrackingStream(TraversalImage(false, false));
        using var fs = new ExtFileSystem(raw);
        Assert.Equal("c", Path.GetFileName(fs.GetDirectories("", "*", SearchOption.AllDirectories).First()));
        Assert.Equal("c", Path.GetFileName(Assert.Single(fs.GetFileSystemEntries("", "c", SearchOption.AllDirectories).Take(1))));
        using (var iterator = fs.GetDirectories("", "c", SearchOption.AllDirectories).GetEnumerator())
        {
            Assert.True(iterator.MoveNext());
            Assert.Equal("c", Path.GetFileName(iterator.Current));
        }

        // Classification reads the inode once. Opening the directory would read it again.
        Assert.Equal(1, raw.ChildInodeReads);
        Assert.Equal(0, raw.ChildBlockReads);
        Assert.Throws<IOException>(() => fs.GetDirectories("", "c", SearchOption.AllDirectories).ToArray());
        Assert.Equal(1, raw.ChildInodeReads);
        Assert.Equal(0, raw.ChildBlockReads);
        Assert.True(fs.FileExists("a"));
        Assert.Equal(2, fs.GetFileSystemEntries("").Count());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void RecursiveSearchMatchesSuccessiveParentListings(bool alias, bool symlink)
    {
        var image = TraversalImage(alias, symlink);
        CheckRecursiveSearch(image, alias, 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecursiveSearchAcrossGapsMatchesSuccessiveParentListings(bool alias)
    {
        var image = TraversalImage(alias, false);
        Map(image, 0, First, 0, First + 1, 0, First + 2, 0);
        CheckRecursiveSearch(image, alias, 3);
    }

    [Fact]
    public void ChildFailureBeyondGapIsObservedOnlyOnDescent()
    {
        var image = TraversalImage(false, false);
        Map(image, First, 0, First + 2);
        image[(ChildBlock * Block) + 8] ^= 1;
        using var raw = new TrackingStream(image);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal("c", Path.GetFileName(fs.GetDirectories("", "*", SearchOption.AllDirectories).First()));
        Assert.Equal(0, raw.ChildBlockReads);
        foreach (var pattern in new[] { "*", "c", "missing" })
        {
            using var referenceStream = new MemoryStream(image, writable: false);
            using var reference = new ExtFileSystem(referenceStream);
            var expected = new List<string>();
            var actual = new List<string>();
            var refusal = Assert.Throws<IOException>(() => expected.AddRange(Walk(reference, "", pattern, true, true)));
            var error = Assert.Throws<IOException>(() =>
                actual.AddRange(fs.GetFileSystemEntries("", pattern, SearchOption.AllDirectories)));
            Assert.Equal(expected, actual);
            Assert.Contains("checksum", error.Message);
            Assert.Equal(refusal.Message, error.Message);
            Assert.True(fs.FileExists("a"));
        }
    }

    private static void CheckRecursiveSearch(byte[] image, bool alias, int barrier)
    {
        foreach (var pattern in new[] { "*", "c", "z", "x" })
        {
            foreach (var (directories, files) in new[] { (true, false), (false, true), (true, true) })
            {
                using var referenceStream = new MemoryStream(image, writable: false);
                using var reference = new ExtFileSystem(referenceStream);
                using var raw = new MemoryStream(image, writable: false);
                using var fs = new ExtFileSystem(raw);
                var expected = new List<string>();
                var actual = new List<string>();
                var refusal = Assert.Throws<IOException>(() =>
                    expected.AddRange(Walk(reference, "", pattern, directories, files)));
                Assert.Contains($"block {barrier}", refusal.Message);

                var results = (directories, files) switch
                {
                    (true, false) => fs.GetDirectories("", pattern, SearchOption.AllDirectories),
                    (false, true) => fs.GetFiles("", pattern, SearchOption.AllDirectories),
                    _ => fs.GetFileSystemEntries("", pattern, SearchOption.AllDirectories)
                };
                var error = Assert.Throws<IOException>(() => actual.AddRange(results));
                Assert.Equal(expected, actual);
                Assert.Equal(refusal.Message, error.Message);
                Assert.Equal(new[] { "a", "c" }, fs.GetFileSystemEntries("").Select(Path.GetFileName));
                Assert.Throws<IOException>(() => fs.GetFileSystemEntries("c").ToArray());
                if (alias)
                {
                    Assert.Equal("x", Path.GetFileName(Assert.Single(fs.GetFiles("a"))));
                }
            }
        }
    }

    /// <summary>
    /// Walk the acyclic fixture using only top-level searches. Resolve types in listing order
    /// and apply the fixture's literal or match-all filter only to emitted paths.
    /// </summary>
    internal static IEnumerable<string> Walk(ExtFileSystem fs, string path, string pattern, bool directories, bool files)
    {
        foreach (var child in fs.GetFileSystemEntries(path, "*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(child);
            var directory = fs.GetDirectories(path, name, SearchOption.TopDirectoryOnly).Any();
            if ((directory ? directories : files) && (pattern == "*" || pattern == name))
            {
                yield return child;
            }

            if (directory)
            {
                foreach (var descendant in Walk(fs, child, pattern, directories, files))
                {
                    yield return descendant;
                }
            }
        }
    }

    /// <summary>Place c beyond the barrier as a directory containing x or a link to a.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RawDescentRechecksBarrierAfterListingAndAliasAccess(bool listFirst)
    {
        var image = TraversalImage(true, false);
        Map(image, 0, First, 0, First + 1, 0, First + 2, 0);
        using var raw = new TrackingStream(image);
        using var fs = new ExtFileSystem(raw);
        if (!listFirst)
        {
            Assert.Equal(12, fs.GetRawFileInfo(["a"u8.ToArray()]).UnixInfo.Inode);
            Assert.Contains("block 3", Assert.Throws<IOException>(() => fs.GetRawFileInfo(["c"u8.ToArray()])).Message);
        }

        using (var partial = fs.GetRawDirectoryEntries([]).GetEnumerator())
        {
            Assert.True(partial.MoveNext());
            Assert.True(partial.MoveNext());
            Assert.Equal("c"u8.ToArray(), partial.Current.GetNameBytes());
        }

        Assert.Equal(0, raw.ChildBlockReads);
        var aliases = fs.GetRawDirectoryEntries([]).ToArray();
        Assert.Equal(aliases[0].Inode, aliases[1].Inode);
        Assert.Single(fs.GetFiles("a"));
        Assert.Single(fs.GetRawDirectoryEntries([aliases[0].GetNameBytes()]));
        var blocked = aliases[1].GetNameBytes();
        Assert.Empty(fs.GetExtendedAttributesNoFollow("a"));
        Assert.Throws<IOException>(() => fs.GetRawExtendedAttributesNoFollow([blocked]));
        Assert.Throws<IOException>(() => fs.GetExtendedAttributeNoFollow("c", 1, []));
        Assert.Contains("block 3", Assert.Throws<IOException>(() => fs.GetRawDirectoryEntries([blocked])).Message);
        Assert.Throws<IOException>(() => fs.OpenRawFile([blocked, "x"u8.ToArray()]));
        Assert.Contains("block 3", Assert.Throws<IOException>(() => fs.GetRawFileInfoNoFollow([blocked])).Message);
        Assert.Contains("block 3", Assert.Throws<IOException>(() => fs.ReadLink("c")).Message);
        Assert.Throws<IOException>(() => fs.GetRawFileInfo(["absent"u8.ToArray()]));
        Assert.Single(fs.GetRawDirectoryEntries(["a"u8.ToArray()]));
    }

    private static byte[] TraversalImage(bool alias, bool symlink)
    {
        var image = Image(directory: true);
        FormerNode(image.AsSpan((First + 1) * Block, Block));
        if (alias)
        {
            var first = image.AsSpan(First * Block, Block);
            Entry(first, 12, Block - 12, 'a');
            Protect(first, Seed, 2, Generation);
        }

        var child = image.AsSpan(ChildInodeOffset, 128);
        if (symlink)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(child, 0xa1ff);
            BinaryPrimitives.WriteUInt16LittleEndian(child[26..], 1);
            BinaryPrimitives.WriteUInt32LittleEndian(child[4..], 1);
            child[40] = (byte)'a';
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(child[4..], Block);
            BinaryPrimitives.WriteUInt32LittleEndian(child[40..], ChildBlock);
            var leaf = image.AsSpan(ChildBlock * Block, Block);
            Entry(leaf, 11, Block - 12, 'x');
            Protect(leaf, Seed, 12, 0);
        }

        InodeChecksumTest.UpdateChecksum(child, 12, Seed);
        return image;
    }

    [Theory]
    [InlineData(1024, 1024)]
    [InlineData(65536, 0)]
    [InlineData(65536, 65535)]
    public void FirstOfTwoBarriersSurvivesEnumeration(int size, int encoding)
    {
        var image = Image(size);
        FormerNode(image.AsSpan((First + 1) * size, size), encoding);
        FormerNode(image.AsSpan((First + 2) * size, size), encoding);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Single(fs.GetFileSystemEntries(""));
        Assert.Contains("block 1", Assert.Throws<IOException>(() => fs.Exists("missing")).Message);
        Assert.True(fs.FileExists("a"));
    }

    /// <summary>Replace the logical block map without changing the independently sealed leaves.</summary>
    private static void Map(byte[] image, params int[] blocks)
    {
        var inode = image.AsSpan((5 * Block) + 128, 128);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[4..], (uint)(blocks.Length * Block));
        for (var i = 0; i < blocks.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(inode[(40 + (4 * i))..], (uint)blocks[i]);
        }

        InodeChecksumTest.UpdateChecksum(inode, 2, Seed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GapsAndFormerNodesNeedAnOrdinaryLeaf(bool unusedLeaf)
    {
        var image = Image();
        FormerNode(image.AsSpan((First + 1) * Block, Block));
        var last = image.AsSpan((First + 2) * Block, Block);
        Entry(last, 0, Block - 12, '/');
        Protect(last, Seed, 2, Generation);
        Map(image, 0, First + 1, 0, unusedLeaf ? First + 2 : 0, 0);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        for (var pass = 0; pass < 2; pass++)
        {
            Assert.Contains("block 1", Assert.Throws<IOException>(() => fs.FileExists("missing")).Message);
            if (unusedLeaf)
            {
                Assert.Empty(fs.GetFileSystemEntries(""));
            }
            else
            {
                Assert.Throws<IOException>(() => fs.GetFileSystemEntries("").ToArray());
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VerifiedPrefixBeforeGapAndFormerNodeSurvivesResume(bool corrupt)
    {
        var image = Image();
        FormerNode(image.AsSpan((First + 1) * Block, Block));
        Map(image, 0, First, 0, 0, First + 1, 0, First + 2, 0);
        if (corrupt)
        {
            image[((First + 2) * Block) + 8] ^= 1;
        }

        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        for (var pass = 0; pass < 2; pass++)
        {
            Assert.True(fs.FileExists("a"));
            Assert.Contains("block 4", Assert.Throws<IOException>(() => fs.FileExists("c")).Message);
            if (corrupt)
            {
                Assert.Contains("checksum", Assert.Throws<IOException>(() => fs.GetFiles("").ToArray()).Message);
            }
            else
            {
                Assert.Equal(new[] { "a", "c" }, fs.GetFiles("").Select(Path.GetFileName));
            }

            Assert.True(fs.FileExists("a"));
            Assert.Contains("block 4", Assert.Throws<IOException>(() => fs.FileExists("absent")).Message);
            Assert.Equal(11, fs.GetRawFileInfo(["a"u8.ToArray()]).UnixInfo.Inode);
            Assert.Contains("block 4", Assert.Throws<IOException>(() => fs.GetRawFileInfo(["c"u8.ToArray()])).Message);
            if (corrupt)
            {
                Assert.Contains("checksum", Assert.Throws<IOException>(() => fs.GetRawDirectoryEntries([]).First()).Message);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LargeExtentGapUsesOneMapReadAndNeverReadsUnwrittenData(bool unwritten)
    {
        const uint logical = 1 << 20;
        var image = Image();
        var header = image.AsSpan(Block, Block);
        BinaryPrimitives.WriteUInt32LittleEndian(header[96..], 0x2040);
        SuperBlockChecksumTest.UpdateChecksum(header);
        var inode = image.AsSpan((5 * Block) + 128, 128);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[4..], (logical + 3) * Block);
        BinaryPrimitives.WriteUInt32LittleEndian(inode[32..], 0x80000);
        var root = inode.Slice(40, 60);
        root.Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(root, 0xf30a);
        root[2] = 1;
        root[4] = 4;
        root[6] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(root[12..], logical);
        root[16] = ChildBlock;
        InodeChecksumTest.UpdateChecksum(inode, 2, Seed);

        var node = image.AsSpan(ChildBlock * Block, Block);
        BinaryPrimitives.WriteUInt16LittleEndian(node, 0xf30a);
        node[2] = 1;
        node[4] = 84;
        BinaryPrimitives.WriteUInt32LittleEndian(node[12..], logical);
        BinaryPrimitives.WriteUInt16LittleEndian(node[16..], unwritten ? (ushort)0x8002 : (ushort)2);
        node[20] = First;
        var crc = SuperBlockChecksumTest.ReferenceCrc32C(OwnerSeed(Seed, 2, Generation), node[..^4]);
        BinaryPrimitives.WriteUInt32LittleEndian(node[^4..], crc);

        using var raw = new TrackingStream(image);
        using var fs = new ExtFileSystem(raw);
        if (unwritten)
        {
            Assert.Contains("Unwritten", Assert.Throws<IOException>(() => fs.GetFiles("").ToArray()).Message);
            Assert.Equal(0, raw.Reads);
        }
        else
        {
            Assert.Equal(new[] { "a", "b" }, fs.GetFiles("").Select(Path.GetFileName));
            Assert.Equal(2, raw.Reads);
            Assert.False(fs.FileExists("missing"));
        }

        Assert.Equal(1, raw.ChildBlockReads);
    }

    [Fact]
    public void DuplicateAfterGapDoesNotInvalidateEarlierPointMatch()
    {
        var image = Image();
        Map(image, First, 0, First + 2);
        var leaf = image.AsSpan((First + 2) * Block, Block);
        Entry(leaf, 11, Block - 12, 'a');
        Protect(leaf, Seed, 2, Generation);
        using var raw = new TrackingStream(image);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("a"));
        Assert.Equal(1, raw.Reads);
        Assert.Contains("offset 2048", Assert.Throws<IOException>(() => fs.GetFiles("").ToArray()).Message);
        Assert.Equal(2, raw.Reads);
        Assert.True(fs.FileExists("a"));
        Assert.Throws<IOException>(() => fs.FileExists("missing"));
    }

    [Fact]
    public void VerifiedLeafBeforeOnlyGapsAndNodesCompletesListing()
    {
        var image = Image();
        FormerNode(image.AsSpan((First + 1) * Block, Block));
        Map(image, First, 0, First + 1, 0);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("a"));
        Assert.Single(fs.GetFiles(""));
        Assert.Throws<IOException>(() => fs.FileExists("missing"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(47)]
    public void InvalidNameAfterGapCannotPublishPartialResults(int value)
    {
        var image = Image();
        Map(image, First, 0, First + 2);
        var leaf = image.AsSpan((First + 2) * Block, Block);
        Entry(leaf, 11, Block - 12, (char)value);
        Protect(leaf, Seed, 2, Generation);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("a"));
        Assert.Contains("name", Assert.Throws<IOException>(() => fs.FileExists("absent")).Message);
        Assert.Throws<IOException>(() => fs.GetFiles("").ToArray());
        Assert.True(fs.FileExists("a"));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void FormerNodeRequiresInteriorPositionAndDirectoryIndex(int index, bool dirIndex)
    {
        var image = Image();
        if (!dirIndex)
        {
            var header = image.AsSpan(Block, Block);
            BinaryPrimitives.WriteUInt32LittleEndian(header[92..], 0);
            SuperBlockChecksumTest.UpdateChecksum(header);
        }

        FormerNode(image.AsSpan((First + index) * Block, Block));
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.GetFileSystemEntries("").ToArray());
    }

    [Theory]
    [InlineData(3, Generation)]
    [InlineData(2, Generation + 1)]
    public void LeafRequiresItsOwnDirectoryIdentity(uint owner, uint generation)
    {
        var image = Image();
        Protect(image.AsSpan(First * Block, Block), Seed, owner, generation);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Contains("checksum", Assert.Throws<IOException>(() => fs.Exists("a")).Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1016)]
    [InlineData(1024)]
    public void MatchingChecksumCannotAuthorizeInvalidRecordLength(int length)
    {
        var image = Image();
        var leaf = image.AsSpan(First * Block, Block);
        Entry(leaf, 11, length, 'a');
        Protect(leaf, Seed, 2, Generation);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.Exists("a"));
    }

    private static void Entry(Span<byte> leaf, uint inode, int length, char name)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(leaf, inode);
        BinaryPrimitives.WriteUInt16LittleEndian(leaf[4..], (ushort)length);
        leaf[6] = 1;
        leaf[8] = (byte)name;
    }

    /// <summary>Build a three-leaf root with hard links and an optional empty child directory.</summary>
    internal static byte[] Image(int size = Block, bool directory = false)
    {
        var image = new byte[16 * size];
        var header = SpaceAccountingTests.Header(size == Block ? 0 : size == 4096 ? 2 : 6, 16, 128, Math.Max(16, size / 128));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(92), 0x20);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(96), 0x2000);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(100), 0x400);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x270), Seed);
        header[0x175] = 1;
        SuperBlockChecksumTest.UpdateChecksum(header);
        header.CopyTo(image, Block);
        var descriptor = image.AsSpan(Math.Max(2048, size), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor[8..], 5);
        GroupDescriptorChecksumTest.UpdateMetadataChecksum(descriptor, 0, Seed);
        var root = image.AsSpan(5 * size + 128, 128);
        BinaryPrimitives.WriteUInt16LittleEndian(root, 0x41ed);
        BinaryPrimitives.WriteUInt16LittleEndian(root[26..], 2);
        BinaryPrimitives.WriteUInt32LittleEndian(root[4..], (uint)(3 * size));
        BinaryPrimitives.WriteUInt32LittleEndian(root[100..], Generation);
        for (var i = 0; i < 3; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(root[(40 + 4 * i)..], (uint)(First + i));
            var leaf = image.AsSpan((First + i) * size, size);
            Entry(leaf, directory && i == 2 ? 12u : 11u, size - 12, (char)('a' + i));
            Protect(leaf, Seed, 2, Generation);
        }

        InodeChecksumTest.UpdateChecksum(root, 2, Seed);
        var file = image.AsSpan(5 * size + 10 * 128, 128);
        BinaryPrimitives.WriteUInt16LittleEndian(file, 0x81a4);
        BinaryPrimitives.WriteUInt16LittleEndian(file[26..], 1);
        InodeChecksumTest.UpdateChecksum(file, 11, Seed);
        var child = image.AsSpan(5 * size + 11 * 128, 128);
        BinaryPrimitives.WriteUInt16LittleEndian(child, 0x41ed);
        BinaryPrimitives.WriteUInt16LittleEndian(child[26..], 2);
        InodeChecksumTest.UpdateChecksum(child, 12, Seed);
        return image;
    }

    internal static uint OwnerSeed(uint seed, uint number, uint generation)
    {
        Span<byte> identity = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(identity, number);
        BinaryPrimitives.WriteUInt32LittleEndian(identity[4..], generation);
        return SuperBlockChecksumTest.ReferenceCrc32C(seed, identity);
    }

    /// <summary>Finish an independently constructed leaf after reserving its final twelve bytes.</summary>
    internal static void Protect(Span<byte> leaf, uint seed, uint number, uint generation)
    {
        var tail = leaf[^12..];
        tail.Clear();
        tail[4] = 12;
        tail[7] = 0xde;
        var checksum = SuperBlockChecksumTest.ReferenceCrc32C(OwnerSeed(seed, number, generation), leaf[..^12]);
        BinaryPrimitives.WriteUInt32LittleEndian(tail[8..], checksum);
    }

    internal static void FormerNode(Span<byte> node, int encoding = Block, uint generation = Generation)
    {
        node.Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(node[4..], (ushort)encoding);
        BinaryPrimitives.WriteUInt16LittleEndian(node[8..], (ushort)((node.Length - 16) / 8));
        node[10] = 1;
        node[12] = 2;
        var checksum = SuperBlockChecksumTest.ReferenceCrc32C(OwnerSeed(Seed, 2, generation), node[..24]);
        BinaryPrimitives.WriteUInt32LittleEndian(node[^4..], checksum);
    }
}