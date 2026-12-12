using System.Buffers.Binary;
#if !NET8_0_OR_GREATER
using DiscUtils.StorageSpaces.Compat;
#endif

namespace DiscUtils.StorageSpaces.Overlays.Internal;

/// <summary>
///     Decodes the bitmaps of valid-data table groups and cache lines as Windows decodes them,
///     into an <c>RTL_BITMAP</c> buffer: bits LSB first, the buffer a whole number of u32 words.
/// </summary>
internal static class BitmapEncoder
{
    /// <summary>Bytes of an <c>RTL_BITMAP</c> buffer of <paramref name="bits" /> bits: ((bits + 31) &gt;&gt; 3) &amp; ~3.</summary>
    public static int BufferSize(uint bits) => (int)((((ulong)bits + 31) >> 3) & ~3ul);

    /// <summary>
    ///     Decodes <paramref name="data" /> into <paramref name="bitmap" /> (of <paramref name="bits" /> bits). <see cref="BitmapEncoding.Raw" />
    ///     copies its bytes over the bitmap without clearing it, and fails when it is longer than the buffer (Windows' feature-gated check).
    ///     The other encodings clear the bitmap first; a run past the last bit, or an unknown encoding, fails.
    /// </summary>
    public static bool TryDecode(BitmapEncoding encoding, ReadOnlySpan<byte> data, Span<byte> bitmap, uint bits)
    {
        if (encoding == BitmapEncoding.Raw)
        {
            if (data.Length > bitmap.Length)
            {
                return false;
            }

            data.CopyTo(bitmap);
            return true;
        }

        bitmap.Clear();

        switch (encoding)
        {
            case BitmapEncoding.AllSet:
                SetAll(bitmap, bits);
                return true;
            case BitmapEncoding.RunLength:
                ulong position = 0;

                for (var i = 0; i + 2 <= data.Length; i += 2)
                {
                    var word = BinaryPrimitives.ReadUInt16LittleEndian(data[i..]);
                    var run = (uint)(word & 0x7FFF);

                    if (run == 0)
                    {
                        run = 0x8000;
                    }

                    if ((word & 0x8000) != 0)
                    {
                        if (position + run > bits)
                        {
                            return false;
                        }

                        SetRun(bitmap, (uint)position, run);
                    }

                    position += run;
                }

                return true;
            default:
                return false;
        }
    }

    /// <summary>Whether bit <paramref name="bit" /> is set.</summary>
    public static bool IsSet(ReadOnlySpan<byte> bitmap, uint bit) => (bitmap[(int)(bit >> 3)] & (1 << (int)(bit & 7))) != 0;

    /// <summary>Whether the first <paramref name="bits" /> bits are all clear (<c>RtlAreBitsClear</c> from 0).</summary>
    public static bool AreClear(ReadOnlySpan<byte> bitmap, uint bits)
    {
        var whole = (int)(bits >> 3);

        if (bitmap[..whole].ContainsAnyExcept((byte)0))
        {
            return false;
        }

        var rest = (int)(bits & 7);
        return rest == 0 || (bitmap[whole] & ((1 << rest) - 1)) == 0;
    }

    /// <summary>The length of the run of bits equal to bit <paramref name="start" />, up to <paramref name="end" /> (exclusive).</summary>
    public static uint RunLength(ReadOnlySpan<byte> bitmap, uint start, uint end)
    {
        var set = IsSet(bitmap, start);
        var bit = start + 1;

        while (bit < end && IsSet(bitmap, bit) == set)
        {
            bit++;
        }

        return bit - start;
    }

    /// <summary>Sets the first <paramref name="bits" /> bits (<c>RtlSetAllBits</c>).</summary>
    public static void SetAll(Span<byte> bitmap, uint bits) => SetRun(bitmap, 0, bits);

    private static void SetRun(Span<byte> bitmap, uint start, uint count)
    {
        for (var bit = start; bit < start + count; bit++)
        {
            bitmap[(int)(bit >> 3)] |= (byte)(1 << (int)(bit & 7));
        }
    }
}