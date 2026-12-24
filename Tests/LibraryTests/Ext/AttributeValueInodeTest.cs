using DiscUtils.Ext;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;

namespace LibraryTests.Ext;

/// <summary>Separate owner validation, name discovery and selected EA_INODE reads.</summary>
public class AttributeValueInodeTest
{
    private const int Block = 1024;
    private const int Maximum = 1 << 24;
    private const uint Seed = 0x12345678;

    private static Span<byte> Record(byte[] image, int number = 11)
        => image.AsSpan((4 * Block) + ((number - 1) * 256), 256);

    private static Span<byte> Body(byte[] image) => Record(image)[164..];

    private static void Put(Span<byte> data, int offset, uint value)
        => BinaryPrimitives.WriteUInt32LittleEndian(data[offset..], value);

    // One-byte suffixes give the independently predictable e_hash = CRC xor suffix << 16.
    private static void Reference(Span<byte> entry, byte key, uint number, uint length, uint crc)
    {
        InodeAttributeTest.Entry(entry, 1, [key], 4, length);
        Put(entry, 4, number);
        Put(entry, 12, crc ^ ((uint)key << 16));
    }

    internal static byte[] Image(bool checksum = false)
    {
        var image = InodeChecksumTest.CreateImage(256, 32, checksum, Seed, checksum);
        var header = image.AsSpan(Block, Block);
        Put(header, 96, checksum ? 0x2402u : 0x402u);
        var seed = checksum ? Seed : SuperBlockChecksumTest.ReferenceCrc32C(uint.MaxValue, header.Slice(104, 16));
        var data = image.AsSpan(27 * Block, Block + 1);
        data[0] = 0xab;
        data[Block] = 0x7f;
        image[(28 * Block) + 1] = 0xff; // Slack must not enter the checksum.
        var crc = SuperBlockChecksumTest.ReferenceCrc32C(seed, data);
        Put(Record(image), 160, 0xea020000);
        Body(image).Clear();
        Reference(Body(image), (byte)'a', 13, Block + 1, crc);
        Reference(Body(image)[20..], (byte)'b', 13, Block + 1, crc);
        var target = Record(image, 13);
        target.Clear();
        Put(target, 0, 0x8180);
        Put(target, 4, Block + 1);
        Put(target, 8, crc);
        target[26] = 1;
        Put(target, 32, 0x200000);
        Put(target, 36, 2);
        Put(target, 40, 27);
        Put(target, 44, 28);
        target[128] = 32;
        if (checksum)
        {
            SuperBlockChecksumTest.UpdateChecksum(header);
            InodeChecksumTest.UpdateChecksum(Record(image), 11, Seed);
            InodeChecksumTest.UpdateChecksum(target, 13, Seed);
        }

        return image;
    }

    private sealed class TracedImage(byte[] image) : MemoryStream(image, writable: false)
    {
        public int PayloadReads { get; private set; }

        public bool RejectOwner { get; set; }

        public bool FailTail { get; set; }

        public override long Position
        {
            get => base.Position;
            set
            {
                if ((value == 27 * Block) || (value == 28 * Block))
                {
                    PayloadReads++;
                    if (FailTail && value == 28 * Block)
                    {
                        throw new IOException("Tail read failed");
                    }
                }

                if (RejectOwner && (value == 24 * Block || value == (4 * Block) + (10 * 256)))
                {
                    throw new IOException("Repeated path or owner read");
                }

                base.Position = value;
            }
        }
    }

