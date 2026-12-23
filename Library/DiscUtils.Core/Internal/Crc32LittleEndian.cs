//
// Copyright (c) 2008-2011, Kenneth Bell
//
// Permission is hereby granted, free of charge, to any person obtaining a
// copy of this software and associated documentation files (the "Software"),
// to deal in the Software without restriction, including without limitation
// the rights to use, copy, modify, merge, publish, distribute, sublicense,
// and/or sell copies of the Software, and to permit persons to whom the
// Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.
//

using System;
using System.Collections.Immutable;
#if NET8_0_OR_GREATER
using System.Numerics;
using System.Runtime.InteropServices;
#endif

namespace DiscUtils.Internal;

/// <summary>
/// Calculates CRC32 of buffers.
/// </summary>
internal sealed class Crc32LittleEndian : Crc32
{
    private static readonly ImmutableArray<ImmutableArray<uint>> Tables;

    static Crc32LittleEndian()
    {
        var tables = new ImmutableArray<uint>[4];

        tables[(int)Crc32Algorithm.Common] = CalcTable(0xEDB88320);
        tables[(int)Crc32Algorithm.Castagnoli] = CalcTable(0x82F63B78);
        tables[(int)Crc32Algorithm.Koopman] = CalcTable(0xEB31D82E);
        tables[(int)Crc32Algorithm.Aeronautical] = CalcTable(0xD5828281);

        Tables = tables.ToImmutableArray();
    }

    public Crc32LittleEndian(Crc32Algorithm algorithm)
        : base(Tables[(int)algorithm]) { }

    public static uint Compute(Crc32Algorithm algorithm, byte[] buffer, int offset, int count)
    {
        return Process(Tables[(int)algorithm], 0xFFFFFFFF, buffer.AsSpan(offset, count)) ^ 0xFFFFFFFF;
    }

    public static uint Compute(Crc32Algorithm algorithm, ReadOnlySpan<byte> buffer)
    {
        return Process(Tables[(int)algorithm], 0xFFFFFFFF, buffer) ^ 0xFFFFFFFF;
    }

    /// <summary>
    /// Updates an uncomplemented CRC accumulator using the supplied initial state.
    /// The returned state can be passed directly to another call for incremental checksums.
    /// </summary>
    internal static uint ComputeRaw(Crc32Algorithm algorithm, uint initial, ReadOnlySpan<byte> buffer)
    {
#if NET8_0_OR_GREATER
        // CRC32C consumes the least significant byte first. Use native words
        // only on little-endian hosts, retaining the byte table elsewhere.
        if (algorithm == Crc32Algorithm.Castagnoli && BitConverter.IsLittleEndian)
        {
            var words = MemoryMarshal.Cast<byte, ulong>(buffer);
            foreach (var word in words)
            {
                initial = BitOperations.Crc32C(initial, word);
            }

            foreach (var value in buffer[(words.Length * sizeof(ulong))..])
            {
                initial = BitOperations.Crc32C(initial, value);
            }

            return initial;
        }
#endif
        return Process(Tables[(int)algorithm], initial, buffer);
    }

    public override void Process(ReadOnlySpan<byte> buffer)
    {
        _value = Process(Table, _value, buffer);
    }

    private static ImmutableArray<uint> CalcTable(uint polynomial)
    {
        Span<uint> table = stackalloc uint[256];

        for (uint i = 0; i <= 255; ++i)
        {
            var crc = i;

            for (var j = 8; j > 0; --j)
            {
                if ((crc & 1) != 0)
                {
                    crc = (crc >> 1) ^ polynomial;
                }
                else
                {
                    crc >>= 1;
                }
            }

            table[(int)i] = crc;
        }

        return table.ToImmutableArray();
    }

    private static uint Process(ImmutableArray<uint> table, uint accumulator, ReadOnlySpan<byte> buffer)
    {
        var value = accumulator;

        for (var i = 0; i < buffer.Length; ++i)
        {
            var b = buffer[i];

            var temp1 = (value >> 8) & 0x00FFFFFF;
            var temp2 = table[(int)((value ^ b) & 0xFF)];
            value = temp1 ^ temp2;
        }

        return value;
    }
}