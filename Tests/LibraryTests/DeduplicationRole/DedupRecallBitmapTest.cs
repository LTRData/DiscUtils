using System;
using System.Linq;
using DiscUtils.DeduplicationRole;
using DiscUtils.DeduplicationRole.Reparse;
using DiscUtils.Internal;
using DiscUtils.Streams;
using Xunit;

namespace LibraryTests.DeduplicationRole;

/// <summary>
/// The RbRp block, built as on the Server 2025 NTFS lab image <c>w2025-dedup</c>: eight properties, 1, 12, 0, 0, a number, a GUID, the bitmap with
/// its CRC-32, an empty slot. <c>d\b.bin</c> there has a 4096-byte bitmap blob with bit 2 set after a 4 KiB write at 8192; the files never written to
/// have no bitmap (a 124-byte block).
/// </summary>
public class DedupRecallBitmapTest
{
    private const int Block4K = 4096;

    [Fact]
    public void ABlockWithoutABitmapRecallsNothing()
    {
        var block = Block(12, null);
        var bitmap = new DedupRecallBitmap(block);

        Assert.Equal(124, block.Length);
        Assert.Equal(12u, bitmap.BlockShift);
        Assert.Equal(Block4K, bitmap.BlockSize);
        Assert.Empty(bitmap.Recalled(1 << 20));
    }

    [Fact]
    public void ASetBitMarksItsBlockAsRecalled()
    {
        var bits = new byte[4096 - 4];
        bits[0] = 0b0000_0100; // block 2: bytes 8192..12287, as d\b.bin

        var bitmap = new DedupRecallBitmap(Block(12, bits));

        Assert.Equal(new[] { new StreamExtent(8192, 4096) }, bitmap.Recalled(1 << 20).ToArray());
    }

    [Fact]
    public void AdjacentRecalledBlocksFormOneRangeAndTheFileLengthEndsTheLast()
    {
        byte[] bits = [0b1000_0110, 0b0000_0001]; // blocks 1, 2, 7, 8

        var bitmap = new DedupRecallBitmap(Block(12, bits));

        Assert.Equal(new[] { new StreamExtent(1 * Block4K, 2 * Block4K), new StreamExtent(7 * Block4K, 2 * Block4K) }, bitmap.Recalled(16 * Block4K).ToArray());
        Assert.Equal(new[] { new StreamExtent(1 * Block4K, 2 * Block4K), new StreamExtent(7 * Block4K, Block4K + 100) }, bitmap.Recalled(8 * Block4K + 100).ToArray());
        Assert.Equal(new[] { new StreamExtent(1 * Block4K, 2 * Block4K) }, bitmap.Recalled(7 * Block4K).ToArray());
    }

    [Fact]
    public void ABitmapFailingItsCrcIsRefused()
    {
        var block = Block(12, [0x01, 0x00]);
        block[block.Length - 5] ^= 0x80; // a bitmap byte, after the bitmap's CRC-32 was computed

        Assert.Throws<DedupFormatException>(() => new DedupRecallBitmap(Reseal(block)));
    }

    [Theory]
    [InlineData(0u)] // the volume's default (needs the cluster size)
    [InlineData(21u)] // above the filter's bound of 20
    public void ABlockSizeTheReaderCannotUseIsRefused(uint shift)
    {
        Assert.Throws<NotSupportedException>(() => new DedupRecallBitmap(Block(shift, null)));
    }

    [Fact]
    public void BitmapPagesOnDiskAnotherVersionAndTheLegacyFormAreRefused()
    {
        Assert.Contains("depth 1", Assert.Throws<NotSupportedException>(() => new DedupRecallBitmap(Block(12, null, depth: 1))).Message, StringComparison.Ordinal);
        Assert.Contains("version 2", Assert.Throws<NotSupportedException>(() => new DedupRecallBitmap(Block(12, null, version: 2))).Message, StringComparison.Ordinal);
        Assert.Contains("legacy", Assert.Throws<NotSupportedException>(() => new DedupRecallBitmap(Block(12, null, legacyUnit: 1))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AZeroLegacyUnitIsTheCurrentForm()
    {
        Assert.Equal(Block4K, new DedupRecallBitmap(Block(12, null, legacyUnit: 0)).BlockSize);
    }

    /// <summary>An RbRp block; <paramref name="bits" /> null leaves the bitmap property empty, otherwise it is followed by its CRC-32.</summary>
    private static byte[] Block(uint shift, byte[]? bits, uint depth = 0, uint version = 1, uint? legacyUnit = null)
    {
        const int values = 0x10 + 8 * 8;
        byte[] bitmap = bits is null ? [] : bits.Concat(UInt32(Crc32LittleEndian.Compute(Crc32Algorithm.Common, bits))).ToArray();
        var block = new byte[values + 4 + 4 + 4 + 8 + 8 + 16 + bitmap.Length + (legacyUnit is null ? 0 : 4)];
        EndianUtilities.WriteBytesLittleEndian(0x70526252u, block, 0); // "RbRp"
        EndianUtilities.WriteBytesLittleEndian((uint)block.Length, block, 8);
        EndianUtilities.WriteBytesLittleEndian((ushort)8, block, 0xE);

        var offset = values;
        Property(0, 10, UInt32(version));
        Property(1, 9, UInt32(shift));
        Property(2, 9, UInt32(depth));
        Property(3, 6, new byte[8]);
        Property(4, 6, [2, 0, 0, 0, 0, 0, 0, 0]);
        Property(5, 12, Guid.NewGuid().ToByteArray());
        Property(6, 13, bitmap);
        if (legacyUnit is { } unit)
        {
            Property(7, 9, UInt32(unit));
        }

        return Reseal(block);

        void Property(int index, ushort type, byte[] value)
        {
            var entry = 0x10 + index * 8;
            EndianUtilities.WriteBytesLittleEndian(value.Length == 0 ? (ushort)0 : type, block, entry);
            EndianUtilities.WriteBytesLittleEndian((ushort)value.Length, block, entry + 2);
            EndianUtilities.WriteBytesLittleEndian(value.Length == 0 ? 0u : (uint)offset, block, entry + 4);
            value.CopyTo(block, offset);
            offset += value.Length;
        }
    }

    private static byte[] UInt32(uint value)
    {
        var bytes = new byte[4];
        EndianUtilities.WriteBytesLittleEndian(value, bytes, 0);
        return bytes;
    }

    private static byte[] Reseal(byte[] block)
    {
        EndianUtilities.WriteBytesLittleEndian(Crc32LittleEndian.Compute(Crc32Algorithm.Common, block.AsSpan(8)), block, 4);
        return block;
    }
}
