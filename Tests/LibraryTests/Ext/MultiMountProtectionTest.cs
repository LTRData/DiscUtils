using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.Ext;

namespace LibraryTests.Ext;

public class MultiMountProtectionTest
{
    private const int Block = 1024;
    private const uint Clean = 0xff4d4d50;
    private const uint Magic = 0x004d4d50;
    private const int Address = 31;

    private static void Enable(byte[] image, ulong location, ushort update = 5)
    {
        var sb = image.AsSpan(Block, Block);
        sb[97] |= 1;
        BinaryPrimitives.WriteUInt16LittleEndian(sb[358..], update);
        BinaryPrimitives.WriteUInt64LittleEndian(sb[360..], location);
        if ((sb[101] & 4) != 0)
        {
            SuperBlockChecksumTest.UpdateChecksum(sb);
        }
    }

    private static byte[] Image(bool checksum = false, bool explicitSeed = false, uint seed = 0)
    {
        var image = InodeChecksumTest.CreateImage(256, 32, explicitSeed, seed, checksum);
        Enable(image, Address);
        var record = image.AsSpan(Address * Block);
        BinaryPrimitives.WriteUInt32LittleEndian(record, Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(record[4..], Clean);
        BinaryPrimitives.WriteUInt64LittleEndian(record[8..], ulong.MaxValue);
        record.Slice(16, 96).Fill(0xff);
        BinaryPrimitives.WriteUInt16LittleEndian(record[112..], 600);
        record[114] = 0x7f;
        record[1019] = 0x55;
        var effective = explicitSeed ? seed : SuperBlockChecksumTest.ReferenceCrc32C(uint.MaxValue, image.AsSpan(Block + 104, 16));
        var crc = checksum ? SuperBlockChecksumTest.ReferenceCrc32C(effective, record[..1020]) : uint.MaxValue;
        BinaryPrimitives.WriteUInt32LittleEndian(record[1020..], crc);
        return image;
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    [InlineData(0xe24d4d4eu)]
    [InlineData(0xe24d4d4fu)]
    [InlineData(0xe24d4d50u)]
    [InlineData(0xe24d4d51u)]
    [InlineData(Clean)]
    [InlineData(uint.MaxValue)]
    public async Task PassiveOpenDoesNotReadOrWriteTheRecord(uint sequence)
    {
        var image = Image();
        image[Block + 96] |= 4; // Recovery pending independently of MMP.
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan((Address * Block) + 4), sequence);
        var original = (byte[])image.Clone();
        using var raw = new GuardedImage(image);
        using (var fs = new ExtFileSystem(raw))
        {
            Assert.False(fs.CanWrite);
            Assert.Equal(3, fs.GetFileSystemEntries("", "*", SearchOption.AllDirectories).Count());
            Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("file"));
            using var file = fs.OpenRawFile(["alias"u8.ToArray()]);
            Assert.Single(file.Extents);
            var data = new byte[2];
            Assert.Equal(1, await file.ReadAsync(data, 0, data.Length));
            Assert.Equal(0x11, data[0]);
        }

        DiscUtils.Ext.Formats.Register();
        var factory = FileSystemManager.DetectFileSystems(raw).Single(info => info.Name == "ext");
        using (var detected = factory.Open(raw))
        {
            Assert.True(detected.FileExists("other"));
        }

        Assert.Equal(0, raw.RecordBytes);
        Assert.Equal(original, image);
    }

    [Theory]
    [InlineData(0u, 0, 1, "Ordinary")]
    [InlineData(1u, 3, 5, "Ordinary")]
    [InlineData(0xe24d4d4eu, 5, 6, "Ordinary")]
    [InlineData(0xe24d4d4fu, 300, 600, "Ordinary")]
    [InlineData(0xe24d4d50u, 301, 300, "FileSystemCheck")]
    [InlineData(0xe24d4d51u, 1, 0, "Unknown")]
    [InlineData(Clean - 1, 5, 5, "Unknown")]
    [InlineData(Clean, 5, 5, "Clean")]
    [InlineData(Clean + 1, 5, 5, "Unknown")]
    [InlineData(uint.MaxValue, 65535, 65535, "Unknown")]
    public void SnapshotPreservesStoredValues(uint sequence, int update, int check, string kind)
    {
        var image = Image();
        Enable(image, Address, (ushort)update);
        var record = image.AsSpan(Address * Block);
        BinaryPrimitives.WriteUInt32LittleEndian(record[4..], sequence);
        BinaryPrimitives.WriteUInt16LittleEndian(record[112..], (ushort)check);
        using var raw = new MemoryStream(image, writable: false);
        var fs = new ExtFileSystem(raw);
        var snapshot = Assert.IsType<ExtMultiMountProtectionInfo>(fs.GetMultiMountProtectionInfo());
        fs.Dispose();
        Assert.Throws<ObjectDisposedException>(() => fs.GetMultiMountProtectionInfo());
        Assert.Equal(Address, snapshot.BlockNumber);
        Assert.Equal(sequence, snapshot.Sequence);
        Assert.Equal(kind, snapshot.SequenceKind.ToString());
        Assert.Equal(ulong.MaxValue, snapshot.LastUpdateSeconds);
        Assert.Equal(update, snapshot.UpdateIntervalSeconds);
        Assert.Equal(check, snapshot.CheckIntervalSeconds);
        Assert.False(snapshot.ChecksumVerified);
    }

