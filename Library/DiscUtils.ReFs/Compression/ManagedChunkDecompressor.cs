using DiscUtils.ReFs.Compression.Enums;
#if !NET46
using ZstdSharp;
#endif

namespace DiscUtils.ReFs.Compression;

/// <summary>
///     Managed decoder for ReFS volume compression: LZ4 (block format, <see cref="DiscUtils.Compression.Lz4Block" />) and Zstandard (ZstdSharp.Port; not available on net46).
/// </summary>
internal sealed class ManagedChunkDecompressor : IChunkDecompressor
{
    public static ManagedChunkDecompressor Instance { get; } = new ManagedChunkDecompressor();

    public bool Supports(CompressionFormat format)
    {
        return format switch
        {
            CompressionFormat.Lz4 => true,
#if !NET46
            CompressionFormat.Zstd => true,
#endif
            _ => false
        };
    }

    public int Decompress(CompressionFormat format, ReadOnlySpan<byte> compressed, Span<byte> destination)
    {
        try
        {
            switch (format)
            {
                case CompressionFormat.Lz4:
                    return Lz4Block(compressed, destination);
#if !NET46
                case CompressionFormat.Zstd:
                    using (var decompressor = new Decompressor())
                    {
                        return decompressor.Unwrap(compressed, destination);
                    }
#endif
                default:
                    throw new NotSupportedException($"Compression format {format} is not supported on this target framework.");
            }
        }
        catch (Exception ex) when (ex is not NotSupportedException and not ReFsFormatException)
        {
            throw new ReFsFormatException($"A {format} compressed chunk is corrupt or larger than expected: {ex.Message}", ex);
        }
    }

    private static int Lz4Block(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        if (!DiscUtils.Compression.Lz4Block.TryDecode(source, destination, out var decoded))
        {
            throw new ReFsFormatException("An LZ4 compressed chunk is corrupt or larger than expected.");
        }

        return decoded;
    }
}