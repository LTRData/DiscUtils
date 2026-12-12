// Polyfills for BCL APIs the reader uses that are missing on the targets before .NET 8 (netstandard2.0, netstandard2.1,
// net46, net48). They live in the library's root namespace, so the call sites are the same on every target; a member the framework
// has always wins over these extensions. Built with CheckForOverflowUnderflow: arithmetic that may wrap is written so it cannot.

#if !NET8_0_OR_GREATER
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using DiscUtils.Streams;

namespace DiscUtils.StorageSpaces.Compat;

/// <summary>Extension-member polyfills for the targets before .NET 8.</summary>
internal static class Compat
{
    extension(ArgumentNullException)
    {
        /// <summary>As <c>ArgumentNullException.ThrowIfNull</c> (.NET 6).</summary>
        public static void ThrowIfNull(object? argument, [CallerArgumentExpression(nameof(argument))] string? paramName = null)
        {
            if (argument is null)
            {
                throw new ArgumentNullException(paramName);
            }
        }
    }

    extension(ArgumentOutOfRangeException)
    {
        /// <summary>As <c>ArgumentOutOfRangeException.ThrowIfNegative</c> (.NET 8).</summary>
        public static void ThrowIfNegative<T>(T value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
            where T : struct, IComparable<T>
        {
            if (value.CompareTo(default) < 0)
            {
                throw new ArgumentOutOfRangeException(paramName, value, $"{paramName} ('{value}') must be a non-negative value.");
            }
        }

        /// <summary>As <c>ArgumentOutOfRangeException.ThrowIfNegativeOrZero</c> (.NET 8).</summary>
        public static void ThrowIfNegativeOrZero<T>(T value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
            where T : struct, IComparable<T>
        {
            if (value.CompareTo(default) <= 0)
            {
                throw new ArgumentOutOfRangeException(paramName, value, $"{paramName} ('{value}') must be a non-negative and non-zero value.");
            }
        }

        /// <summary>As <c>ArgumentOutOfRangeException.ThrowIfGreaterThan</c> (.NET 8).</summary>
        public static void ThrowIfGreaterThan<T>(T value, T other, [CallerArgumentExpression(nameof(value))] string? paramName = null)
            where T : IComparable<T>
        {
            if (value.CompareTo(other) > 0)
            {
                throw new ArgumentOutOfRangeException(paramName, value, $"{paramName} ('{value}') must be less than or equal to '{other}'.");
            }
        }

        /// <summary>As <c>ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual</c> (.NET 8).</summary>
        public static void ThrowIfGreaterThanOrEqual<T>(T value, T other, [CallerArgumentExpression(nameof(value))] string? paramName = null)
            where T : IComparable<T>
        {
            if (value.CompareTo(other) >= 0)
            {
                throw new ArgumentOutOfRangeException(paramName, value, $"{paramName} ('{value}') must be less than '{other}'.");
            }
        }

        /// <summary>As <c>ArgumentOutOfRangeException.ThrowIfLessThan</c> (.NET 8).</summary>
        public static void ThrowIfLessThan<T>(T value, T other, [CallerArgumentExpression(nameof(value))] string? paramName = null)
            where T : IComparable<T>
        {
            if (value.CompareTo(other) < 0)
            {
                throw new ArgumentOutOfRangeException(paramName, value, $"{paramName} ('{value}') must be greater than or equal to '{other}'.");
            }
        }
    }

    extension(uint)
    {
        /// <summary>As <c>uint.IsPow2</c> (.NET 7).</summary>
        public static bool IsPow2(uint value) => value != 0 && (value & (value - 1)) == 0;
    }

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

    extension<T>(ReadOnlySpan<T> span) where T : IEquatable<T>
    {
        /// <summary>As <c>MemoryExtensions.ContainsAnyExcept(ReadOnlySpan&lt;T&gt;, T)</c> (.NET 8).</summary>
        public bool ContainsAnyExcept(T value)
        {
            foreach (var item in span)
            {
                if (!item.Equals(value))
                {
                    return true;
                }
            }

            return false;
        }
    }

    extension(Stream stream)
    {
        /// <summary>As <c>Stream.ReadExactly(Span&lt;byte&gt;)</c> (.NET 7): throws <see cref="EndOfStreamException" /> on a short read.</summary>
        public void ReadExactly(Span<byte> buffer) => StreamUtilities.ReadExactly(stream, buffer);

        /// <summary>As <c>Stream.ReadAtLeast(Span&lt;byte&gt;, int, bool)</c> (.NET 7).</summary>
        public int ReadAtLeast(Span<byte> buffer, int minimumBytes, bool throwOnEndOfStream = true)
        {
            if (minimumBytes < 0 || minimumBytes > buffer.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(minimumBytes));
            }

            var total = 0;
            while (total < minimumBytes)
            {
                var read = stream.ReadMaximum(buffer[total..]);
                if (read == 0)
                {
                    if (throwOnEndOfStream)
                    {
                        throw new EndOfStreamException();
                    }

                    break;
                }

                total += read;
            }

            return total;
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

    extension(BitConverter)
    {
        /// <summary>As <c>BitConverter.ToUInt64(ReadOnlySpan&lt;byte&gt;)</c> (.NET Standard 2.1): native byte order.</summary>
        public static ulong ToUInt64(ReadOnlySpan<byte> value) => MemoryMarshal.Read<ulong>(value);
    }

    extension(Guid guid)
    {
        /// <summary>As <c>Guid.TryWriteBytes(Span&lt;byte&gt;)</c> (.NET Standard 2.1): the bytes of <see cref="Guid.ToByteArray" />.</summary>
        public bool TryWriteBytes(Span<byte> destination)
        {
            if (destination.Length < 16)
            {
                return false;
            }

            guid.ToByteArray().CopyTo(destination);
            return true;
        }
    }
#endif

#if NETFRAMEWORK && !NET471_OR_GREATER
    extension<T>(IEnumerable<T> source)
    {
        /// <summary>As <c>Enumerable.Prepend</c> (.NET Framework 4.7.1): <paramref name="element" />, then the source, lazily.</summary>
        public IEnumerable<T> Prepend(T element)
        {
            ArgumentNullException.ThrowIfNull(source);
            return PrependIterator(source, element);
        }
    }

    private static IEnumerable<T> PrependIterator<T>(IEnumerable<T> source, T element)
    {
        yield return element;
        foreach (var item in source)
        {
            yield return item;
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

    /// <summary>The number of trailing zero bits; 64 for zero.</summary>
    public static int TrailingZeroCount(ulong value)
    {
        if (value == 0)
        {
            return 64;
        }

        var count = 0;
        while ((value & 1) == 0)
        {
            value >>= 1;
            count++;
        }

        return count;
    }

    /// <summary>The integer log2 (index of the highest set bit); 0 for zero, as the BCL's.</summary>
    public static int Log2(uint value)
    {
        var log = 0;
        while ((value >>= 1) != 0)
        {
            log++;
        }

        return log;
    }

    /// <summary>The integer log2 (index of the highest set bit); 0 for zero, as the BCL's.</summary>
    public static int Log2(ulong value)
    {
        var log = 0;
        while ((value >>= 1) != 0)
        {
            log++;
        }

        return log;
    }
}
#endif