    [Theory]
    [InlineData(false, 0u, 114)]
    [InlineData(true, 0u, 1019)]
    [InlineData(true, 0x12345678u, 1020)]
    [InlineData(true, uint.MaxValue, 4)]
    public void ChecksumCoversOnlyTheStoredPrefix(bool explicitSeed, uint seed, int offset)
    {
        var image = Image(true, explicitSeed, seed);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var info = Assert.IsType<ExtMultiMountProtectionInfo>(fs.GetMultiMountProtectionInfo());
        Assert.True(info.ChecksumVerified);
        image[(Address * Block) + offset] ^= 1;
        Assert.Contains("MMP checksum", Assert.Throws<IOException>(() => fs.GetMultiMountProtectionInfo()).Message);
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("alias"));
        image[(Address * Block) + offset] ^= 1;
        Assert.Equal(Clean, fs.GetMultiMountProtectionInfo()?.Sequence);
        Assert.Equal(Clean, info.Sequence);
    }

    [Fact]
    public void FaultsAndBadMagicDoNotPoisonLaterReads()
    {
        var image = Image();
        image[Address * Block] = 0;
        using var raw = new GuardedImage(image);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("alias"));
        Assert.Equal("Injected MMP failure", Assert.Throws<IOException>(() => fs.GetMultiMountProtectionInfo()).Message);
        raw.Limit = 17;
        Assert.Throws<EndOfStreamException>(() => fs.GetMultiMountProtectionInfo());
        raw.Limit = Block;
        Assert.Contains("MMP magic", Assert.Throws<IOException>(() => fs.GetMultiMountProtectionInfo()).Message);
        Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("file"));
        image[Address * Block] = 0x50;
        Assert.Equal(Clean, fs.GetMultiMountProtectionInfo()?.Sequence);
        Assert.Equal(17 + (2 * Block), raw.RecordBytes);
    }

    // A writable stream that rejects MMP access until explicitly enabled, then
    // returns short fragments and optionally EOF in the middle of the record.
    private sealed class GuardedImage(byte[] image) : MemoryStream(image, writable: true)
    {
        public int RecordBytes { get; private set; }

        public int Limit { get; set; } = -1;

        public override int Read(byte[] buffer, int offset, int count)
        {
            var relative = Position - (Address * Block);
            if ((relative < Block) && (relative + count > 0))
            {
                if (Limit < 0)
                {
                    throw new IOException("Injected MMP failure");
                }

                Assert.InRange(relative, 0, Block - 1);
                Assert.True(relative + count <= Block);
                count = Math.Min(73, Math.Min(count, Limit - (int)relative));
                RecordBytes += count;
            }

            return base.Read(buffer, offset, count);
        }

#if NETCOREAPP
        public override int Read(Span<byte> buffer)
        {
            var bytes = new byte[buffer.Length];
            var count = Read(bytes, 0, bytes.Length);
            bytes.AsSpan(0, count).CopyTo(buffer);
            return count;
        }
#endif
    }

    [Theory]
    [InlineData(0ul)]
    [InlineData(1ul)]
    [InlineData(2ul)] // Primary descriptor
    [InlineData(3ul)] // Block bitmap
    [InlineData(4ul)] // Inode table
    [InlineData(20ul)] // Inode bitmap
    [InlineData(32ul)]
    [InlineData(33ul)]
    [InlineData(0x10000001ful)]
    [InlineData(ulong.MaxValue)]
    public void BadLocationsAreRejectedOnlyOnInspection(ulong address)
    {
        var image = Image();
        Enable(image, address);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var start = raw.Position;
        Assert.Contains("MMP block location", Assert.Throws<IOException>(() => fs.GetMultiMountProtectionInfo()).Message);
        Assert.Equal(start, raw.Position);
        Assert.True(fs.FileExists("file"));
    }

    [Fact]
    public void AbsentFeatureIgnoresStaleLocation()
    {
        var image = Image();
        image[Block + 97] &= 0xfe;
        using var raw = new GuardedImage(image);
        using var fs = new ExtFileSystem(raw);
        var position = raw.Position;
        Assert.Null(fs.GetMultiMountProtectionInfo());
        Assert.Equal(position, raw.Position);
        Assert.False(fs.IsBlockAllocated(Address));
    }

    [Theory]
    [InlineData(0x10000u, "Encrypt")]
    [InlineData(0x80000000u, "2147483648")]
    [InlineData(0x20u, "32")]
    public void UnsupportedMaskStillPrecedesMetadata(uint bit, string expected)
    {
        var image = Image();
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(Block + 96), bit | 0x102u);
        using var raw = new GuardedImage(image);
        Assert.Equal($"Incompatible ext features present: {expected}", Assert.Throws<IOException>(() => new ExtFileSystem(raw)).Message);
        Assert.Equal(2 * Block, raw.Position);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecordAndBitmapChecksAreIndependent(bool corruptBitmap)
    {
        var image = AllocationBitmapTest.Image(64, 0x400, true, 0);
        Enable(image, Address);
        Image(true, true).AsSpan(Address * Block).CopyTo(image.AsSpan(Address * Block));
        if (corruptBitmap)
        {
            image[6 * Block] ^= 1;
        }

        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.GetMultiMountProtectionInfo()?.ChecksumVerified);
        var error = Assert.Throws<IOException>(() => fs.IsBlockAllocated(Address));
        Assert.Contains(corruptBitmap ? "bitmap checksum" : "bitmap allocation", error.Message);
        Assert.True(fs.IsInodeAllocated(11));
        Assert.Equal(Clean, fs.GetMultiMountProtectionInfo()?.Sequence);
        if (!corruptBitmap)
        {
            Assert.True(fs.IsBlockAllocated(20));
            Assert.False(fs.IsBlockAllocated(Address - 1));
        }
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(7u)]
    public void UninitializedBigallocReservesOnlyTheContainingUnit(uint overhead)
    {
        var image = AllocationBitmapTest.Image(64, 0x10, false, 0, uninitializedGroup: 1, bigalloc: true);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(Block + 0x248), overhead);
        long capacity;
        using (var baseline = new MemoryStream(image, writable: false))
        using (var fs = new ExtFileSystem(baseline))
        {
            capacity = fs.Size;
            Assert.False(fs.IsBlockAllocated(155));
        }

        Enable(image, 153);
        Image().AsSpan(Address * Block).CopyTo(image.AsSpan(153 * Block));
        using var raw = new MemoryStream(image, writable: false);
        using var current = new ExtFileSystem(raw);
        Assert.Equal(capacity, current.Size);
        Assert.False(current.IsBlockAllocated(151));
        Assert.True(current.IsBlockAllocated(152));
        Assert.True(current.IsBlockAllocated(155));
        Assert.False(current.IsBlockAllocated(156));
        Assert.False(current.GetMultiMountProtectionInfo()?.ChecksumVerified);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AllocationUnitReservationsSurviveRepeatedQueries(bool mappedRoot, bool lazy)
    {
        foreach (var address in new[] { 152, 153, 155, 156 })
        {
            var image = AllocationBitmapTest.Image(64, 0x10, false, 0, lazy ? 1 : -1, bigalloc: true);
            if (mappedRoot)
            {
                // A direct claim on the root builds the reservation index at mount.
                BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan((8 * Block) + 128 + 40), 20);
            }

            Enable(image, (ulong)address);
            using var raw = new MemoryStream(image, writable: false);
            using var fs = new ExtFileSystem(raw);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var position = raw.Position;
                Assert.False(fs.IsBlockAllocated(151));
                if (lazy)
                {
                    Assert.Equal(address < 156, fs.IsBlockAllocated(152));
                    Assert.True(fs.IsBlockAllocated(address));
                    Assert.True(fs.IsBlockAllocated(147)); // Another group's table.
                    Assert.Equal(position, raw.Position);
                }
                else
                {
                    Assert.Contains("bitmap allocation", Assert.Throws<IOException>(() => fs.IsBlockAllocated(address)).Message);
                    Assert.False(fs.IsBlockAllocated(address < 156 ? 156 : 152));
                }

                Assert.False(fs.IsBlockAllocated(261)); // Clipped final unit.
            }
        }
    }

    [Theory]
    [InlineData(1ul)] // Physical primary superblock with first_data_block zero.
    [InlineData(2ul)]
    [InlineData(3ul)] // Reserved descriptor block.
    [InlineData(128ul)] // Backup superblock.
    [InlineData(129ul)] // Backup descriptors.
    [InlineData(130ul)]
    [InlineData(144ul)] // Flex bitmap owned by the next group.
    [InlineData(146ul)]
    public void StaticGroupMetadataCannotBeInspectedAsMmp(ulong location)
    {
        var image = AllocationBitmapTest.Image(64, 0x10, false, 0, bigalloc: true);
        Enable(image, location);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var before = raw.Position;
        Assert.Contains("MMP block location", Assert.Throws<IOException>(() => fs.GetMultiMountProtectionInfo()).Message);
        Assert.Equal(before, raw.Position);
    }

    [Theory]
    [InlineData(144ul, true)]
    [InlineData(145ul, true)]
    [InlineData(148ul, false)]
    public void FlexBitmapLocationsConflictOnlyAtThePhysicalBlock(ulong location, bool conflict)
    {
        var image = AllocationBitmapTest.Image(64, 0x10, false, 0, bigalloc: true);
        Enable(image, location);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        if (conflict)
        {
            var error = location == 144
                ? Assert.Throws<IOException>(() => fs.IsBlockAllocated(256))
                : Assert.Throws<IOException>(() => fs.IsInodeAllocated(33));
            Assert.Contains("bitmap location", error.Message);
        }
        else
        {
            Assert.True(fs.IsBlockAllocated(256));
            Assert.True(fs.IsInodeAllocated(33));
        }
    }

    [Theory]
    [InlineData(27ul)]
    [InlineData(28ul)]
    [InlineData(29ul)]
    public void AttributeStorageRespectsDeclaredLocationEvenWithBadMagic(ulong location)
    {
        var image = AttributeValueInodeTest.Image();
        Enable(image, location);
        using (var raw = new MemoryStream(image, writable: false))
        using (var fs = new ExtFileSystem(raw))
        {
            Assert.Equal(2, fs.GetExtendedAttributeNamesNoFollow("file").Count);
            Assert.Contains("MMP magic", Assert.Throws<IOException>(() => fs.GetMultiMountProtectionInfo()).Message);
            if (location == 29)
            {
                Assert.Equal(Block + 1, fs.GetExtendedAttributeNoFollow("alias", 1, "a"u8.ToArray())?.Length);
            }
            else
            {
                Assert.Contains("reserved block", Assert.Throws<IOException>(() =>
                    fs.GetExtendedAttributeNoFollow("alias", 1, "a"u8.ToArray())).Message);
            }

            Assert.Equal(new byte[] { 0x11 }, fs.ReadAllBytes("file"));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan((4 * Block) + (10 * 256) + 104), (uint)location);
        using var reopened = new MemoryStream(image, writable: false);
        using var again = new ExtFileSystem(reopened);
        Assert.Contains("Reserved ext attribute block", Assert.Throws<IOException>(() => again.GetUnixFileInfo("file")).Message);
        Assert.Equal(new byte[] { 0x22 }, again.ReadAllBytes("other"));
    }

    [Theory]
    [InlineData(4, 32769, 131072, 1L << 32)]
    [InlineData(6, 1, 512, 2L)]
    [InlineData(2, 1, 512, 511L)]
    public void ReadsExactlyOneKilobyteAtFullWidthAddress(int log, int groups, int perGroup, long address)
    {
        var size = 1024 << log;
        var blocks = (long)groups * perGroup;
        var header = SpaceAccountingTests.Header(log, blocks, perGroup, size / 128);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(96), 0x180);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(360), (ulong)address);
        header[100] = 1;
        header[254] = 64;
        var descriptors = new byte[groups * 64];
        for (var i = 0; i < groups; i++)
        {
            var table = ((long)i * perGroup) + 140;
            BinaryPrimitives.WriteUInt32LittleEndian(descriptors.AsSpan((i * 64) + 8), (uint)table);
            BinaryPrimitives.WriteUInt32LittleEndian(descriptors.AsSpan((i * 64) + 40), (uint)(table >> 32));
        }

        using var raw = SpaceAccountingTests.CreateImage(header, descriptors, size, blocks);
        raw.Position = address * size;
        raw.Write(Image(), Address * Block, Block);
        raw.WriteByte(0xab);
        using var fs = new ExtFileSystem(raw);
        Assert.Equal(address, fs.GetMultiMountProtectionInfo()?.BlockNumber);
        Assert.Equal((address * size) + Block, raw.Position);
    }
}