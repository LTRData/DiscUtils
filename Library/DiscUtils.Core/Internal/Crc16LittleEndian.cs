using System;

namespace DiscUtils.Internal;

/// <summary>Reflected CRC-16 with polynomial 0x8005 (CRC-16/IBM).</summary>
internal static class Crc16LittleEndian
{
    /// <summary>Updates the raw accumulator with no final XOR.</summary>
    internal static ushort ComputeRaw(ushort initial, ReadOnlySpan<byte> buffer)
    {
        var crc = (uint)initial;
        foreach (var value in buffer)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xa001u : crc >> 1;
            }
        }

        return (ushort)crc;
    }
}