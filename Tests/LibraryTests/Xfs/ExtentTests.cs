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
