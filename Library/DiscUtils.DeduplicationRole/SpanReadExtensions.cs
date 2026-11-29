using DiscUtils.Streams;

namespace DiscUtils.DeduplicationRole;

/// <summary>Little-endian reads at an offset of a span.</summary>
internal static class SpanReadExtensions
{
    private const ulong MaxFileTime = 2_650_467_743_999_999_999UL; // 9999-12-31T23:59:59.9999999Z

    extension(ReadOnlySpan<byte> span)
    {
        public ushort U16(int offset) => EndianUtilities.ToUInt16LittleEndian(span.Slice(offset));

        public uint U32(int offset) => EndianUtilities.ToUInt32LittleEndian(span.Slice(offset));

        public ulong U64(int offset) => EndianUtilities.ToUInt64LittleEndian(span.Slice(offset));

        /// <summary>A FILETIME as UTC, clamped to <see cref="DateTime.MaxValue" /> (a damaged value must not throw).</summary>
        public DateTimeOffset FileTime(int offset) => new DateTimeOffset(DateTime.FromFileTimeUtc((long)Math.Min(span.U64(offset), MaxFileTime)), TimeSpan.Zero);
    }
}