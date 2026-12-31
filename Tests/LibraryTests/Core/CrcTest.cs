using System;
using System.Text;
using DiscUtils.Internal;

namespace LibraryTests.Core;

/// <summary>Known answers ("123456789" check values from the CRC catalogue) for the CRC-32 and CRC-64 classes in DiscUtils.Core.</summary>
public class CrcTest
{
    private static readonly byte[] Check = Encoding.ASCII.GetBytes("123456789");

    [Theory]
    [InlineData(0, 0xbb3d)]
    [InlineData(0xffff, 0x4b37)]
    public void Crc16RawKnownAnswersAndIncrementalState(int initial, int expected)
    {
        Assert.Equal((ushort)initial, Crc16LittleEndian.ComputeRaw((ushort)initial, ReadOnlySpan<byte>.Empty));
        Assert.Equal((ushort)expected, Crc16LittleEndian.ComputeRaw((ushort)initial, Check));
        for (var split = 0; split <= Check.Length; split++)
        {
            var intermediate = Crc16LittleEndian.ComputeRaw((ushort)initial, Check.AsSpan(0, split));
            Assert.Equal((ushort)expected, Crc16LittleEndian.ComputeRaw(intermediate, Check.AsSpan(split)));
        }
    }

    [Theory]
    [InlineData((int)Crc32Algorithm.Common, 0xCBF43926u)]
    [InlineData((int)Crc32Algorithm.Castagnoli, 0xE3069283u)]
    public void Crc32LittleEndianKnownAnswers(int id, uint expected)
    {
        var algorithm = (Crc32Algorithm)id;
        Assert.Equal(expected, Crc32LittleEndian.Compute(algorithm, Check));
        Assert.Equal(expected, Crc32LittleEndian.Compute(algorithm, Check, 0, Check.Length));
    }

    [Theory]
    [InlineData((int)Crc32Algorithm.Common, 0xedb88320u)]
    [InlineData((int)Crc32Algorithm.Castagnoli, 0x82f63b78u)]
    [InlineData((int)Crc32Algorithm.Koopman, 0xeb31d82eu)]
    [InlineData((int)Crc32Algorithm.Aeronautical, 0xd5828281u)]
    public void RawCrcMatchesBitwiseUpdatesAcrossUnalignedWords(int id, uint polynomial)
    {
        var bytes = new byte[80];
        new Random(1234).NextBytes(bytes);
        var algorithm = (Crc32Algorithm)id;
        for (var offset = 0; offset < 8; offset++)
        {
            var seed = 0xfeed1234u + (uint)offset;
            var expected = seed;
            for (var length = 0; length <= 64; length++)
            {
                var data = bytes.AsSpan(offset, length);
                var split = length / 2;
                var first = Crc32LittleEndian.ComputeRaw(algorithm, seed, data[..split]);
                Assert.Equal(expected, Crc32LittleEndian.ComputeRaw(algorithm, first, data[split..]));
                Assert.Equal(expected, Crc32LittleEndian.ComputeRaw(algorithm, seed, data));

                expected = UpdateByte(expected, bytes[offset + length], polynomial);
            }
        }
    }

    private static uint UpdateByte(uint state, byte value, uint polynomial)
    {
        state ^= value;
        for (var bit = 0; bit < 8; bit++)
        {
            state = (state >> 1) ^ ((state & 1) == 0 ? 0u : polynomial);
        }

        return state;
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(0xffffffffu)]
    [InlineData(0x12345678u)]
    public void RawCrc32CContinuesAcrossLongInteriorSlices(uint seed)
    {
        const Crc32Algorithm algorithm = Crc32Algorithm.Castagnoli;
        foreach (var length in new[] { 123, 124, 125, 127, 128, 129, 1020, 4084, 65524 })
        {
            for (var offset = 0; offset < 8; offset++)
            {
                var bytes = new byte[offset + length + 8];
                new Random(1234).NextBytes(bytes);
                var original = (byte[])bytes.Clone();
                var expected = seed;
                foreach (var value in original.AsSpan(offset, length))
                {
                    expected = UpdateByte(expected, value, 0x82f63b78u);
                }

                var data = bytes.AsSpan(offset, length);
                Assert.Equal(expected, Crc32LittleEndian.ComputeRaw(algorithm, seed, data));
                foreach (var split in new[] { 7, 8, 9 })
                {
                    var state = Crc32LittleEndian.ComputeRaw(algorithm, seed, data[..split]);
                    state = Crc32LittleEndian.ComputeRaw(algorithm, state, ReadOnlySpan<byte>.Empty);
                    state = Crc32LittleEndian.ComputeRaw(algorithm, state, data[split..^1]);
                    Assert.Equal(expected, Crc32LittleEndian.ComputeRaw(algorithm, state, data[^1..]));
                }

                Assert.Equal(original, bytes);
                Array.Resize(ref bytes, offset + length);
                Assert.Equal(expected, Crc32LittleEndian.ComputeRaw(algorithm, seed, bytes.AsSpan(offset)));
            }
        }
    }

