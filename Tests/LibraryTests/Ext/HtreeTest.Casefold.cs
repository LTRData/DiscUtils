using DiscUtils;
using DiscUtils.Ext;
using DiscUtils.Streams;
using DiscUtils.Vfs;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace LibraryTests.Ext;

public partial class HtreeTest
{
    // Construct an isolated directory from an ordinary fixture's decoded inode
    // and a separate superblock. Never change the mounted filesystem or its gate.
    private sealed class FoldedDirectory : IDisposable
    {
        private const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
        private delegate void Validate(ReadOnlySpan<byte> header);

        private readonly ExtFileSystem fs;
        private readonly Func<IEnumerable<ExtDirectoryEntry>> rawEntries;
        private readonly Func<object> entries;
        internal readonly Func<string, VfsDirEntry?> Lookup;
        internal readonly Func<byte[], bool, VfsDirEntry?> Raw;

        internal FoldedDirectory(Stream stream, int flags = 0, string path = "", Encoding? encoding = null)
        {
            fs = new ExtFileSystem(stream, new FileSystemParameters { FileNameEncoding = encoding ?? Encoding.UTF8 });
            var vfs = typeof(VfsFileSystemFacade).GetField("_wrapped", Internal)?.GetValue(fs)
                ?? throw new MissingFieldException("_wrapped");
            var directory = vfs.GetType().GetMethod("GetDirectory", Internal)?.Invoke(vfs, [path])
                ?? throw new MissingMethodException("GetDirectory");
            var type = directory.GetType();
            var source = vfs.GetType().GetProperty("Context", Internal)?.GetValue(vfs)
                ?? throw new MissingMemberException("Context");
            var context = Activator.CreateInstance(source.GetType());
            Assert.NotNull(context);
            foreach (var property in source.GetType().GetProperties().Where(static property => property.CanWrite))
            {
                property.SetValue(context, property.GetValue(source));
            }

            var header = new byte[Block];
            stream.Position = Block;
            Assert.Equal(header.Length, stream.Read(header, 0, header.Length));
            var super = type.Assembly.GetType("DiscUtils.Ext.SuperBlock");
            Assert.NotNull(super);
            var propertyInfo = context.GetType().GetProperty("SuperBlock");
            Assert.NotNull(propertyInfo);
            propertyInfo.SetValue(context, Parse(super, header, 1, flags));
            var inode = type.BaseType?.GetProperty("Inode", Internal)?.GetValue(directory)
                ?? throw new MissingMemberException("Inode");
            var field = inode.GetType().GetField("Flags") ?? throw new MissingFieldException("Flags");
            field.SetValue(inode, Enum.ToObject(field.FieldType, Convert.ToUInt32(field.GetValue(inode)) | 0x40000000u));
            var instance = Activator.CreateInstance(type, context, path.Length == 0 ? 2u : 11u, inode);
            Assert.NotNull(instance);
            Lookup = Bind<Func<string, VfsDirEntry?>>("GetEntryByName");
            Raw = Bind<Func<byte[], bool, VfsDirEntry?>>("GetRawEntry");
            entries = Bind<Func<object>>("get_AllEntries");
            rawEntries = Bind<Func<IEnumerable<ExtDirectoryEntry>>>("GetRawEntries");

            T Bind<T>(string method) where T : Delegate
            {
                var info = type.GetMethod(method, Internal | BindingFlags.Public)
                    ?? throw new MissingMethodException(method);
                return (T)info.CreateDelegate(typeof(T), instance);
            }
        }

        internal static object Parse(Type type, byte[] header, int encoding, int flags)
        {
            header[98] |= 2;
            Put16(header, 0x27c, encoding);
            Put16(header, 0x27e, flags);
            SuperBlockChecksumTest.UpdateChecksum(header);
            var parsed = Assert.IsAssignableFrom<IByteArraySerializable>(Activator.CreateInstance(type));
            parsed.ReadFrom(header);
            var method = type.GetMethod("ValidateStructure", Internal) ?? throw new MissingMethodException("ValidateStructure");
            ((Validate)method.CreateDelegate(typeof(Validate), parsed))(header);
            return parsed;
        }

        internal string[] Names()
        {
            var result = entries();
            return Assert.IsAssignableFrom<IEnumerable<string>>(result.GetType().GetProperty("Keys")?.GetValue(result)).ToArray();
        }

        internal int RawCount() => rawEntries().Count();

