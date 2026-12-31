using DiscUtils.Btrfs;
using DiscUtils.Btrfs.Base;
using DiscUtils.Btrfs.Base.Items;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace LibraryTests.Btrfs;

public class ExtentTests
{
    private const int Block = 4096;

    // One SYSTEM chunk starting at logical 4096 and physical 8192.
    private static Context CreateContext(Stream raw)
    {
        var data = new byte[SuperBlock.Length];
        "_BHRfS_M"u8.CopyTo(data.AsSpan(64));
        data[160] = 97;
        data[0x32b + 8] = (byte)ItemType.ChunkItem;
        data[0x32b + 10] = 16;
        var chunk = data.AsSpan(0x32b + 17);
        chunk[1] = 64;
        chunk[44] = 1;
        chunk[57] = 32;
        var super = new SuperBlock();
        super.ReadFrom(data);
        return new Context(new BtrfsFileSystemOptions()) { SuperBlock = super, RawStream = raw };
    }

    private static ExtentData Parse(byte type, ulong offset, ulong size, byte compression = 0, bool hole = false,
        ulong decodedSize = 3 * Block)
    {
        var item = new byte[53];
        BinaryPrimitives.WriteUInt64LittleEndian(item.AsSpan(8), decodedSize);
        item[16] = compression;
        item[20] = type;
        if (!hole)
        {
            item[22] = 16;
        }

        item[30] = compression == 0 ? (byte)48 : (byte)16;

        BinaryPrimitives.WriteUInt64LittleEndian(item.AsSpan(37), offset);
        BinaryPrimitives.WriteUInt64LittleEndian(item.AsSpan(45), size);
        var extent = new ExtentData(new Key(256, ItemType.ExtentData, Block));
        extent.ReadFrom(item);
        return extent;
    }

    [Theory]
    [InlineData(1, 0, 3, 0)]
    [InlineData(1, 1, 1, 0)]
    [InlineData(2, 0, 3, 0)]
    [InlineData(2, 1, 1, 0)]
    [InlineData(1, 1, 1, 1)]
    [InlineData(1, 0, 1, 1)]
    [InlineData(1, 1, 2, 1)]
    [InlineData(1, 0, 2, 2)]
    [InlineData(1, 1, 2, 2)]
#if NET462_OR_GREATER || NETCOREAPP
    [InlineData(1, 0, 2, 3)]
    [InlineData(1, 1, 2, 3)]
#endif
    public async Task MapsOnlyTheFileSlice(byte type, int offset, int blocks, byte compression)
    {
        var disk = Enumerable.Range(0, 6 * Block).Select(static n => (byte)(63 + (n / Block))).ToArray();
        if (compression == 1)
        {
            // zlib.compress(b"A"*4096 + b"B"*4096 + b"C"*4096), padded to a sector.
            byte[] encoded = [120, 156, 237, 193, 1, 13, 0, 0, 12, 2, 160, 108, 254, 253, 59, 217,
                195, 1, 9, 0, 0, 0, 176, 238, 0, 0, 0, 128, 121, 15, 0, 0, 0, 204, 43, 170, 89, 96, 181];
            Array.Clear(disk, 2 * Block, Block);
            encoded.CopyTo(disk, 2 * Block);
        }
        else if (compression is 2 or 3)
        {
            // Three 4 KiB runs of A, B and C. Linux v6.12 fs/btrfs/lzo.c framing around
            // liblzo2 2.10 lzo1x_1_compress per sector, or zstd 1.5.7 --no-check on all three.
            var encoded = Convert.FromBase64String(compression == 2
                ? "lAAAACwAAAACQUFBQUEgAAAAAAAAAAAAAAAAAAAA2hAADEFBQUFBQUFBQUFBQUFBQREAACwAAAACQkJCQkIgAAAAAAAAAAAAAAAAAAAA2hAADEJCQkJCQkJCQkJCQkJCQhEAACwAAAACQ0NDQ0MgAAAAAAAAAAAAAAAAAAAA2hAADENDQ0NDQ0NDQ0NDQ0NDQxEAAA=="
                : "KLUv/WAAL4UAACBBQUJDAxQAL/wX/t/9YwE=");
            Array.Clear(disk, 2 * Block, Block);
            encoded.CopyTo(disk, 2 * Block);
        }

        using var raw = new MemoryStream(disk, writable: false);
        var context = CreateContext(raw);
        var extent = Parse(type, (ulong)offset * Block, (ulong)blocks * Block, compression,
            decodedSize: compression == 1 && offset == 0 ? 1UL << 40 : 3UL * Block);
        using var stream = extent.GetStream(context);
        var bytes = new byte[(blocks * Block) + 1];
        Assert.Equal(blocks * Block, stream.Length);
        Assert.Equal(bytes.Length - 1, await stream.ReadAsync(bytes, 0, bytes.Length));
        Assert.Equal(-1, stream.ReadByte());
        for (var i = 0; i < blocks; i++)
        {
            var value = type == 2 ? (byte)0 : (byte)(65 + offset + i);
            Assert.Equal(Enumerable.Repeat(value, Block), bytes.Skip(i * Block).Take(Block));
        }

        stream.Position = Block - 2;
        Assert.Equal(Math.Min(3, (blocks * Block) - Block + 2), stream.Read(bytes, 0, 3));
        if (blocks > 1 && compression != 0)
        {
            Assert.Equal(new byte[] { (byte)(65 + offset), (byte)(65 + offset), (byte)(66 + offset) }, bytes.Take(3));
        }

        var range = extent.GetExtent(context);
        Assert.Equal((compression == 0 ? 2 + offset : 2) * Block, range.Start);
        Assert.Equal(compression == 0 ? blocks * Block : Block, range.Length);
        Assert.True(raw.CanRead);
        if (type == 2)
        {
            Assert.Equal(0, raw.Position);
        }
    }

