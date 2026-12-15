// Internal fallbacks for BCL APIs without an equivalent in DiscUtils or LTRData.Extensions.
#if !NET8_0_OR_GREATER
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DiscUtils.StorageSpaces.Compat;

/// <summary>Extension-member polyfills for the targets before .NET 8.</summary>
internal static class Compat
{
    extension(BinaryPrimitives)
    {
        /// <summary>As <c>BinaryPrimitives.ReverseEndianness(ReadOnlySpan&lt;ulong&gt;, Span&lt;ulong&gt;)</c> (.NET 8), for equal or same spans.</summary>
        public static void ReverseEndianness(ReadOnlySpan<ulong> source, Span<ulong> destination)
        {
            if (destination.Length < source.Length)
            {
                throw new ArgumentException("Destination is too short.", nameof(destination));
            }

            for (var i = 0; i < source.Length; i++)
            {
                destination[i] = BinaryPrimitives.ReverseEndianness(source[i]);
            }
        }
    }

#if !NETSTANDARD2_1_OR_GREATER
    extension(string)
    {
        /// <summary>As <c>string.Create</c> (.NET Standard 2.1), through a char array.</summary>
        public static string Create<TState>(int length, TState state, SpanAction<char, TState> action)
        {
            if (length == 0)
            {
                return string.Empty;
            }

            var chars = new char[length];
            action(chars, state);
            return new string(chars);
        }
    }

    extension<TKey, TValue>(Dictionary<TKey, TValue> dictionary) where TKey : notnull
    {
        /// <summary>As <c>CollectionExtensions.GetValueOrDefault</c> (.NET Standard 2.1).</summary>
        public TValue GetValueOrDefault(TKey key, TValue defaultValue) => dictionary.TryGetValue(key, out var value) ? value : defaultValue;

        /// <summary>As <c>Dictionary&lt;TKey, TValue&gt;.TryAdd</c> (.NET Standard 2.1): adds the pair unless the key is present.</summary>
        public bool TryAdd(TKey key, TValue value)
        {
            if (dictionary.ContainsKey(key))
            {
                return false;
            }

            dictionary.Add(key, value);
            return true;
        }
    }

    extension(HashAlgorithm algorithm)
    {
        /// <summary>
        ///     As <c>HashAlgorithm.TryComputeHash(ReadOnlySpan&lt;byte&gt;, Span&lt;byte&gt;, out int)</c> (.NET Standard 2.1), through arrays:
        ///     false, with nothing written, when <paramref name="destination" /> is shorter than the hash.
        /// </summary>
        public bool TryComputeHash(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten)
        {
            if (destination.Length < algorithm.HashSize / 8)
            {
                bytesWritten = 0;
                return false;
            }

            var hash = algorithm.ComputeHash(source.ToArray());
            hash.CopyTo(destination);
            bytesWritten = hash.Length;
            return true;
        }
    }
#endif
}

#if !NETSTANDARD2_1_OR_GREATER
/// <summary>As <c>System.Buffers.SpanAction</c> (.NET Standard 2.1), for the <c>string.Create</c> polyfill.</summary>
internal delegate void SpanAction<T, in TArg>(Span<T> span, TArg arg);
#endif

/// <summary>
///     The <c>System.Numerics.BitOperations</c> members the reader uses, before .NET 8 (it is public from .NET Core 3.0 only). Loops, so no
///     arithmetic can wrap under checked builds.
/// </summary>
internal static class BitOperations
{
    /// <summary>The number of set bits.</summary>
    public static int PopCount(uint value)
    {
        var count = 0;
        while (value != 0)
        {
            value &= value - 1;
            count++;
        }

        return count;
    }

    /// <summary>The number of set bits.</summary>
    public static int PopCount(ulong value)
    {
        var count = 0;
        while (value != 0)
        {
            value &= value - 1;
            count++;
        }

        return count;
    }

    /// <summary>The number of trailing zero bits; 32 for zero.</summary>
    public static int TrailingZeroCount(uint value)
    {
        if (value == 0)
        {
            return 32;
        }

        var count = 0;
        while ((value & 1) == 0)
        {
            value >>= 1;
            count++;
        }

        return count;
    }
}
#endif