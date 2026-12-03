using DiscUtils.DeduplicationRole.Reparse.Enums;
using DiscUtils.Internal;
using DiscUtils.Streams;

namespace DiscUtils.DeduplicationRole.Reparse;

/// <summary>
///     The "RbRp" property block of Data Deduplication reparse data (<see cref="DedupFileEntry" /> property 7, used when its bitmap type is 0): which
///     blocks of the file have been recalled, that is written to after the optimization, so that the file's own data stream holds them. Layout and
///     limits as Windows Server 2025 writes and checks them; every optimized file on the Server 2025 NTFS lab image <c>w2025-dedup</c> has one:
///     <code>
///     0 Version     format version, 1
///     1 BitmapFlag  log2 of the block one bit stands for (12 there); 0 means the volume's default (4096, or a larger cluster size)
///     2 BitmapFlag  tree depth: 0 = property 6 is the only (leaf) page; 1 or 2 = it is the root over pages in an on-disk bitmap
///     3 QWord       id of that on-disk bitmap (0 without one)
///     4 QWord       a per-file number (nonzero)
///     5 Guid        a random id of this bitmap
///     6 Blob        the root page, 4096 bytes: bit n (LSB first) = block n recalled, then a CRC-32 of the first 4092 bytes; absent when nothing is recalled
///     7 BitmapFlag  legacy form only (not written now): property 6 is a plain bitmap of (this &lt;&lt; 16)-byte blocks
///     </code>
///     A leaf page covers 32,736 blocks (about 128 MiB at 4 KiB). This reader handles depth 0 with an explicit block size; the on-disk pages, the
///     default size (which needs the cluster size) and the legacy form are refused. <see cref="Recalled" /> gives the recalled blocks as ranges, read
///     from the file's own stream; every other byte is read from the chunk store, or from the file past the ranges.
/// </summary>
internal sealed record DedupRecallBitmap
{
    private const uint Signature = 0x70526252; // "RbRp"
    private const int VersionIndex = 0;
    private const int BlockShiftIndex = 1;
    private const int DepthIndex = 2;
    private const int BitmapIndex = 6;
    private const int LegacyUnitIndex = 7;
    private const int CrcLength = 4;
    private const uint MaximumShift = 20; // the largest block size Windows accepts

    private readonly ReadOnlyMemory<byte> _bits;

    /// <exception cref="DedupFormatException">The block is malformed or its bitmap fails its CRC-32.</exception>
    /// <exception cref="NotSupportedException">Another version, on-disk bitmap pages, the default block size or the legacy form.</exception>
    public DedupRecallBitmap(ReadOnlyMemory<byte> bytes)
    {
        var block = new DedupPropertyBlock(bytes, Signature, "RbRp");
        var version = block.Get(VersionIndex, DedupPropertyType.Version, 4).Span.U32(0);

        if (version != 1)
        {
            throw new NotSupportedException($"Data Deduplication recall bitmap version {version} is not supported.");
        }

        var depth = block.Get(DepthIndex, DedupPropertyType.BitmapFlag, 4).Span.U32(0);

        if (depth != 0)
        {
            throw new NotSupportedException($"Data Deduplication recall bitmap of depth {depth} (pages in an on-disk bitmap) is not supported.");
        }

        if (block.Has(LegacyUnitIndex) && block.Get(LegacyUnitIndex, DedupPropertyType.BitmapFlag, 4).Span.U32(0) != 0)
        {
            throw new NotSupportedException("Data Deduplication recall bitmap in the legacy form is not supported.");
        }

        BlockShift = block.Get(BlockShiftIndex, DedupPropertyType.BitmapFlag, 4).Span.U32(0);

        if (BlockShift is 0 or > MaximumShift)
        {
            throw new NotSupportedException(BlockShift == 0
                ? "Data Deduplication recall bitmap with the volume's default block size is not supported."
                : $"Data Deduplication recall bitmap with a block size of 2^{BlockShift} bytes is not supported.");
        }

        if (!block.Has(BitmapIndex))
        {
            return;
        }

        // A slice of the reparse data, not a copy: the caller's buffer must stay unchanged while the bitmap is in use.
        var bitmap = block.Get(BitmapIndex, DedupPropertyType.Blob);
        var span = bitmap.Span;

        if (span.Length <= CrcLength || Crc32LittleEndian.Compute(Crc32Algorithm.Common, span[..^CrcLength]) != span.U32(span.Length - CrcLength))
        {
            throw new DedupFormatException("Data Deduplication recall bitmap fails its CRC-32.");
        }

        _bits = bitmap[..^CrcLength];
    }

    /// <summary>Property 1: log2 of the size of the block one bit stands for.</summary>
    public uint BlockShift { get; }

    /// <summary>The size of the block one bit stands for.</summary>
    public long BlockSize => 1L << (int)BlockShift;

    /// <summary>The recalled ranges of a file of <paramref name="length" /> bytes, in order, adjacent blocks merged, the last cut at the file's end.</summary>
    public IEnumerable<StreamExtent> Recalled(long length)
    {
        var bits = Math.Min(_bits.Length * 8L, (length + BlockSize - 1) >> (int)BlockShift);

        for (long bit = 0; bit < bits; bit++)
        {
            if (!IsSet(bit))
            {
                continue;
            }

            var start = bit << (int)BlockShift;

            while (bit + 1 < bits && IsSet(bit + 1))
            {
                bit++;
            }

            yield return new StreamExtent(start, Math.Min(length, (bit + 1) << (int)BlockShift) - start);
        }
    }

    private bool IsSet(long bit) => (_bits.Span[(int)(bit >> 3)] & (1 << (int)(bit & 7))) != 0;
}