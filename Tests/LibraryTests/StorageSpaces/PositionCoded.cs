using System;
using System.Buffers.Binary;
using System.Globalization;

namespace LibraryTests.StorageSpaces;

/// <summary>
///     The position-coded content the Test-Fixtures Storage Spaces dataset writes to every space (its <c>LabFixtures.Common/Content/PositionCoded.cs</c>).
///     Each 512-byte unit, little-endian: +0 "SPFXUNIT", +8 u32 seed,
///     +12 u32 space index, +16 u64 the unit's own byte offset, +24 its complement, +32 60 u64 words of xorshift64 (13, 7, 17) started from a
///     splitmix64 of (seed, space, offset). A reader that maps an offset wrongly reads the offset it really reached.
/// </summary>
internal static class PositionCoded
{
    public const int UnitSize = 512;

    private static ReadOnlySpan<byte> Magic => "SPFXUNIT"u8;

    /// <summary>Whether <paramref name="unit" /> is the unit of <paramref name="seed" />, <paramref name="space" /> and <paramref name="offset" />.</summary>
    public static bool Matches(ReadOnlySpan<byte> unit, uint seed, uint space, ulong offset) =>
        TryDecode(unit, out var s, out var p, out var o) && s == seed && p == space && o == offset;

    /// <summary>Decodes a unit: true when magic, complement and the whole word stream are right.</summary>
    public static bool TryDecode(ReadOnlySpan<byte> unit, out uint seed, out uint space, out ulong offset)
    {
        seed = 0;
        space = 0;
        offset = 0;

        if (unit.Length < UnitSize || !unit.Slice(0, 8).SequenceEqual(Magic))
        {
            return false;
        }

        seed = BinaryPrimitives.ReadUInt32LittleEndian(unit.Slice(8));
        space = BinaryPrimitives.ReadUInt32LittleEndian(unit.Slice(12));
        offset = BinaryPrimitives.ReadUInt64LittleEndian(unit.Slice(16));

        if (BinaryPrimitives.ReadUInt64LittleEndian(unit.Slice(24)) != ~offset)
        {
            return false;
        }

        var state = Start(seed, space, offset);

        for (var at = 32; at < UnitSize; at += 8)
        {
            state = Next(state);

            if (BinaryPrimitives.ReadUInt64LittleEndian(unit.Slice(at)) != state)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Writes the unit of (seed, space, offset): for tests that need coded content without the dataset.</summary>
    public static void Write(Span<byte> unit, uint seed, uint space, ulong offset)
    {
        Magic.CopyTo(unit);
        BinaryPrimitives.WriteUInt32LittleEndian(unit.Slice(8), seed);
        BinaryPrimitives.WriteUInt32LittleEndian(unit.Slice(12), space);
        BinaryPrimitives.WriteUInt64LittleEndian(unit.Slice(16), offset);
        BinaryPrimitives.WriteUInt64LittleEndian(unit.Slice(24), ~offset);
        var state = Start(seed, space, offset);

        for (var at = 32; at < UnitSize; at += 8)
        {
            state = Next(state);
            BinaryPrimitives.WriteUInt64LittleEndian(unit.Slice(at), state);
        }
    }

    /// <summary>What a unit holds, for failure messages.</summary>
    public static string Describe(ReadOnlySpan<byte> unit)
    {
        if (TryDecode(unit, out var seed, out var space, out var offset))
        {
            return string.Format(CultureInfo.InvariantCulture, "the unit of seed {0}, space {1}, offset 0x{2:X}", seed, space, offset);
        }

        foreach (var b in unit)
        {
            if (b != 0)
            {
                return "bytes that are not a coded unit";
            }
        }

        return "zeros";
    }

    // splitmix64 of the three inputs, never 0 (xorshift64 would stay at 0).
    private static ulong Start(uint seed, uint space, ulong offset)
    {
        var z = (((ulong)seed << 32) | space) ^ unchecked(offset * 0x9E3779B97F4A7C15UL);
        z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
        z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
        z ^= z >> 31;
        return z == 0 ? 0x9E3779B97F4A7C15UL : z;
    }

    private static ulong Next(ulong x)
    {
        x ^= x << 13;
        x ^= x >> 7;
        x ^= x << 17;
        return x;
    }
}