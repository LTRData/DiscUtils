using DiscUtils.Streams;
using System;
using System.Buffers.Binary;
using System.IO;

namespace DiscUtils.Ext;

/// <summary>Linux UTF-8 12.1 NFDICF keys for a single ext directory component.</summary>
internal static class Casefold
{
    internal const int MaxFoldedLength = 255 * 3;

    /// <summary>
    /// Folds at most 255 input bytes into separate storage of at least three times
    /// the input length. A valid name may fold to zero bytes. On malformed UTF-8
    /// or NUL, returns false with zero bytes written and unspecified buffer contents.
    /// </summary>
    internal static bool TryFold(ReadOnlySpan<byte> name, Span<byte> destination, out int written)
    {
        if (name.Length > 255)
        {
            throw new ArgumentOutOfRangeException(nameof(name));
        }

        if (destination.Length < name.Length * 3 || name.Overlaps(destination))
        {
            throw new ArgumentException("Expected separate storage for the maximum expansion.", nameof(destination));
        }

        written = 0;
        var length = 0;
        while (length < name.Length && name[length] < 128)
        {
            if (name[length] == 0)
            {
                return false;
            }

            destination[length] = LowerAscii(name[length]);
            length++;
        }

        if (length == name.Length)
        {
            written = length;
            return true;
        }

        if (!FoldRemaining(name[length..], destination[length..], out var remaining))
        {
            return false;
        }

        written = length + remaining;
        return true;
    }

    private static byte LowerAscii(byte value)
        => value is >= (byte)'A' and <= (byte)'Z' ? (byte)(value + 32) : value;

    private static bool FoldRemaining(ReadOnlySpan<byte> name, Span<byte> destination, out int written)
    {
        written = 0;
        var runStart = 0;
        Span<byte> classes = stackalloc byte[MaxFoldedLength];
        while (!name.IsEmpty)
        {
            var width = Decode(name, out var scalar);
            if (width == 0)
            {
                return false;
            }

            if (scalar < 128)
            {
                destination[written++] = LowerAscii((byte)scalar);
                runStart = written;
            }
            else if (scalar is >= 0xac00 and <= 0xd7a3)
            {
                var syllable = scalar - 0xac00;
                WriteJamo(destination, ref written, 0x1100 + (syllable / 588));
                WriteJamo(destination, ref written, 0x1161 + (syllable / 28 % 21));
                if (syllable % 28 != 0)
                {
                    WriteJamo(destination, ref written, 0x11a7 + (syllable % 28));
                }

                runStart = written;
            }
            else
            {
                if (!Table.TryMap(scalar, out var mapping, out var combining))
                {
                    Append(name[..width], combining, destination, classes, ref written, ref runStart);
                }
                else if (mapping.IsEmpty)
                {
                    // Ignorables disappear but still separate combining sequences.
                    runStart = written;
                }
                else
                {
                    while (!mapping.IsEmpty)
                    {
                        var count = Decode(mapping, out var part);
                        if (count == 0)
                        {
                            throw new InvalidDataException("Invalid Unicode mapping");
                        }

                        Table.TryMap(part, out _, out var partClass);
                        Append(mapping[..count], partClass, destination, classes, ref written, ref runStart);
                        mapping = mapping[count..];
                    }
                }
            }

            name = name[width..];
        }

        return true;
    }

    // Only the bytes in the current combining run need class values. Equal
    // classes retain their original order, including across mapping boundaries.
    private static void Append(ReadOnlySpan<byte> bytes, byte combining, Span<byte> output,
        Span<byte> classes, ref int written, ref int runStart)
    {
        var index = written;
        if (combining == 0)
        {
            runStart = written + bytes.Length;
        }
        else
        {
            while (index > runStart && classes[index - 1] > combining)
            {
                index--;
            }

            if (index < written)
            {
                output[index..written].CopyTo(output[(index + bytes.Length)..]);
                classes[index..written].CopyTo(classes[(index + bytes.Length)..]);
            }

            classes.Slice(index, bytes.Length).Fill(combining);
        }

        bytes.CopyTo(output[index..]);
        written += bytes.Length;
    }

    private static void WriteJamo(Span<byte> output, ref int written, int scalar)
    {
        output[written++] = (byte)(0xe0 | (scalar >> 12));
        output[written++] = (byte)(0x80 | ((scalar >> 6) & 63));
        output[written++] = (byte)(0x80 | (scalar & 63));
    }

    // Return the original byte width so unchanged scalars can be copied verbatim.
    private static int Decode(ReadOnlySpan<byte> bytes, out int scalar)
    {
        var lead = bytes[0];
        scalar = lead;
        if (lead < 128)
        {
            return lead == 0 ? 0 : 1;
        }

        if (lead is < 0xc2 or > 0xf4)
        {
            return 0;
        }

        var width = lead < 0xe0 ? 2 : lead < 0xf0 ? 3 : 4;
        if (bytes.Length < width)
        {
            return 0;
        }

        scalar = lead & (0x7f >> width);
        for (var i = 1; i < width; i++)
        {
            if ((bytes[i] & 0xc0) != 0x80)
            {
                return 0;
            }

            scalar = (scalar << 6) | (bytes[i] & 63);
        }

        return (width == 3 && scalar < 0x800) || (width == 4 && scalar < 0x10000)
            || scalar is >= 0xd800 and <= 0xdfff or > 0x10ffff ? 0 : width;
    }

    private static class Table
    {
        private const int RowSize = 8;
        private static readonly byte[] Data = Load();
        private static readonly int Count = BinaryPrimitives.ReadUInt16LittleEndian(Data);

        private static byte[] Load()
        {
            using var stream = typeof(Casefold).Assembly.GetManifestResourceStream("DiscUtils.Ext.Casefold121.bin")
                ?? throw new InvalidDataException("Missing Unicode 12.1 data");
            return stream.ReadExactly(checked((int)stream.Length));
        }

        // See tools/Generate-ExtCasefold.cs. Locate the last scalar or range
        // start at or below the input. Unmapped marks still carry a class.
        internal static bool TryMap(int scalar, out ReadOnlySpan<byte> mapping, out byte combining)
        {
            var low = 0;
            var high = Count;
            while (low < high)
            {
                var mid = low + ((high - low) / 2);
                if (BinaryPrimitives.ReadInt32LittleEndian(Data.AsSpan(2 + (mid * RowSize))) <= scalar)
                {
                    low = mid + 1;
                }
                else
                {
                    high = mid;
                }
            }

            mapping = default;
            combining = 0;
            if (low > 0)
            {
                var row = Data.AsSpan(2 + ((low - 1) * RowSize), RowSize);
                var start = BinaryPrimitives.ReadInt32LittleEndian(row);
                var offset = BinaryPrimitives.ReadUInt16LittleEndian(row[4..]);
                var length = row[6];
                if (length == byte.MaxValue)
                {
                    if (scalar - start <= offset)
                    {
                        return true;
                    }
                }
                else if (scalar == start)
                {
                    combining = row[7];
                    if (length != 0)
                    {
                        mapping = Data.AsSpan(2 + (Count * RowSize) + offset, length);
                        return true;
                    }
                }
            }

            return false;
        }
    }
}