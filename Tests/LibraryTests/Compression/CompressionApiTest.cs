using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Compression;

namespace LibraryTests.Compression;

public class CompressionApiTest
{
    [Fact]
    public void OriginalStaticSignaturesDecodeWithWindowsDefaults()
    {
        byte[] source = [0, 0, 0, 0x40, 65]; // one literal, then the end marker
        byte[] output = [0, 0xcc];
        Assert.True(XpressLz77.TryDecompress(compressed: source, output: output, decompressedSize: out var written));
        Assert.Equal(1, written);
        Assert.Equal(new byte[] { 65, 0xcc }, output);
        XpressLz77.Decompress(source, output.AsSpan(0, 1));
        Assert.Throws<InvalidDataException>(() => XpressLz77.Decompress(source, output));
        Assert.False(XpressLz77.TryDecompress([0, 0, 0, 0, 65], output.AsSpan(0, 1), out written));
        Assert.Equal(1, written);

        var table = new byte[260];
        table[32] = 0x10; // a single one-bit code for 'A'
        Assert.True(XpressHuffman.TryDecompress(source: table, destination: output.AsSpan(0, 1),
            bytesConsumed: out var consumed, bytesWritten: out written));
        Assert.Equal(260, consumed);
        Assert.Equal(1, written);
        Assert.Equal(new byte[] { 65, 0xcc }, output);
    }

    [Fact]
    public void SelectorsAndConstructorsOwnTheirConfiguration()
    {
        static void Check(Func<IBlockDecompressor> create)
        {
            var a = create();
            var b = create();
            var original = b.BlockSize;
            a.BlockSize = 1024;
            Assert.Equal(1024, a.BlockSize);
            Assert.Equal(original, b.BlockSize);
        }

        Check(() => LZNT1.Default);
        Check(() => LZNT1.WindowsCompatible);
        Check(() => XpressHuffman.Default);
        Check(() => XpressHuffman.WindowsCompatible);
        Check(() => XpressLz77.Default);
        Check(() => XpressLz77.WindowsCompatible);
        Check(() => new LZNT1());
        Check(() => new XpressLz77());
        Check(() => new XpressHuffman());
    }

    [Fact]
    public async Task ConcurrentOperationsKeepTheirOwnModesAndBuffers()
    {
        using var start = new Barrier(2);
        Task Worker(bool strict) => Task.Factory.StartNew(() =>
        {
            var symbol = strict ? (byte)0x42 : (byte)0x40;
            var text = Enumerable.Repeat(symbol, 8192).ToArray();
            var huffman = new byte[260];
            huffman[symbol / 2] = 1;
            var output = new byte[text.Length];
            var encoded = new byte[64];
            var instance = LZNT1.Default;
            var huffMode = strict ? XpressHuffmanMode.Strict : XpressHuffmanMode.Windows;
            var plainMode = strict ? XpressLz77Mode.Strict : XpressLz77Mode.Windows;
            var ntMode = strict ? LZNT1Mode.Strict : LZNT1Mode.Windows;
            IBlockDecompressor plain = new XpressLz77(plainMode);
            IBlockDecompressor huff = new XpressHuffman(huffMode);
            Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(30)));

            for (int i = 0; i < 32; ++i)
            {
                instance.BlockSize = strict ? 1024 : 2048;
                Assert.Equal(CompressionResult.Compressed, instance.TryCompress(text, encoded, out int configured));
                Assert.Equal(strict ? 48 : 24, configured);
                Assert.Equal(CompressionResult.Compressed, LZNT1.TryCompressBlock(text, encoded, out int standard));
                Assert.Equal(12, standard);
                Assert.True(LZNT1.TryDecompressBlock(encoded.AsSpan(0, standard), output, out int written));
                Assert.Equal(text.Length, written);
                Assert.Equal(text, output);

                Assert.Equal(!strict, LZNT1.TryDecompressBlock([0, 0x10, symbol], output, ntMode, out written));
                Assert.Equal(strict ? 0 : 1, written);
                Assert.Equal(strict, XpressLz77.TryDecompress([0, 0, 0, 128], output, plainMode, out written));
                Assert.Equal(0, written);
                Assert.Equal(strict, plain.TryDecompress([0, 0, 0, 128], output, out _));
                output[0] = 0;
                Assert.Equal(!strict, XpressHuffman.TryDecompress(huffman, output.AsSpan(0, 1), huffMode, out int consumed, out written));
                Assert.Equal(260, consumed);
                Assert.Equal(strict ? 0 : 1, written);
                Assert.Equal(strict ? (byte)0 : symbol, output[0]);
                Assert.Equal(!strict, huff.TryDecompress(huffman, output.AsSpan(0, 1), out _));
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        await Task.WhenAll(Worker(false), Worker(true));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(4097)]
    public void InvalidChunkSizePreservesPreviousSetting(int invalid)
    {
        var codec = new LZNT1 { BlockSize = 1024 };
        Assert.Throws<ArgumentOutOfRangeException>(() => codec.BlockSize = invalid);
        Assert.Equal(1024, codec.BlockSize);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(511)]
    [InlineData(1024)]
    [InlineData(4096)]
    public void EncodingChunkSizeControlsBoundaries(int size)
    {
        byte[] data = Enumerable.Repeat((byte)65, 2 * size).ToArray();
        byte[] encoded = new byte[data.Length * 4];
        var codec = new LZNT1(LZNT1Mode.Strict) { BlockSize = size };
        var result = codec.TryCompress(data, encoded, out int length);
        if (size == 1)
        {
            Assert.Equal(CompressionResult.Incompressible, result);
            Assert.Equal(0, length);
            return;
        }

        Assert.Equal(CompressionResult.Compressed, result);
        Assert.Equal(12, length);
        var exact = new byte[length];
        Assert.Equal(result, codec.TryCompress(data, exact, out int exactLength));
        Assert.Equal(length, exactLength);
        var padded = new byte[4096 + size];
        Assert.True(LZNT1.TryDecompressBlock(exact, padded, out int written));
        Assert.Equal(padded.Length, written);
        Assert.Equal(data.Take(size), padded.Take(size));
        Assert.All(padded.Skip(size).Take(4096 - size), b => Assert.Equal(0, b));
        Assert.Equal(data.Skip(size), padded.Skip(4096));
        Assert.Equal(size == 4096, codec.TryDecompress(exact, padded, out _));
    }
}
