using System;
using System.Runtime.CompilerServices;
using DiscUtils.Streams;

namespace DiscUtils.Internal;

/// <summary>Offset-based little-endian readers for ReFS and Windows Data Deduplication, built on <see cref="EndianUtilities" />.</summary>
internal static class SpanReadExtensions
{
    private const ulong MaxFileTime = 2_650_467_743_999_999_999UL; // 9999-12-31T23:59:59.9999999Z

    extension(ReadOnlySpan<byte> span)
    {
        /// <summary>Reads an unsigned 16-bit field at a byte offset.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ushort U16(int offset) => EndianUtilities.ToUInt16LittleEndian(span.Slice(offset));

        /// <summary>Reads an unsigned 32-bit field at a byte offset.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint U32(int offset) => EndianUtilities.ToUInt32LittleEndian(span.Slice(offset));

        /// <summary>Reads an unsigned 64-bit field at a byte offset.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ulong U64(int offset) => EndianUtilities.ToUInt64LittleEndian(span.Slice(offset));

        /// <summary>Reads a UTC FILETIME in 100 ns ticks since 1601 and clamps out-of-range values.</summary>
        public DateTimeOffset FileTime(int offset) => new DateTimeOffset(DateTime.FromFileTimeUtc((long)Math.Min(span.U64(offset), MaxFileTime)), TimeSpan.Zero);
    }
}