    [Fact]
    public void ReadsSingleInlineLzoSegment()
    {
        // liblzo2 2.10 lzo1x_1_compress on 512 A bytes with the two little-endian lengths.
        var encoded = Convert.FromBase64String("JgAAAB4AAAACQUFBQUEgAMwQAAxBQUFBQUFBQUFBQUFBQUERAAA=");
        var item = new byte[21 + encoded.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(item.AsSpan(8), 512);
        item[16] = 2;
        encoded.CopyTo(item, 21);
        var extent = new ExtentData(new Key(256, ItemType.ExtentData, 0));
        extent.ReadFrom(item);
        using var raw = new MemoryStream();
        using var stream = extent.GetStream(CreateContext(raw));
        var data = new byte[513];
        Assert.Equal(512, stream.Read(data, 0, data.Length));
        Assert.Equal(Enumerable.Repeat((byte)'A', 512), data.Take(512));
        Assert.Equal(-1, stream.ReadByte());
    }

    [Theory]
    [InlineData(3, 1)]
    [InlineData(Block + 1, 1)]
    [InlineData(8, 0)]
    [InlineData(9, 2)]
    public void RejectsInvalidLzoLengths(int total, int segment)
    {
        var disk = new byte[4 * Block];
        BinaryPrimitives.WriteInt32LittleEndian(disk.AsSpan(2 * Block), total);
        BinaryPrimitives.WriteInt32LittleEndian(disk.AsSpan((2 * Block) + 4), segment);
        using var raw = new MemoryStream(disk, writable: false);
        var context = CreateContext(raw);
        var extent = Parse(1, Block, Block, 2);
        Assert.Throws<IOException>(() => extent.GetStream(context));
        Assert.True(raw.CanRead);
        Assert.Equal(Block, extent.GetExtent(context).Length);
    }

    [Fact]
    public void HolesAndInvalidRanges()
    {
        using var raw = new MemoryStream(new byte[5 * Block], writable: false);
        var context = CreateContext(raw);
        var hole = Parse(1, 0, Block, hole: true);
        using var zeros = hole.GetStream(context);
        Assert.Equal(0, zeros.ReadByte());
        Assert.Equal(0, hole.GetExtent(context).Length);
        foreach (var item in new[] { Parse(1, 1, 3 * Block), Parse(2, ulong.MaxValue, 1),
            Parse(1, 0, 0), Parse(2, 0, Block, 1), Parse(1, 0, ulong.MaxValue) })
        {
            Assert.Throws<IOException>(() => item.GetExtent(context));
            Assert.Throws<IOException>(() => item.GetStream(context));
        }

        using var truncated = new MemoryStream(new byte[(5 * Block) - 1]);
        Assert.Throws<IOException>(() => Parse(1, 0, 3 * Block).GetStream(CreateContext(truncated)));
        Assert.Equal(0, raw.Position);
    }
}