    [Fact]
    public void EncryptedValueInodeRefusesPayloadButPreservesDiscovery()
    {
        var image = Image(true);
        var target = Record(image, 13);
        target[33] |= 8;
        InodeChecksumTest.UpdateChecksum(target, 13, Seed);
        using var raw = new TracedImage(image);
        using var fs = new ExtFileSystem(raw);
        var names = fs.GetExtendedAttributeNamesNoFollow("file");
        Assert.Equal(2, names.Count);
        Assert.Throws<IOException>(() => fs.GetExtendedAttribute(names[0]));
        Assert.Throws<IOException>(() => fs.GetRawExtendedAttributeNoFollow(["alias"u8.ToArray()], 1, "b"u8.ToArray()));
        Assert.Equal(2, fs.GetExtendedAttributeNamesNoFollow("alias").Count);
        Assert.Equal(0, raw.PayloadReads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DescriptorsShareOnlyWithinOneSnapshot(bool checksum)
    {
        var image = Image(checksum);
        using var raw = new TracedImage(image);
        using var fs = new ExtFileSystem(raw);
        var names = fs.GetExtendedAttributeNamesNoFollow("file");
        var alias = fs.GetRawExtendedAttributeNamesNoFollow(["alias"u8.ToArray()]);
        Assert.Equal(2, names.Count);
        Assert.Equal(13u, names[0].ValueInodeNumber);
        Assert.Equal(Block + 1, names[0].ValueLength);
        Assert.Equal(names[0].GetNameBytes(), alias[0].GetNameBytes());
        Assert.Null(fs.GetExtendedAttributeNoFollow("file", 1, "z"u8.ToArray()));
        Assert.Equal(0, raw.PayloadReads);
        var all = fs.GetExtendedAttributesNoFollow("file");
        Assert.Equal(2, raw.PayloadReads);
        var expected = image.AsSpan(27 * Block, Block + 1).ToArray();
        Assert.Equal(expected, all[0].GetValueBytes());
        Assert.Equal(expected, all[1].GetValueBytes());
        raw.RejectOwner = true;
        names[0].GetNameBytes()[0] = 0;
        fs.GetExtendedAttribute(names[0])[0] = 0;
        Assert.Equal(expected, fs.GetExtendedAttribute(alias[0]));
        Assert.Equal(expected, fs.GetExtendedAttribute(names[1]));
        raw.FailTail = true;
        Assert.Throws<IOException>(() => fs.GetExtendedAttribute(names[0]));
        raw.FailTail = false;
        Assert.Equal(expected, fs.GetExtendedAttribute(names[0]));
    }

    [Fact]
    public void DescriptorIdentityAndLifetime()
    {
        var image = ExternalAttributeTest.CombinedImage();
        using var raw = new MemoryStream(image, writable: false);
        using var first = new ExtFileSystem(raw);
        using var second = new ExtFileSystem(raw);
        var names = first.GetRawExtendedAttributeNamesNoFollow(["file"u8.ToArray()]);
        var body = names[1];
        var block = names[2];
        Assert.Null(body.ValueInodeNumber);
        Assert.False(body.IsExternal);
        Assert.True(block.IsExternal);
        Assert.Equal(body.GetNameBytes(), block.GetNameBytes());
        Assert.Equal("a"u8.ToArray(), first.GetExtendedAttribute(body));
        Assert.Equal("b"u8.ToArray(), first.GetExtendedAttribute(block));
        Assert.Equal("a"u8.ToArray(), first.GetExtendedAttributeNoFollow("alias", 1, "b"u8.ToArray()));
        Assert.Throws<ArgumentNullException>(() => first.GetExtendedAttribute(null!));
        Assert.Throws<ArgumentException>(() => second.GetExtendedAttribute(body));
        first.Dispose();
        Assert.Throws<ObjectDisposedException>(() => first.GetExtendedAttribute(block));
        Assert.Throws<ObjectDisposedException>(() => first.GetExtendedAttributeNamesNoFollow("file"));
        Assert.Throws<ObjectDisposedException>(() => first.GetRawExtendedAttributeNamesNoFollow([]));
        Assert.Equal("b"u8.ToArray(), block.GetNameBytes());
        Assert.Equal(1, block.ValueLength);
        Assert.Equal("b"u8.ToArray(), second.GetExtendedAttribute(second.GetExtendedAttributeNamesNoFollow("alias")[2]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoFallbackAcrossStores(bool brokenBody)
    {
        var image = Image();
        Put(Record(image), 104, 31);
        var block = image.AsSpan(31 * Block);
        Put(block, 0, 0xea020000);
        Put(block, 4, 1);
        Put(block, 8, 1);
        InodeAttributeTest.Entry(block[32..], 1, "a"u8, 1020, 1);
        block[1020] = 0x99;
        if (brokenBody)
        {
            Body(image)[12] ^= 1;
        }
        else
        {
            Body(image)[32] ^= 1;
        }

        using var raw = new TracedImage(image);
        using var fs = new ExtFileSystem(raw);
        var entries = fs.GetExtendedAttributeNamesNoFollow("alias");
        Assert.Equal(3, entries.Count);
        Assert.Equal(new byte[] { 0x99 }, fs.GetExtendedAttribute(entries[2]));
        Assert.Equal(0, raw.PayloadReads);
        Assert.Throws<IOException>(() => fs.GetExtendedAttributesNoFollow("file"));
        Assert.Throws<IOException>(() => fs.GetExtendedAttribute(entries[brokenBody ? 0 : 1]));
        Assert.Equal(0xab, fs.GetExtendedAttribute(entries[brokenBody ? 1 : 0])[0]);
        if (brokenBody)
        {
            Assert.Throws<IOException>(() => fs.GetRawExtendedAttributeNoFollow(["file"u8.ToArray()], 1, "a"u8.ToArray()));
        }
        else
        {
            Assert.Equal((byte)0xab, fs.GetExtendedAttributeNoFollow("file", 1, "a"u8.ToArray())?[0]);
        }

        Assert.Equal(new byte[] { 0x99 }, fs.GetExtendedAttribute(entries[2]));
    }

    [Theory]
    [InlineData(2u, 1u)]
    [InlineData(10u, 1u)]
    [InlineData(17u, 1u)]
    [InlineData(uint.MaxValue, 1u)]
    [InlineData(13u, 0u)]
    [InlineData(13u, Maximum + 1u)]
    [InlineData(13u, uint.MaxValue)]
    public void InvalidLateDescriptorRejectsEntireBody(uint number, uint size)
    {
        var image = Image();
        Reference(Body(image)[20..], (byte)'b', number, size, 0);
        using var raw = new TracedImage(image);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("file"));
        Assert.Throws<IOException>(() => fs.GetFileInfoNoFollow("file"));
        Assert.Throws<IOException>(() => fs.GetExtendedAttributeNamesNoFollow("file"));
        Assert.Throws<IOException>(() => fs.GetExtendedAttributeNoFollow("file", 1, "a"u8.ToArray()));
        Assert.Equal(0, raw.PayloadReads);
    }

    [Theory]
    [InlineData(0, 0x41edu)]
    [InlineData(4, 1u)]
    [InlineData(8, 0u)]
    [InlineData(26, 0u)]
    [InlineData(26, 2u)]
    [InlineData(32, 0u)]
    [InlineData(32, 0x10200000u)]
    [InlineData(36, 0u)]
    [InlineData(40, 20u)]
    [InlineData(44, 0u)]
    [InlineData(44, 32u)]
    [InlineData(104, 31u)]
    [InlineData(108, 1u)]
    [InlineData(160, 0xea020000u)]
    public void TargetFailureIsLocalToSelectedValues(int offset, uint word)
    {
        var image = Image(true);
        var target = Record(image, 13);
        Put(target, offset, word);
        InodeChecksumTest.UpdateChecksum(target, 13, Seed);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var entries = fs.GetExtendedAttributeNamesNoFollow("file");
        Assert.Equal(2, entries.Count);
        Assert.Throws<IOException>(() => fs.GetExtendedAttribute(entries[0]));
        Assert.Throws<IOException>(() => fs.GetExtendedAttributeNoFollow("file", 1, "b"u8.ToArray()));
        Assert.Null(fs.GetExtendedAttributeNoFollow("file", 1, "missing"u8.ToArray()));
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("alias"));
    }

    [Theory]
    [InlineData(0u, 1u)]
    [InlineData(1u, 0u)]
    [InlineData(uint.MaxValue, uint.MaxValue)]
    public void NonzeroCountDoesNotRequireGlobalCensus(uint high, uint low)
    {
        var image = Image();
        var target = Record(image, 13);
        Put(target, 12, high);
        Put(target, 36, low);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(2, fs.GetExtendedAttributesNoFollow("file").Count);
    }

    [Fact]
    public void BadInodeChecksumIsDeferredAndRetryable()
    {
        var image = Image(true);
        var target = Record(image, 13);
        target[124] ^= 1;
        using var raw = new TracedImage(image);
        using var fs = new ExtFileSystem(raw);
        var descriptor = fs.GetExtendedAttributeNamesNoFollow("file")[0];
        Assert.Throws<IOException>(() => fs.GetExtendedAttribute(descriptor));
        Assert.Equal(0, raw.PayloadReads);
        target[124] ^= 1;
        Assert.Equal(Block + 1, fs.GetExtendedAttribute(descriptor).Length);
        image[28 * Block] ^= 1;
        Assert.Throws<IOException>(() => fs.GetExtendedAttribute(descriptor));
        using var reopened = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => reopened.GetExtendedAttributesNoFollow("alias"));
    }

    [Fact]
    public void LegacyBackpointerCannotExcuseUnverifiedBytes()
    {
        var image = Image();
        var target = Record(image, 13);
        Put(target, 16, 11);
        Record(image)[100..104].CopyTo(target[100..]);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var descriptor = fs.GetExtendedAttributeNamesNoFollow("file")[0];
        Assert.Equal(Block + 1, fs.GetExtendedAttribute(descriptor).Length);
        image[27 * Block] ^= 1;
        Assert.Throws<IOException>(() => fs.GetExtendedAttribute(descriptor));
    }

    [Theory]
    [InlineData(11u)]
    [InlineData(16u)]
    public void InRangeReferenceCanBeListedWithoutDereference(uint number)
    {
        var image = Image();
        Put(Body(image), 4, number);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var entries = fs.GetExtendedAttributeNamesNoFollow("file");
        Assert.Equal(number, entries[0].ValueInodeNumber);
        Assert.Throws<IOException>(() => fs.GetExtendedAttribute(entries[0]));
        Assert.Equal(Block + 1, fs.GetExtendedAttribute(entries[1]).Length);
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(65535u)]
    [InlineData(65536u)]
    [InlineData(65537u)]
    [InlineData(Maximum - 1u)]
    [InlineData(Maximum)]
    public void IndividualLimitIsIndependentOfLinuxUserBuffer(uint size)
    {
        var image = Image();
        Put(Body(image), 8, size);
        Put(Body(image)[20..], 8, size);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal((int)size, fs.GetExtendedAttributeNamesNoFollow("file")[0].ValueLength);
        // Two references count only once. The deliberately mismatched target
        // must be reached rather than refusing the aggregate.
        Assert.Contains("size mismatch", Assert.Throws<IOException>(() => fs.GetExtendedAttributesNoFollow("file")).Message);
    }

    [Fact]
    public void AggregateLimitPrecedesPayloadReadsAndLeavesExactAccess()
    {
        var image = Image();
        Reference(Body(image)[40..], (byte)'c', 14, Maximum - Block, 0);
        using var raw = new TracedImage(image);
        using var fs = new ExtFileSystem(raw);
        var entries = fs.GetExtendedAttributeNamesNoFollow("file");
        Assert.Throws<NotSupportedException>(() => fs.GetExtendedAttributesNoFollow("file"));
        Assert.Throws<NotSupportedException>(() => fs.GetRawExtendedAttributesNoFollow(["alias"u8.ToArray()]));
        Assert.Equal(0, raw.PayloadReads);
        Assert.Equal(Block + 1, fs.GetExtendedAttribute(entries[1]).Length);
        Assert.Throws<IOException>(() => fs.GetExtendedAttribute(entries[2]));
        Assert.Equal(Block + 1, fs.GetExtendedAttributeNoFollow("alias", 1, "a"u8.ToArray())?.Length);
        Put(Body(image)[40..], 8, Maximum - Block - 1);
        Assert.Throws<IOException>(() => fs.GetExtendedAttributesNoFollow("file"));
        Assert.True(raw.PayloadReads > 4);
    }

    [Fact]
    public void ConflictingSharedLengthsAreRejectedBeforePayloadReads()
    {
        var image = Image();
        Put(Body(image)[20..], 8, Block);
        using var raw = new TracedImage(image);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.GetExtendedAttributesNoFollow("file"));
        Assert.Equal(0, raw.PayloadReads);
        var names = fs.GetExtendedAttributeNamesNoFollow("file");
        Assert.Equal(Block + 1, fs.GetExtendedAttribute(names[0]).Length);
        Assert.Throws<IOException>(() => fs.GetExtendedAttribute(names[1]));
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(1, false)]
    [InlineData(0x8002, false)]
    public void ZeroBytesRequireInitializedCoverage(int blocks, bool readable)
    {
        var image = Image();
        var target = Record(image, 13);
        Put(target, 32, 0x280000);
        target[40..100].Clear();
        Put(target, 40, 0x1f30a);
        target[44] = 4;
        BinaryPrimitives.WriteUInt16LittleEndian(target[56..], (ushort)blocks);
        Put(target, 60, 27);
        var value = image.AsSpan(27 * Block, Block + 1);
        value.Clear();
        var seed = SuperBlockChecksumTest.ReferenceCrc32C(uint.MaxValue, image.AsSpan(Block + 104, 16));
        var crc = SuperBlockChecksumTest.ReferenceCrc32C(seed, value);
        Put(target, 8, crc);
        Reference(Body(image), (byte)'a', 13, Block + 1, crc);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var descriptor = fs.GetExtendedAttributeNamesNoFollow("file")[0];
        if (readable)
        {
            Assert.Equal(value.ToArray(), fs.GetExtendedAttribute(descriptor));
        }
        else
        {
            Assert.Throws<IOException>(() => fs.GetExtendedAttribute(descriptor));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FeatureAndCreatorGate(bool hurd)
    {
        var image = Image();
        if (hurd)
        {
            Put(image.AsSpan(Block), 72, 1);
            using var invalid = new MemoryStream(image, writable: false);
            Assert.Throws<IOException>(() => new ExtFileSystem(invalid));
            return;
        }

        Put(image.AsSpan(Block), 96, 2);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.GetFileInfoNoFollow("file"));
    }

    [Theory]
    [InlineData(0x267cd3bcu)]
    [InlineData(0x3963d3bcu)]
    public void LiteralSuffixSupportsBothHistoricalPromotions(uint hash)
    {
        // Independent bytewise CRC and rotate/XOR vectors for UUID 0123456789ABCDEF.
        var image = Image();
        InodeAttributeTest.Entry(Body(image), 1, [0xc3, 0xa9], ushort.MaxValue, Block + 1);
        Put(Body(image), 12, hash);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(image.AsSpan(27 * Block, Block + 1).ToArray(),
            fs.GetExtendedAttributeNoFollow("file", 1, [0xc3, 0xa9]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(59)]
    [InlineData(60)]
    public void SymlinkStorageDependsOnSizeDespiteSectorCharges(int length)
    {
        var image = Image();
        var owner = Record(image);
        Put(owner, 0, 0xa1ff);
        Put(owner, 4, (uint)length);
        Put(owner, 28, length == 60 ? 0u : 16u);
        var expected = new string('x', length);
        if (length < 60)
        {
            owner[40..100].Clear();
            owner.Slice(40, length).Fill((byte)'x');
        }
        else
        {
            image.AsSpan(25 * Block, length).Fill((byte)'x');
        }

        image[(24 * Block) + 7] = 7;
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        if (length == 0)
        {
            Assert.Throws<IOException>(() => fs.ReadLink("file"));
            return;
        }

        Assert.Equal(expected, fs.ReadLink("file"));
        Assert.Equal(Block + 1, fs.GetExtendedAttribute(fs.GetExtendedAttributeNamesNoFollow("file")[0]).Length);
    }

    [Fact]
    public void MaximumValueAndIndependentSiblingRemainIndividuallyReadable()
    {
        // Three groups. Leave the backup superblocks, descriptors, bitmaps and
        // four-block inode tables outside the three initialized extents.
        var image = Image();
        Array.Resize(ref image, 16500 * Block);
        var header = image.AsSpan(Block, Block);
        Put(header, 0, 48);
        Put(header, 4, 16500);
        Put(header, 96, 0x442);
        for (var group = 1; group <= 2; group++)
        {
            var descriptor = image.AsSpan((2 * Block) + (32 * group));
            var start = (uint)(group * 8192) + 1;
            Put(descriptor, 0, start + 2);
            Put(descriptor, 4, start + 3);
            Put(descriptor, 8, start + 4);
        }

        var target = Record(image, 14);
        Record(image, 13).CopyTo(target);
        Put(target, 4, Maximum);
        Put(target, 32, 0x280000);
        target[40..100].Clear();
        Put(target, 40, 0x3f30a);
        target[44] = 4;
        Extent(target[52..], 0, 32, 8161);
        Extent(target[64..], 8161, 8201, 8184);
        Extent(target[76..], 16345, 16393, 39);
        var seed = SuperBlockChecksumTest.ReferenceCrc32C(uint.MaxValue, header.Slice(104, 16));
        var crc = SuperBlockChecksumTest.ReferenceCrc32C(seed, new byte[Maximum]);
        Put(target, 8, crc);
        Reference(Body(image)[20..], (byte)'b', 14, Maximum, crc);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<NotSupportedException>(() => fs.GetExtendedAttributesNoFollow("alias"));
        var entries = fs.GetRawExtendedAttributeNamesNoFollow(["file"u8.ToArray()]);
        Assert.Equal(Maximum, fs.GetExtendedAttribute(entries[1]).Length);
        Assert.Equal(Block + 1, fs.GetExtendedAttribute(entries[0]).Length);

        static void Extent(Span<byte> leaf, uint first, uint physical, ushort length)
        {
            Put(leaf, 0, first);
            BinaryPrimitives.WriteUInt16LittleEndian(leaf[4..], length);
            Put(leaf, 8, physical);
        }
    }

    [Fact]
    public void BadLateBlockReferenceCannotHideBodyHit()
    {
        var image = Image();
        Put(Record(image), 104, 31);
        var block = image.AsSpan(31 * Block);
        Put(block, 0, 0xea020000);
        Put(block, 4, 1);
        Put(block, 8, 1);
        InodeAttributeTest.Entry(block[32..], 1, "c"u8, 0, 0);
        Reference(block[52..], (byte)'d', 17, 1, 0);
        using var raw = new TracedImage(image);
        using var fs = new ExtFileSystem(raw);
        Assert.Throws<IOException>(() => fs.GetExtendedAttributeNamesNoFollow("file"));
        Assert.Throws<IOException>(() => fs.GetExtendedAttributeNoFollow("file", 1, "c"u8.ToArray()));
        Assert.Equal(0, raw.PayloadReads);
        Assert.Equal(Block + 1, fs.GetExtendedAttributeNoFollow("file", 1, "b"u8.ToArray())?.Length);
    }
}