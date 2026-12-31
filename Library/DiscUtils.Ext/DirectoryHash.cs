using System;
using System.Buffers.Binary;
#if NETCOREAPP
using static System.Numerics.BitOperations;
#endif

namespace DiscUtils.Ext;

/// <summary>Ext directory keys over on-disk name bytes. Versions 3–5 use unsigned bytes.</summary>
internal static class DirectoryHash
{
    internal static (uint Major, uint Minor) Compute(ReadOnlySpan<byte> name, int version, uint[] seed)
    {
        var unsigned = version >= 3;
        var algorithm = unsigned ? version - 3 : version;
        if (algorithm == 0)
        {
            return (Normalize(Legacy(name, unsigned)), 0);
        }

        if (algorithm is not (1 or 2))
        {
            throw new ArgumentOutOfRangeException(nameof(version));
        }

        Span<uint> state = stackalloc uint[4] { 0x67452301, 0xefcdab89, 0x98badcfe, 0x10325476 };
        if ((seed[0] | seed[1] | seed[2] | seed[3]) != 0)
        {
            seed.AsSpan().CopyTo(state);
        }

        Span<uint> words = stackalloc uint[8];
        if (algorithm == 2)
        {
            words = words[..4];
        }

        while (!name.IsEmpty)
        {
            var count = Math.Min(name.Length, words.Length * 4);
            var full = count / 4;
            for (var i = 0; i < full; i++)
            {
                // A signed byte contributes 256 less when its high bit is set.
                // Apply the correction to all four lanes before modular addition.
                var word = BinaryPrimitives.ReadUInt32BigEndian(name[(i * 4)..]);
                words[i] = unsigned ? word : unchecked(word - ((word & 0x80808080) << 1));
            }

            if (full < words.Length)
            {
                var pad = (uint)name.Length * 0x01010101;
                words[full..].Fill(pad);
                for (var i = full * 4; i < count; i++)
                {
                    words[full] = unchecked((words[full] << 8) + Value(name[i], unsigned));
                }
            }

            if (algorithm == 1)
            {
                HalfMd4(state, words);
            }
            else
            {
                Tea(state, words);
            }

            name = name[count..];
        }

        return algorithm == 1 ? (Normalize(state[1]), state[2]) : (Normalize(state[0]), state[1]);
    }

    private static uint Value(byte value, bool unsigned) => unsigned ? value : unchecked((uint)(sbyte)value);

    // Keep bit zero free for collision continuation and avoid the end-of-directory cookie.
    private static uint Normalize(uint major) => major >= 0xfffffffe ? 0xfffffffc : major & ~1u;

    private static uint Legacy(ReadOnlySpan<byte> name, bool unsigned)
    {
        var current = 0x12a3fe2du;
        var previous = 0x37abe8f9u;
        foreach (var b in name)
        {
            var next = unchecked(previous + (current ^ (Value(b, unsigned) * 7152373)));
            previous = current;
            current = next >= 0x80000000 ? next - 0x7fffffff : next;
        }

        return current << 1;
    }

    private static void Tea(Span<uint> state, ReadOnlySpan<uint> words)
    {
        unchecked
        {
            var left = state[0];
            var right = state[1];
            var sum = 0u;
            for (var i = 0; i < 16; i++)
            {
                sum += 0x9e3779b9;
                left += ((right << 4) + words[0]) ^ (right + sum) ^ ((right >> 5) + words[1]);
                right += ((left << 4) + words[2]) ^ (left + sum) ^ ((left >> 5) + words[3]);
            }

            state[0] += left;
            state[1] += right;
        }
    }

#if !NETCOREAPP
    private static uint RotateLeft(uint value, int shift) => (value << shift) | (value >> (32 - shift));
#endif

    private static void HalfMd4(Span<uint> state, ReadOnlySpan<uint> words)
    {
        unchecked
        {
            var a = state[0];
            var b = state[1];
            var c = state[2];
            var d = state[3];

            a = RotateLeft(a + (d ^ (b & (c ^ d))) + words[0], 3);
            d = RotateLeft(d + (c ^ (a & (b ^ c))) + words[1], 7);
            c = RotateLeft(c + (b ^ (d & (a ^ b))) + words[2], 11);
            b = RotateLeft(b + (a ^ (c & (d ^ a))) + words[3], 19);
            a = RotateLeft(a + (d ^ (b & (c ^ d))) + words[4], 3);
            d = RotateLeft(d + (c ^ (a & (b ^ c))) + words[5], 7);
            c = RotateLeft(c + (b ^ (d & (a ^ b))) + words[6], 11);
            b = RotateLeft(b + (a ^ (c & (d ^ a))) + words[7], 19);

            a = RotateLeft(a + ((b & c) | (b & d) | (c & d)) + 0x5a827999 + words[1], 3);
            d = RotateLeft(d + ((a & b) | (a & c) | (b & c)) + 0x5a827999 + words[3], 5);
            c = RotateLeft(c + ((d & a) | (d & b) | (a & b)) + 0x5a827999 + words[5], 9);
            b = RotateLeft(b + ((c & d) | (c & a) | (d & a)) + 0x5a827999 + words[7], 13);
            a = RotateLeft(a + ((b & c) | (b & d) | (c & d)) + 0x5a827999 + words[0], 3);
            d = RotateLeft(d + ((a & b) | (a & c) | (b & c)) + 0x5a827999 + words[2], 5);
            c = RotateLeft(c + ((d & a) | (d & b) | (a & b)) + 0x5a827999 + words[4], 9);
            b = RotateLeft(b + ((c & d) | (c & a) | (d & a)) + 0x5a827999 + words[6], 13);

            a = RotateLeft(a + (b ^ c ^ d) + 0x6ed9eba1 + words[3], 3);
            d = RotateLeft(d + (a ^ b ^ c) + 0x6ed9eba1 + words[7], 9);
            c = RotateLeft(c + (d ^ a ^ b) + 0x6ed9eba1 + words[2], 11);
            b = RotateLeft(b + (c ^ d ^ a) + 0x6ed9eba1 + words[6], 15);
            a = RotateLeft(a + (b ^ c ^ d) + 0x6ed9eba1 + words[1], 3);
            d = RotateLeft(d + (a ^ b ^ c) + 0x6ed9eba1 + words[5], 9);
            c = RotateLeft(c + (d ^ a ^ b) + 0x6ed9eba1 + words[0], 11);
            b = RotateLeft(b + (c ^ d ^ a) + 0x6ed9eba1 + words[4], 15);

            state[0] += a;
            state[1] += b;
            state[2] += c;
            state[3] += d;
        }
    }
}