        public void Dispose() => fs.Dispose();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(65535)]
    public void InvalidCasefoldEncodingIsDistinctFromUnsupportedAdmission(int encoding)
    {
        var header = Image().AsSpan(Block, Block).ToArray();
        var type = typeof(ExtFileSystem).Assembly.GetType("DiscUtils.Ext.SuperBlock");
        Assert.NotNull(type);
        var error = Assert.Throws<IOException>(() => FoldedDirectory.Parse(type, header, encoding, 0));
        Assert.Contains("casefold encoding", error.Message);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, true)]
    [InlineData(32768, true)]
    public void FoldedCompatibilityScanIsIndependentOfVisibilityAndRawIdentity(int flags, bool fallback)
    {
        var image = Image(node: true);
        Name(image, 1, "C"u8, 12);
        Name(image, 2, "B"u8);
        using var stream = new TraceStream(image, Block);
        using var dir = new FoldedDirectory(stream, flags);
        stream.Blocks.Clear();
        Assert.Equal(fallback, dir.Lookup("b") != null);
        Assert.Equal(fallback, stream.Blocks.Contains(2));
        Assert.Equal(new[] { "C" }, dir.Names());
        Assert.Equal(fallback, dir.Lookup("c") != null);
        Assert.Null(dir.Raw("b"u8.ToArray(), false));
        Assert.Equal(fallback, dir.Raw("B"u8.ToArray(), false) != null);
        Assert.Equal(fallback, dir.Raw("b"u8.ToArray(), true) != null);
        Assert.Null(dir.Lookup("missing"));
        Assert.Equal(fallback, dir.Lookup("b") != null);
        Assert.Equal(new[] { "C" }, dir.Names());
        Assert.Equal(1, dir.RawCount());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void FoldedDirectLookupOnlyRequiresItsSelectedPath(int depth)
    {
        var image = depth == 2 ? DeepIndex() : Image(node: depth == 1);
        Name(image, 1, "B"u8);
        Data(image, 2)[100] ^= 1;
        using var stream = new TraceStream(image, Block);
        using var dir = new FoldedDirectory(stream);
        stream.Blocks.Clear();
        Assert.Equal("B", dir.Lookup("b")?.FileName);
        Assert.DoesNotContain(2, stream.Blocks);
        Assert.Throws<IOException>(() => dir.Lookup("c"));
        Assert.Throws<IOException>(() => dir.Names());
        Assert.Throws<IOException>(() => dir.Raw("b"u8.ToArray(), false));
        Assert.Equal("B", dir.Raw("B"u8.ToArray(), false)?.FileName);
        Assert.Equal("B", dir.Lookup("b")?.FileName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FoldedLinearPrefixRetainsItsBarrierAcrossListing(bool listFirst)
    {
        var image = DirectoryChecksumTest.Image();
        Name(image, 0, "Straße"u8);
        DirectoryChecksumTest.FormerNode(Data(image, 1));
        using var stream = new MemoryStream(image, false);
        using var dir = new FoldedDirectory(stream);
        if (!listFirst)
        {
            Assert.Equal("Straße", dir.Lookup("STRASSE")?.FileName);
            Assert.Throws<IOException>(() => dir.Lookup("C"));
        }

        Assert.Equal(2, dir.Names().Length);
        Assert.Throws<IOException>(() => dir.Lookup("C"));
        Assert.Equal("Straße", dir.Lookup("strasse")?.FileName);
        Assert.Throws<IOException>(() => dir.Raw("STRASSE"u8.ToArray(), false));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void InvalidStoredBytesNeverAliasAReplacementCharacter(int flags)
    {
        var image = DirectoryChecksumTest.Image();
        Name(image, 1, [65, 128]);
        using var stream = new MemoryStream(image, false);
        using var dir = new FoldedDirectory(stream, flags);
        Assert.Equal(3, dir.RawCount());
        Assert.Equal(3, dir.Names().Length);
        Assert.Null(dir.Lookup("a�"));
        Assert.Equal("c", dir.Lookup("C")?.FileName);
        if (flags == 1)
        {
            Assert.Throws<ArgumentException>(() => dir.Raw([65, 128], false));
            Assert.Throws<IOException>(() => dir.Raw([65, 128], true));
            Assert.Throws<IOException>(() => dir.Lookup("A�"));
        }
        else
        {
            Assert.NotNull(dir.Raw([65, 128], false));
            Assert.Null(dir.Raw([97, 128], true));
            Assert.NotNull(dir.Lookup("A�"));
        }
    }

    [Fact]
    public void FoldedConflictCannotPublishOrPoisonAnEarlierLeaf()
    {
        var image = DirectoryChecksumTest.Image();
        Name(image, 0, "Å"u8);
        Name(image, 2, "A\u030a"u8, 12);
        using var stream = new MemoryStream(image, false);
        using var dir = new FoldedDirectory(stream);
        Assert.Equal("Å", dir.Lookup("å")?.FileName);
        Assert.Throws<IOException>(() => dir.Names());
        Assert.Equal(3, dir.RawCount());
        Assert.Throws<IOException>(() => dir.Lookup("missing"));
        Assert.Equal("Å", dir.Lookup("å")?.FileName);
    }

    [Fact]
    public void FoldedInlineUsesBothRegionsAndPreservesStoredCase()
    {
        using var stream = new MemoryStream(InlineDirectoryTest.Image(), false);
        using var dir = new FoldedDirectory(stream, path: "file");
        Assert.Equal("c", dir.Lookup("C")?.FileName);
        Assert.Equal("a", dir.Lookup("A")?.FileName);
        Assert.Null(dir.Raw("C"u8.ToArray(), false));
        Assert.Equal(3, dir.Names().Length);
    }

    // libext2fs over three folded sigmas, seed bytes 00 through 0f.
    [Theory]
    [InlineData(0, 0x81b0033cu)]
    [InlineData(1, 0xe49df8fau)]
    [InlineData(2, 0xfda9a198u)]
    [InlineData(3, 0xda97631cu)]
    [InlineData(4, 0x2ffd12a8u)]
    [InlineData(5, 0xa4368a5au)]
    public void FoldedRoutingAndVisibilityUseTheSameHash(int version, uint major)
    {
        var image = Image();
        var header = image.AsSpan(Block, Block);
        for (byte i = 0; i < 16; i++)
        {
            header[236 + i] = i;
        }

        Put32(header, 352, version < 3 ? 1u : 2u);
        SuperBlockChecksumTest.UpdateChecksum(header);
        var root = Data(image, 0);
        root[28] = (byte)(version % 3);
        Slots(root, 32, true, 1, 2, 1);
        Put32(root, 40, major);
        Put32(root, 48, major + 2);
        Seal(root, 32);
        Name(image, 2, "Σςσ"u8);
        using var stream = new TraceStream(image, Block);
        using var dir = new FoldedDirectory(stream, 2);
        stream.Blocks.Clear();
        Assert.Equal("Σςσ", dir.Lookup("ΣΣΣ")?.FileName);
        Assert.Equal(new[] { 0, 2 }, stream.Blocks);
        Assert.Contains("Σςσ", dir.Names());
        Assert.NotNull(dir.Raw("Σςσ"u8.ToArray(), false));
        Assert.Null(dir.Raw("σσσ"u8.ToArray(), false));
    }

    [Fact]
    public void FoldedCollisionRetriesTheSamePathWithoutPhysicalRescue()
    {
        var image = TwoNodes(0x039c796d);
        Name(image, 1, "x"u8);
        Name(image, 2, "B"u8);
        using var stream = new TraceStream(image, Block);
        using var dir = new FoldedDirectory(stream);
        stream.Blocks.Clear();
        stream.FailBlock = 4;
        Assert.Throws<EndOfStreamException>(() => dir.Lookup("B"));
        Assert.Equal(new[] { 0, 3, 1, 4 }, stream.Blocks);
        stream.Blocks.Clear();
        Assert.Equal("B", dir.Lookup("b")?.FileName);
        Assert.Equal(new[] { 0, 3, 1, 4, 2 }, stream.Blocks);
    }

    [Fact]
    public void FoldedMissRequiresCleanPhysicalEvidence()
    {
        var image = Image(node: true);
        Name(image, 1, "other"u8);
        Data(image, 2)[100] ^= 1;
        using var stream = new TraceStream(image, Block);
        using var dir = new FoldedDirectory(stream);
        Assert.Throws<IOException>(() => dir.Lookup("B"));
        Data(image, 2)[100] ^= 1;
        Data(image, 3)[^1] ^= 1;
        Assert.Throws<IOException>(() => dir.Lookup("B"));
        Data(image, 3)[^1] ^= 1;
        Assert.Null(dir.Lookup("B"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FoldedDisplayConflictIsIndependentOfRecordOrder(bool reverse)
    {
        var image = DirectoryChecksumTest.Image();
        Name(image, reverse ? 1 : 0, "A*"u8);
        Name(image, reverse ? 0 : 1, "a_"u8, 12);
        using var stream = new MemoryStream(image, false);
        using var dir = new FoldedDirectory(stream);
        Assert.Throws<IOException>(() => dir.Names());
        Assert.Equal(3, dir.RawCount());
        Assert.NotNull(dir.Lookup("A_"));
        Assert.Throws<IOException>(() => dir.Lookup("missing"));
    }

    [Fact]
    public void NonDefaultEncodingNeverFoldsReplacementText()
    {
        var image = Image();
        Name(image, 1, "ß"u8);
        using var stream = new MemoryStream(image, false);
        using var dir = new FoldedDirectory(stream, encoding: Encoding.ASCII);
        Assert.Contains("__", dir.Names());
        Assert.NotNull(dir.Lookup("__"));
        Assert.Null(dir.Lookup("ss"));
        Assert.Equal("c", dir.Lookup("C")?.FileName);
    }

    [Fact]
    public void ExpandedDisplayAndLongAndEmptyFoldsRemainDistinct()
    {
        var image = DirectoryChecksumTest.Image();
        var longName = new string('각', 85);
        Name(image, 0, Enumerable.Repeat((byte)0xff, 255).ToArray());
        Name(image, 1, Encoding.UTF8.GetBytes(longName));
        Name(image, 2, "\u00ad"u8);
        using var stream = new MemoryStream(image, false);
        using var dir = new FoldedDirectory(stream);
        Assert.NotNull(dir.Lookup(new string('�', 255)));
        Assert.NotNull(dir.Lookup(longName));
        Assert.Null(dir.Lookup(longName + "a"));
        Assert.NotNull(dir.Lookup("\ufe0f"));
        Assert.Equal(3, dir.Names().Length);
    }

    [Fact]
    public void ChecksumFreeFoldedLookupPreservesExactSanitizedAndLiteralNames()
    {
        var image = RawNameTest.Image("file_a"u8.ToArray(), "file:b"u8.ToArray());
        using var stream = new MemoryStream(image, false);
        using var dir = new FoldedDirectory(stream);
        Assert.Equal("file_a", dir.Lookup("FILE_A")?.FileName);
        Assert.Equal("file_b", dir.Lookup("file_b")?.FileName);
        Assert.Null(dir.Lookup("FILE_B"));
        Assert.Null(dir.Raw("file_b"u8.ToArray(), false));
        Assert.NotNull(dir.Raw("file:b"u8.ToArray(), false));
    }

    [Fact]
    public void FoldedPrefixCanCrossAGapButCannotHideACorruptSuffix()
    {
        var image = DirectoryChecksumTest.Image();
        var inode = RootInode(image);
        Put32(inode, 44, 0);
        InodeChecksumTest.UpdateChecksum(inode, 2, Seed);
        Data(image, 2)[100] ^= 1;
        using var stream = new MemoryStream(image, false);
        using var dir = new FoldedDirectory(stream);
        Assert.NotNull(dir.Lookup("A"));
        Assert.Throws<IOException>(() => dir.Lookup("C"));
        Assert.NotNull(dir.Lookup("A"));
        Data(image, 2)[100] ^= 1;
        Assert.NotNull(dir.Lookup("C"));
        Assert.Equal(new[] { "a", "c" }, dir.Names());
    }

    [Fact]
    public void FoldedCompatibilityScanValidatesUnselectedNodesBeforeReportingAMiss()
    {
        var image = TwoNodes(0x80000000);
        Data(image, 4)[^1] ^= 1;
        using var stream = new TraceStream(image, Block);
        using var dir = new FoldedDirectory(stream);
        Assert.NotNull(dir.Lookup("B"));
        Assert.Throws<IOException>(() => dir.Raw("B"u8.ToArray(), false));
        Assert.Contains(4, stream.Blocks);
        Assert.NotNull(dir.Lookup("B"));
    }

    [Fact]
    public void SameLeafFoldedConflictInvalidatesTheEntireMatch()
    {
        var image = Image();
        var leaf = Data(image, 1);
        Put16(leaf, 4, 12);
        Put32(leaf, 12, 12);
        Put16(leaf, 16, Block - 24);
        leaf[18] = 1;
        leaf[20] = (byte)'B';
        DirectoryChecksumTest.Protect(leaf, Seed, 2, 17);
        using var stream = new MemoryStream(image, false);
        using var dir = new FoldedDirectory(stream);
        Assert.Throws<IOException>(() => dir.Lookup("B"));
        Assert.NotNull(dir.Raw("B"u8.ToArray(), false));
        Assert.Throws<IOException>(() => dir.Names());
        Assert.NotNull(dir.Lookup("C"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmptyChecksumFreeLeafIsNotAnInteriorNode(bool node)
    {
        var image = Image(checksum: false, node: node);
        var empty = Data(image, 1);
        empty.Clear();
        Put16(empty, 4, Block);
        Name(image, 2, "B"u8);
        using var stream = new TraceStream(image, Block);
        using var dir = new FoldedDirectory(stream);
        Assert.Equal("B", dir.Lookup("b")?.FileName);
        Assert.Null(dir.Lookup("missing"));
        Assert.Null(dir.Raw("b"u8.ToArray(), false));
    }
}