using System.Text;
using DiscUtils.Compression;
#if !NET46
using System;
using K4os.Compression.LZ4;
#endif

namespace LibraryTests.Compression;

public class Lz4BlockTest
{
    [Fact]
    public void HandlesOverlappingMatch()
    {
        // 1 literal 'a', then a match of length 9 at offset 1 (overlapping), then the final literals-only sequence.
        byte[] block = [0x15, (byte)'a', 0x01, 0x00, 0x10, (byte)'b'];
        var output = new byte[11];

        Assert.True(Lz4Block.Default.TryDecompress(block, output, out var size));
        Assert.Equal(11, size);
        Assert.Equal("aaaaaaaaaab", Encoding.ASCII.GetString(output));
    }

    [Fact]
    public void RejectsBadInput()
    {
        byte[] block = [0x15, (byte)'a', 0x01, 0x00, 0x10, (byte)'b'];

        // Match offset beyond the produced output.
        Assert.False(Lz4Block.TryDecode([0x10, (byte)'a', 0x05, 0x00], new byte[32], out _));

        // Zero match offset.
        Assert.False(Lz4Block.TryDecode([0x10, (byte)'a', 0x00, 0x00], new byte[32], out _));

        // Output buffer too small.
        Assert.False(Lz4Block.TryDecode(block, new byte[4], out _));

        // Literal length extension cut off.
        Assert.False(Lz4Block.TryDecode([0xF0], new byte[32], out _));
    }

    [Fact]
    public void EmptyBlockDecodesToNothing()
    {
        Assert.True(Lz4Block.TryDecode([], new byte[8], out var size));
        Assert.Equal(0, size);
    }

#if !NET46
    public static TheoryData<string> Patterns => ["random", "zeros", "repeat33", "longliterals", "mixed"];

    private static byte[] Make(string pattern, int length)
    {
        var data = new byte[length];
        var random = new Random(length);

        switch (pattern)
        {
            case "random":
                random.NextBytes(data);
                break;
            case "zeros":
                break;
            case "repeat33":
                for (var i = 0; i < length; i++)
                {
                    data[i] = (byte)(i % 33);
                }

                break;
            case "longliterals":
                // Incompressible runs of 15, 270 and 600 bytes between long runs of one byte value.
                var pos = 0;
                foreach (var run in new[] { 15, 270, 600, 3, 1000 })
                {
                    for (var i = 0; i < run && pos < length; i++)
                    {
                        data[pos++] = (byte)random.Next();
                    }

                    for (var i = 0; i < 300 && pos < length; i++)
                    {
                        data[pos++] = 0x5A;
                    }
                }

                break;
            case "mixed":
                random.NextBytes(data);
                for (var i = 0; i + 64 < length; i += 128)
                {
                    Array.Copy(data, i / 2, data, i, 64);
                }

                break;
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Patterns))]
    public void RoundTripsReferenceEncoder(string pattern)
    {
        foreach (var length in new[] { 1, 5, 13, 300, 4096, 65536 + 17 })
        {
            var data = Make(pattern, length);

            foreach (var level in new[] { LZ4Level.L00_FAST, LZ4Level.L12_MAX })
            {
                var compressed = new byte[LZ4Codec.MaximumOutputSize(length)];
                var compressedLength = LZ4Codec.Encode(data, 0, length, compressed, 0, compressed.Length, level);
                var block = compressed.AsSpan(0, compressedLength);

                // Exactly sized destination.
                var exact = new byte[length];
                Assert.True(Lz4Block.TryDecode(block, exact, out var size));
                Assert.Equal(length, size);
                Assert.Equal(data, exact);

                // Oversized destination.
                var larger = new byte[length + 100];
                Assert.True(Lz4Block.TryDecode(block, larger, out size));
                Assert.Equal(length, size);
                Assert.True(data.AsSpan().SequenceEqual(larger.AsSpan(0, length)));

                // Undersized destination.
                Assert.False(Lz4Block.TryDecode(block, new byte[length - 1], out _));
            }
        }
    }

    [Fact]
    public void TruncatedBlocksNeverThrow()
    {
        var data = Make("mixed", 4096);
        var compressed = new byte[LZ4Codec.MaximumOutputSize(data.Length)];
        var compressedLength = LZ4Codec.Encode(data, 0, data.Length, compressed, 0, compressed.Length);
        var output = new byte[data.Length];

        for (var i = 0; i < compressedLength; i++)
        {
            // Any prefix either fails or decodes to a prefix of the data; it never throws.
            if (Lz4Block.TryDecode(compressed.AsSpan(0, i), output, out var size))
            {
                Assert.True(size < data.Length);
                Assert.True(data.AsSpan(0, size).SequenceEqual(output.AsSpan(0, size)));
            }
        }
    }
#endif
}