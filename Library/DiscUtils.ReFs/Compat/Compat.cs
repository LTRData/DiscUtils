// Compatibility members without an equivalent in the referenced libraries.
#if !NET8_0_OR_GREATER
namespace DiscUtils.ReFs.Compat;

internal static class Compat
{
    // Keep uppercase hexadecimal keys in the stream-set diagnostics.
    extension(Convert)
    {
        public static string ToHexString(ReadOnlySpan<byte> bytes)
        {
            var chars = new char[bytes.Length * 2];

            for (var i = 0; i < bytes.Length; i++)
            {
                chars[i * 2] = "0123456789ABCDEF"[bytes[i] >> 4];
                chars[(i * 2) + 1] = "0123456789ABCDEF"[bytes[i] & 0xF];
            }

            return new string(chars);
        }
    }

#if !NETSTANDARD2_1_OR_GREATER
    extension<TKey, TValue>(KeyValuePair<TKey, TValue> pair)
    {
        public void Deconstruct(out TKey key, out TValue value)
        {
            key = pair.Key;
            value = pair.Value;
        }
    }

    extension<TKey, TValue>(Dictionary<TKey, TValue> dictionary) where TKey : notnull
    {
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
#endif
}
#endif