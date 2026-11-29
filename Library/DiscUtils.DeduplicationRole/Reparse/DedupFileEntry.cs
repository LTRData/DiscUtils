using DiscUtils.DeduplicationRole.Reparse.Enums;
using DiscUtils.Streams;

namespace DiscUtils.DeduplicationRole.Reparse;

/// <summary>
///     The "FeRp" property block of Data Deduplication reparse data (<see cref="DedupPropertyBlock" />). Properties by index, as in the open-source
///     readers and on the lab image <c>w2025-dedup</c>:
///     <code>
///     0 Version     revision (1)
///     1 Version     flags (0)
///     2 Guid        chunk store id (the folder {GUID}.ddp)
///     3 FileTime    when the file was optimized
///     4 QWord       file size
///     5 Id          (0)
///     6 BitmapFlag  bitmap type (<see cref="DedupBitmapType" />: 0 on the Server 2025 NTFS lab files, 2 on the ReFS ones)
///     7 Blob        "RbRp" (<see cref="DedupRecallBitmap" />), read for bitmap type 0 only
///     8 Blob        "DdRp" (<see cref="DedupDataBlock" />)
///     </code>
///     Windows Server 2025 also requires version 1 and refuses flags other than bits 0 and 1 (their meaning is not known); this reader does not
///     check those two.
/// </summary>
internal sealed record DedupFileEntry
{
    private const uint Signature = 0x70526546; // "FeRp"
    private const int StoreIdIndex = 2;
    private const int OptimizedIndex = 3;
    private const int FileSizeIndex = 4;
    private const int BitmapTypeIndex = 6;
    private const int RecallBitmapIndex = 7;
    private const int DataIndex = 8;

    public DedupFileEntry(ReadOnlyMemory<byte> bytes)
    {
        var block = new DedupPropertyBlock(bytes, Signature, "FeRp");
        StoreId = EndianUtilities.ToGuidLittleEndian(block.Get(StoreIdIndex, DedupPropertyType.Guid, 16).Span);
        Optimized = block.Get(OptimizedIndex, DedupPropertyType.FileTime, 8).Span.FileTime(0);
        FileSize = block.Get(FileSizeIndex, DedupPropertyType.QWord, 8).Span.U64(0);
        BitmapType = (DedupBitmapType)block.Get(BitmapTypeIndex, DedupPropertyType.BitmapFlag, 4).Span.U32(0);
        RecallBitmap = BitmapType switch
        {
            // As Windows does: the RbRp bitmap is used only for type 0; for type 2 the stub's own allocation tells the recalled ranges.
            DedupBitmapType.Normal => block.Has(RecallBitmapIndex) ? new DedupRecallBitmap(block.Get(RecallBitmapIndex, DedupPropertyType.Blob)) : null,
            DedupBitmapType.FileSystem => null,
            _ => throw new NotSupportedException($"Data Deduplication bitmap type {(uint)BitmapType} is not supported (Windows refuses it too).")
        };

        Data = new DedupDataBlock(block.Get(DataIndex, DedupPropertyType.Blob));
    }

    /// <summary>The chunk store (the folder <c>System Volume Information\Dedup\ChunkStore\{GUID}.ddp</c>).</summary>
    public Guid StoreId { get; }

    public DateTimeOffset Optimized { get; }

    public ulong FileSize { get; }

    public DedupBitmapType BitmapType { get; }

    /// <summary>Which blocks were recalled since the optimization (bitmap type 0 with an RbRp block), or null to take the stub's own ranges.</summary>
    public DedupRecallBitmap? RecallBitmap { get; }

    public DedupDataBlock Data { get; }
}