    [Fact]
    public void RawCrc32CMatchesZeroedMetadataFields()
    {
        const Crc32Algorithm algorithm = Crc32Algorithm.Castagnoli;
        const uint seed = 0xabcdef01;
        var bytes = new byte[256];
        new Random(5678).NextBytes(bytes);
        var original = (byte[])bytes.Clone();
        var zero = new byte[4];
        foreach (var size in new[] { 2, 4 })
        {
            // Inode checksum halves end at 126 and 132. An xattr block checksum ends at 20.
            var offsets = size == 2 ? new[] { 124, 130 } : new[] { 16 };
            var reference = (byte[])original.Clone();
            var state = seed;
            var start = 0;
            foreach (var offset in offsets)
            {
                Array.Clear(reference, offset, size);
                state = Crc32LittleEndian.ComputeRaw(algorithm, state, bytes.AsSpan(start, offset - start));
                state = Crc32LittleEndian.ComputeRaw(algorithm, state, zero.AsSpan(0, size));
                start = offset + size;
            }

            var expected = seed;
            foreach (var value in reference)
            {
                expected = UpdateByte(expected, value, 0x82f63b78u);
            }

            Assert.Equal(expected, Crc32LittleEndian.ComputeRaw(algorithm, state, bytes.AsSpan(start)));
            Assert.Equal(original, bytes);
        }
    }

    [Fact]
    public void Crc32CEdgeCases()
    {
        Assert.Equal(0u, Crc32LittleEndian.Compute(Crc32Algorithm.Castagnoli, ReadOnlySpan<byte>.Empty));
        Assert.Equal(0x8A9136AAu, Crc32LittleEndian.Compute(Crc32Algorithm.Castagnoli, new byte[32]));
    }

    [Theory]
    [InlineData(uint.MaxValue, 0x1cf96d7cu)]
    [InlineData(0u, 0x58e3fa20u)]
    [InlineData(0x12345678u, 0x9c3d13c9u)]
    public void Crc32CRawStateContinuesAcrossChunks(uint initial, uint expected)
    {
        const Crc32Algorithm algorithm = Crc32Algorithm.Castagnoli;
        Assert.Equal(initial, Crc32LittleEndian.ComputeRaw(algorithm, initial, ReadOnlySpan<byte>.Empty));
        Assert.Equal(expected, Crc32LittleEndian.ComputeRaw(algorithm, initial, Check));
        for (var split = 0; split <= Check.Length; split++)
        {
            var intermediate = Crc32LittleEndian.ComputeRaw(algorithm, initial, Check.AsSpan(0, split));
            Assert.Equal(expected, Crc32LittleEndian.ComputeRaw(algorithm, intermediate, Check.AsSpan(split)));
        }

        Assert.Equal(0xe3069283u, Crc32LittleEndian.Compute(algorithm, Check));
        var crc = new Crc32LittleEndian(algorithm);
        crc.Process(Check, 0, 4);
        crc.Process(Check.AsSpan(4));
        Assert.Equal(0xe3069283u, crc.Value);
    }

    [Theory]
    [InlineData((int)Crc64Algorithm.Nvme, 0xAE8B14860A799888UL)]
    [InlineData((int)Crc64Algorithm.Ecma182, 0x995DC9BBDF1939FAUL)]
    [InlineData((int)Crc64Algorithm.Iso, 0xB90956C775A41001UL)]
    public void Crc64LittleEndianKnownAnswers(int id, ulong expected)
    {
        var algorithm = (Crc64Algorithm)id;
        Assert.Equal(expected, Crc64LittleEndian.Compute(algorithm, Check));
        Assert.Equal(expected, Crc64LittleEndian.Compute(algorithm, Check, 0, Check.Length));
        Assert.Equal(0UL, Crc64LittleEndian.Compute(algorithm, ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void Crc64BigEndianEcmaIsCrc64We()
    {
        Assert.Equal(0x62EC59E3F1A4F00AUL, Crc64BigEndian.Compute(Crc64Algorithm.Ecma182, Check));
        Assert.Equal(0x62EC59E3F1A4F00AUL, Crc64BigEndian.Compute(Crc64Algorithm.Ecma182, Check, 0, Check.Length));
    }

    [Theory]
    [InlineData((int)Crc64Algorithm.Nvme)]
    [InlineData((int)Crc64Algorithm.Ecma182)]
    [InlineData((int)Crc64Algorithm.Iso)]
    public void Crc64ContinuesAcrossChunks(int id)
    {
        var algorithm = (Crc64Algorithm)id;
        var little = new Crc64LittleEndian(algorithm);
        little.Process(Check, 0, 4);
        little.Process(Check.AsSpan(4));
        Assert.Equal(Crc64LittleEndian.Compute(algorithm, Check), little.Value);

        var big = new Crc64BigEndian(algorithm);
        big.Process(Check, 0, 4);
        big.Process(Check.AsSpan(4));
        Assert.Equal(Crc64BigEndian.Compute(algorithm, Check), big.Value);
    }

    [Fact]
    public void Crc64FromAnotherInitialValue()
    {
        // Windows Data Deduplication's records: the NVMe polynomial started from 0, result inverted.
        var fromZero = Crc64LittleEndian.Compute(Crc64Algorithm.Nvme, 0, Check);
        Assert.NotEqual(Crc64LittleEndian.Compute(Crc64Algorithm.Nvme, Check), fromZero);
        Assert.Equal(Crc64LittleEndian.Compute(Crc64Algorithm.Nvme, Check), Crc64LittleEndian.Compute(Crc64Algorithm.Nvme, ulong.MaxValue, Check));

        var instance = new Crc64LittleEndian(Crc64Algorithm.Nvme, 0);
        instance.Process(Check);
        Assert.Equal(fromZero, instance.Value);
    }
}