using System;

namespace DiscUtils.Compression;

/// <summary>
/// Decoder for the raw LZ4 block format: a sequence of literal/match tokens with 16-bit little-endian offsets, as written by
/// <c>LZ4_compress_default</c> and <c>LZ4_compress_HC</c>. There is no frame header, checksum or external dictionary; callers
/// that store LZ4 in a container (the <c>.lz4</c> frame format, ZFS' length prefix, ...) strip it first.
/// </summary>
/// <remarks>
/// The decoder does not enforce the end-of-block rules of the specification (last match 12 bytes before the end, final
/// five bytes literal), so it accepts every block the reference decoder accepts. The destination may be larger than the
/// decoded data, and an empty block decodes to zero bytes.
/// </remarks>
public sealed class Lz4Block : IBlockDecompressor
{
    /// <summary>A shared instance. The decoder keeps no state.</summary>
    public static Lz4Block Default => field ??= new();

    int IBlockDecompressor.BlockSize { get; set; }

    /// <summary>Decodes one raw LZ4 block into <paramref name="decompressed" />.</summary>
    /// <param name="source">The whole compressed block.</param>
    /// <param name="decompressed">A buffer at least as large as the decoded data.</param>
    /// <param name="decompressedSize">The number of bytes written to <paramref name="decompressed" />.</param>
    /// <returns><see langword="false" /> if the block is malformed or does not fit <paramref name="decompressed" />.</returns>
    public bool TryDecompress(ReadOnlySpan<byte> source, Span<byte> decompressed, out int decompressedSize)
        => TryDecode(source, decompressed, out decompressedSize);

    /// <inheritdoc cref="TryDecompress" />
    public static bool TryDecode(ReadOnlySpan<byte> source, Span<byte> destination, out int decodedSize)
    {
        var s = 0;
        var d = 0;
        decodedSize = 0;

        while (s < source.Length)
        {
            var token = source[s++];

            // Literal run.
            long literals = token >> 4;

            if (literals == 15)
            {
                int extra;

                do
                {
                    if (s >= source.Length)
                    {
                        return false;
                    }

                    extra = source[s++];
                    literals += extra;
                } while (extra == 255 && literals <= destination.Length + 255L);
            }

            if (literals > source.Length - s || literals > destination.Length - d)
            {
                return false;
            }

            source.Slice(s, (int)literals).CopyTo(destination.Slice(d));
            s += (int)literals;
            d += (int)literals;

            // The last sequence has literals only.
            if (s == source.Length)
            {
                break;
            }

            if (s + 2 > source.Length)
            {
                return false;
            }

            var offset = source[s] | (source[s + 1] << 8);
            s += 2;

            if (offset == 0 || offset > d)
            {
                return false;
            }

            long matchLength = token & 0xF;

            if (matchLength == 15)
            {
                int extra;

                do
                {
                    if (s >= source.Length)
                    {
                        return false;
                    }

                    extra = source[s++];
                    matchLength += extra;
                } while (extra == 255 && matchLength <= destination.Length + 255L);
            }

            matchLength += 4;

            if (matchLength > destination.Length - d)
            {
                return false;
            }

            var from = d - offset;

            if (offset >= matchLength)
            {
                destination.Slice(from, (int)matchLength).CopyTo(destination.Slice(d));
                d += (int)matchLength;
            }
            else
            {
                // The match overlaps its own output, so it repeats the last offset bytes.
                for (var i = 0; i < (int)matchLength; i++)
                {
                    destination[d++] = destination[from++];
                }
            }
        }

        decodedSize = d;
        return true;
    }
}
