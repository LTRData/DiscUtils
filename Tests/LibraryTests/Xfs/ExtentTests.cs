using DiscUtils.Streams;
using DiscUtils.Xfs;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace LibraryTests.Xfs;

public class ExtentTests
{
    [Theory]
    [InlineData(0x40000021L, 1, 33)]
    [InlineData(0x240000021L, 9, 33)]
    [InlineData(0x200000027L, 8, 39)]
    [InlineData(0xFFFFFFFFL, 3, 0x3FFFFFFF)]
    [InlineData(0x100000000L, 4, 0)]
    public void PreservesHighInodeBits(long number, uint group, uint relative)
    {
        // xfs-1k-huge has ten groups of 2^29 blocks and two inodes per block.
        var header = new byte[512];
        BinaryPrimitives.WriteUInt32BigEndian(header, SuperBlock.XfsMagic);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(84), 1U << 29);
        header[91] = 10;
        header[123] = 1;
        header[124] = 29;
        var super = new SuperBlock();
        super.ReadFrom(header);
        var context = new Context { SuperBlock = super };
        var inode = new Inode((ulong)number, context);
        Assert.Equal(group, inode.AllocationGroup);
        Assert.Equal(relative, inode.RelativeInodeNumber);
        Assert.Equal(relative / 2, inode.AgBlock);
        Assert.Equal(relative % 2, inode.BlockOffset);
    }

    [Fact]
    public void ChecksGroupBeforeNarrowingTheInodeNumber()
    {
        var header = new byte[512];
        BinaryPrimitives.WriteUInt32BigEndian(header, SuperBlock.XfsMagic);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(84), 1U << 31);
        header[91] = 2;
        header[123] = 1;
        header[124] = 31;
        var super = new SuperBlock();
        super.ReadFrom(header);
        var context = new Context { SuperBlock = super };
        var inode = new Inode(0x1FFFFFFFFUL, context);
        Assert.Equal(1U, inode.AllocationGroup);
        Assert.Equal(uint.MaxValue, inode.RelativeInodeNumber);
        Assert.Equal(0x7FFFFFFFU, inode.AgBlock);
        Assert.Equal(1U, inode.BlockOffset);
        Assert.Throws<IOException>(() => new Inode(0x200000000UL, context));

        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(84), 0x7FFFFFFFU);
        super.ReadFrom(header);
        Assert.Throws<IOException>(() => new Inode(0x1FFFFFFFFUL, context));

        header[124] = 32;
        super.ReadFrom(header);
        Assert.Throws<IOException>(() => new Inode(1UL, context));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RealtimeDataAndMappingsRequireAnotherDevice(bool tree)
    {
        var header = new byte[512];
        BinaryPrimitives.WriteUInt32BigEndian(header, SuperBlock.XfsMagic);
        header[6] = 2;
        header[15] = 8;
        header[23] = 8; // This volume has both data and realtime blocks.
        header[87] = 8;
        header[91] = 1;
        header[120] = 9;
        header[124] = 3;
        var super = new SuperBlock();
        super.ReadFrom(header);
        using var raw = new MemoryStream(Enumerable.Repeat((byte)0xcc, 4096).ToArray(), writable: false);
        var context = new Context { RawStream = raw, SuperBlock = super };
        var bytes = new byte[256];
        bytes[2] = 0x80;
        bytes[4] = 2;
        bytes[5] = (byte)(tree ? InodeFormat.Btree : InodeFormat.Extents);
        bytes[0x3E] = 2;
        bytes[0x4F] = 1;
        bytes[0x5B] = 1;
        WriteRecord(bytes.AsSpan(100), 0, 3, 1);
        var inode = new Inode();
        inode.ReadFrom(bytes);
        var realtime = new DiscUtils.Xfs.File(context, inode);
        Assert.Equal(512L, realtime.FileLength);
        Assert.Throws<NotSupportedException>(() => realtime.FileContent);
        Assert.Throws<NotSupportedException>(() => realtime.EnumerateAllocationExtents().ToArray());
        Assert.Equal(0L, raw.Position);

        bytes[5] = (byte)InodeFormat.Extents;
        bytes[0x5B] = 0;
        inode.ReadFrom(bytes);
        var ordinary = new DiscUtils.Xfs.File(context, inode);
        var allocation = Assert.Single(ordinary.EnumerateAllocationExtents());
        Assert.Equal(1536L, allocation.Start);
        Assert.Equal(512L, allocation.Length);
        using var stream = new BufferStream(ordinary.FileContent, FileAccess.Read);
        Assert.Equal(0xcc, stream.ReadByte());
        Assert.Throws<NotSupportedException>(() => realtime.FileContent);
        Assert.Equal(0xcc, stream.ReadByte());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LargeExtentOffsetsStayInBlocksUntilInsideEof(bool featureEnabled)
    {
        var header = new byte[512];
        BinaryPrimitives.WriteUInt32BigEndian(header, SuperBlock.XfsMagic);
        header[6] = 16;
        header[15] = 8;
        header[87] = 8;
        header[91] = 1;
        header[101] = 5;
        header[120] = 12;
        header[124] = 3;
        header[0xDB] = featureEnabled ? (byte)0x21 : (byte)1;
        var super = new SuperBlock();
        super.ReadFrom(header);
        using var raw = new MemoryStream(Enumerable.Repeat((byte)0xcc, 32768).ToArray(), writable: false);
        var context = new Context { RawStream = raw, SuperBlock = super };
        var bytes = new byte[512];
        bytes[4] = 3;
        bytes[5] = (byte)InodeFormat.Extents;
        bytes[0x1F] = 1;
        bytes[0x7F] = 0x10;
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(0x38), 8192);
        WriteRecord(bytes.AsSpan(0xB0), 0, 3, 2);
        // XFS-BMAP-082: converting this 54-bit block offset to bytes would wrap to -4096.
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(0xB0), featureEnabled ? ((1UL << 54) - 1) << 9 : 0);
        var inode = new Inode();
        inode.ReadFrom(bytes);
        if (!featureEnabled)
        {
            Assert.Throws<IOException>(() => inode.GetContentBuffer(context));
            Assert.Throws<IOException>(() => inode.EnumerateAllocationExtents(context).ToArray());
            return;
        }

        using var stream = new BufferStream(inode.GetContentBuffer(context), FileAccess.Read);
        var data = Enumerable.Repeat((byte)1, 8192).ToArray();
        Assert.Equal(data.Length, stream.Read(data, 0, data.Length));
        Assert.Equal(new byte[data.Length], data);
        Assert.Equal(0L, raw.Position);
        var allocation = Assert.Single(inode.EnumerateAllocationExtents(context));
        Assert.Equal(12288L, allocation.Start);
        Assert.Equal(8192L, allocation.Length);
    }

    [Theory]
    [InlineData(0, 4)]
    [InlineData(1, 2)]
    [InlineData(1, 0)]
    public void LargeExtentCountsSeparateDataAndAttributes(byte dataCount, byte attributeCount)
    {
        var bytes = new byte[512];
        bytes[4] = 3;
        bytes[5] = (byte)InodeFormat.Extents;
        bytes[0x1F] = dataCount;
        bytes[0x4F] = attributeCount;
        bytes[0x52] = 2;
        bytes[0x7F] = 0x18; // NREXT64 and BIGTIME
        if (dataCount != 0)
        {
            WriteRecord(bytes.AsSpan(0xB0), 0, 31, 1);
        }

        var inode = new Inode();
        inode.ReadFrom(bytes);
        Assert.Equal((ulong)dataCount, inode.Extents);
        Assert.Equal((uint)attributeCount, inode.AttributeExtents);
        var extents = inode.GetExtents();
        Assert.Equal((int)dataCount, extents.Length);
        if (dataCount != 0)
        {
            Assert.Equal(31UL, Assert.Single(extents).StartBlock);
        }
    }

    [Fact]
    public void LargeExtentCountsAreCheckedBeforeNarrowing()
    {
        var bytes = new byte[512];
        bytes[4] = 3;
        bytes[5] = (byte)InodeFormat.Extents;
        bytes[0x7F] = 0x10;
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(0x18), 0x100000001UL);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0x4C), 0x10002U);
        var inode = new Inode();
        inode.ReadFrom(bytes);
        Assert.Equal(0x100000001UL, inode.Extents);
        Assert.Equal(0x10002U, inode.AttributeExtents);
        Assert.Throws<IOException>(() => inode.GetExtents());
    }

    [Theory]
    [InlineData(2, 0x10)]
    [InlineData(3, 0x08)]
    public void LegacyCountsRequireNoLargeExtentFlag(byte version, byte flags)
    {
        var bytes = new byte[512];
        bytes[4] = version;
        bytes[0x4F] = 1;
        bytes[0x51] = 2;
        bytes[0x7F] = flags;
        var inode = new Inode();
        inode.ReadFrom(bytes);
        Assert.Equal(1UL, inode.Extents);
        Assert.Equal(2U, inode.AttributeExtents);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(64)]
    [InlineData(128)]
    [InlineData(192)]
    public void StateIsIndependentOfFileOffset(byte high)
    {
        var record = new byte[16];
        record[0] = high;
        record[7] = 1;
        record[13] = 0x40;
        record[15] = 3;
        var extent = new Extent();
        extent.ReadFrom(record);
        Assert.Equal(high >= 128 ? ExtentFlag.Unwritten : ExtentFlag.Normal, extent.Flag);
        Assert.Equal((high & 64) == 0 ? 0UL : 1UL << 53, extent.StartOffset);
        Assert.Equal((1UL << 43) + 2, extent.StartBlock);
        Assert.Equal(3U, extent.BlockCount);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    [InlineData(false, 3)]
    public async Task MapsAllocatedBlocksAndMasksUnwrittenData(bool tree, int count)
    {
        const int block = 512;
        var header = new byte[block];
        BinaryPrimitives.WriteUInt32BigEndian(header, SuperBlock.XfsMagic);
        header[6] = 2;
        header[15] = 12;
        header[87] = 6;
        header[91] = 2;
        header[120] = 9;
        header[124] = 3;
        var super = new SuperBlock();
        super.ReadFrom(header);
        var disk = Enumerable.Repeat((byte)0xcc, 12 * block).ToArray();
        disk[2 * block] = 11;
        disk[9 * block] = 22;
        using var raw = new MemoryStream(disk, writable: false);
        var context = new Context { RawStream = raw, SuperBlock = super };
        var bytes = new byte[256];
        bytes[5] = (byte)(tree ? InodeFormat.Btree : InodeFormat.Extents);
        bytes[62] = 8;
        bytes[63] = 1;
        bytes[79] = 3;
        var records = new byte[48];
        // Written block, hole, unwritten block in AG 1, hole, written block.
        WriteRecord(records, 0, 2, 1);
        WriteRecord(records.AsSpan(16), 2, 12, count);
        records[16] = 128;
        WriteRecord(records.AsSpan(32), 4, 11, 1);
        if (tree)
        {
            bytes[101] = 1;
            bytes[103] = 1;
            bytes[183] = 1;
            Array.Clear(disk, block, block);
            BinaryPrimitives.WriteUInt32BigEndian(disk.AsSpan(block), BTreeExtentHeader.BtreeMagic);
            disk[block + 7] = 3;
            records.CopyTo(disk, block + 24);
        }
        else
        {
            records.CopyTo(bytes, 100);
        }

        var inode = new Inode(0, 0);
        inode.ReadFrom(bytes);
        if (count != 1)
        {
            Assert.Throws<IOException>(() => inode.GetContentBuffer(context));
            Assert.Throws<IOException>(() => inode.EnumerateAllocationExtents(context).ToArray());
            return;
        }

        using var stream = new BufferStream(inode.GetContentBuffer(context), FileAccess.Read);
        var expected = new byte[(4 * block) + 1];
        Array.Copy(disk, 2 * block, expected, 0, block);
        expected[4 * block] = 22;
        var data = new byte[expected.Length + 1];
        Assert.Equal(expected.Length, stream.Read(data, 0, data.Length));
        Assert.Equal(expected, data.Take(expected.Length));
        Assert.Equal(0, stream.Read(data, 0, 1));
        foreach (var start in new[] { 511, 512, 1023, 1024, 1535, 1536, 2047, 2048 })
        {
            stream.Position = start;
            var read = await stream.ReadAsync(data, 0, 3);
            Assert.Equal(expected.Skip(start).Take(3), data.Take(read));
            Assert.Equal(start + read, stream.Position);
            stream.Position = start;
            Assert.Equal(read, stream.Read(data.AsSpan(0, 3)));
        }

        Assert.Equal(new long[] { 1024, 5120, 4608 },
            inode.EnumerateAllocationExtents(context).Select(static e => e.Start));
        Assert.True(raw.CanRead);
    }

    private static void WriteRecord(Span<byte> record, int logical, int physical, int count)
    {
        BinaryPrimitives.WriteInt64BigEndian(record, (long)logical << 9);
        BinaryPrimitives.WriteInt64BigEndian(record[8..], ((long)physical << 21) + count);
    }
}
