using DiscUtils;
using DiscUtils.Streams;
using DiscUtils.Streams.Compatibility;
using DiscUtils.VirtualFileSystem;
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CompatibilityConsumer;

/// <summary>
/// A third-party implementation compiled when the options interface had no additional members.
/// </summary>
public sealed class LegacyFileSystem : VirtualFileSystem, IFileSystemWithEnumerationOptions
{
    /// <summary>Creates an empty in-memory filesystem.</summary>
    public LegacyFileSystem() : base(new VirtualFileSystemOptions())
    {
    }
}

/// <summary>Calls the old extension methods from a separate binary so host overload resolution cannot hide missing members.</summary>
public static class LegacyConsumer
{
    /// <summary>Fills three consecutive bytes through each of the exact-read overloads.</summary>
    public static async Task<byte[]> ReadExactlyAsync(Stream stream, CancellationToken token)
    {
        var result = new byte[3];
        stream.ReadExactly(result, 0, 1);
        stream.ReadExactly(result.AsSpan(1, 1));
        await stream.ReadExactlyAsync(result.AsMemory(2), token).ConfigureAwait(false);
        return result;
    }

    /// <summary>Exercises the stream bridges on both sides of an asynchronous copy.</summary>
    public static async Task<byte[]> RoundTripAsync(byte[] input, CancellationToken token)
    {
        using var source = new MemoryStream();
        source.Write(input.AsSpan(0, 2));
        await source.WriteAsync(input.AsMemory(2), token).ConfigureAwait(false);
        source.Position = 0;
        using var copy = new MemoryStream();
        await source.CopyToAsync(copy, token).ConfigureAwait(false);
        copy.Position = 0;
        var result = new byte[4];
        var read = copy.Read(result.AsSpan(0, 1));
        read += await copy.ReadAsync(result.AsMemory(read, 1), token).ConfigureAwait(false);
        read += CompatExtensions.ReadUsingArray(copy, result.AsSpan(read, 1));
        read += await CompatExtensions.ReadUsingArrayAsync(copy, result.AsMemory(read, 1), token).ConfigureAwait(false);
        return result.AsSpan(0, read).ToArray();
    }

    /// <summary>Fills and hashes a subrange without including the surrounding bytes.</summary>
    public static byte[] FillAndHash(Random random, byte[] buffer)
    {
        var bytes = buffer.AsSpan(1, 3);
        random.NextBytes(bytes);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(bytes);
        return hash.GetHashAndReset();
    }

    /// <summary>Exercises both stateless conversions and an incremental UTF-8 round trip.</summary>
    public static string[] ConvertText(char[] input)
    {
        var encoding = Encoding.UTF8;
        var bytes = new byte[encoding.GetByteCount(input)];
        var length = encoding.GetBytes(input.AsSpan(), bytes.AsSpan());
        var decoded = encoding.GetString(bytes.AsSpan(0, length));
        var chars = new char[input.Length];
        var written = encoding.GetChars(bytes.AsSpan(), chars.AsSpan());
        var direct = new string(chars, 0, written);

        encoding.GetEncoder().Convert(input.AsSpan(), bytes.AsSpan(), true, out _, out var used, out _);
        var decoder = encoding.GetDecoder();
        var output = new char[decoder.GetCharCount(bytes.AsSpan(0, used), true)];
        var first = decoder.GetChars(bytes.AsSpan(0, 1), output.AsSpan());
        var last = decoder.GetChars(bytes.AsSpan(1, used - 1), output.AsSpan(first), true);
        return [decoded, direct, new string(output, 0, first + last)];
    }

#if NETFRAMEWORK
    /// <summary>Calls the net46-only source APIs through both span overloads and the original hash type.</summary>
    public static bool CheckDesktopContracts(int[] input)
    {
        var a = DiscUtils.Internal.Utilities.ToImmutableArray(input.AsSpan());
        var b = DiscUtils.Internal.Utilities.ToImmutableArray((ReadOnlySpan<int>)input);
        var hash = new HashCode();
        hash.Add(a[0]);
        hash.Add(b[1]);
        return hash.ToHashCode() == HashCode.Combine(input[0], input[1]);
    }
#endif
}
