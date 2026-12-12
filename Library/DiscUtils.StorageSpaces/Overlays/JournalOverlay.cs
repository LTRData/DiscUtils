using System.Diagnostics.CodeAnalysis;
using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Layout;
using DiscUtils.StorageSpaces.Overlays.Internal;
using DiscUtils.StorageSpaces.Records;
#if !NET8_0_OR_GREATER
using DiscUtils.StorageSpaces.Compat;
#endif

namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>
///     The journal of a space replayed over its home data, as Windows replays it at open (the journal's checkpoints, its forward scan and its
///     bitmap blocks, with each logged write handed to the striping layer of its slab): the logged writes that are newer than home, and for parity the row-valid bitmaps of log 1.
///     <para>
///         Log 0 (the data journal) starts at the newest valid checkpoint: the checkpoint chain is walked back to the base LSN and its
///         elements (at or after base) are added, then the forward scan adds every data record from the newest checkpoint's high LSN. Log 1
///         (parity spaces) is scanned from its base. For each (column, column range) the element with the highest LSN wins. A checkpoint covers
///         only records before its high LSN, so a space whose replay adds no data element reads as its home: <see cref="IsClean" />.
///     </para>
/// </summary>
internal sealed class JournalOverlay
{
    /// <summary>Log 0 region offset when the child is a legacy journal (usage 3) of a mirror space (the DRT copy comes first).</summary>
    public const ulong LegacyMirrorOffset = 0x2000;

    /// <summary>Log 1 length when the write cache is at most <see cref="SmallWriteCache" />.</summary>
    public const ulong ParityLogLength = 0xE000000;

    /// <summary>Largest write cache that gets a fixed-length log 1.</summary>
    public const ulong SmallWriteCache = 0x2000000;

    private readonly JournalLog?[] _logs;
    private readonly Dictionary<ulong, byte[]> _rowBitmaps;
    private readonly Segment[] _segments;

    private readonly SpaceMap _space;
    private JournalEntry? _cachedEntry;
    private (int Log, JournalLsn Lsn, uint HeaderBytes) _cachedKey = (-1, JournalLsn.Invalid, 0);

    private JournalOverlay(SpaceMap space, JournalLog?[] logs, Segment[] segments, Dictionary<ulong, byte[]> rowBitmaps, bool hasValidDataTable, int records)
    {
        _space = space;
        _logs = logs;
        _segments = segments;
        _rowBitmaps = rowBitmaps;
        HasRowBitmaps = hasValidDataTable;
        DataRecords = records;
    }

    /// <summary>Whether the replay adds no logged write: reads of the space equal its home data (apart from row-valid bitmaps).</summary>
    public bool IsClean => _segments.Length == 0;

    /// <summary>Whether reads must zero the rows that the row-valid bitmaps of log 1 mark invalid (no valid-data table takes precedence).</summary>
    public bool HasRowBitmaps => _rowBitmaps.Count != 0 && !field;

    /// <summary>Slabs with a row-valid bitmap from log 1.</summary>
    public int RowBitmapSlabs => _rowBitmaps.Count;

    /// <summary>Data records the forward scans found (logs 0 and 1).</summary>
    public int DataRecords { get; }

    /// <summary>Non-overlapping byte ranges of the space that the journal overrides.</summary>
    public int Segments => _segments.Length;

    /// <summary>Log 0, when the space has a write cache.</summary>
    public JournalLog? DataLog => _logs[0];

    /// <summary>Log 1, for a parity space with a write cache.</summary>
    public JournalLog? ParityLog => _logs[1];

    /// <summary>Loads the journal from a child space read through its first readable copy.</summary>
    /// <param name="child">The journal child (usage 5, or 3).</param>
    /// <param name="space">The layout of the parent space.</param>
    /// <param name="sectorSize">The pool's logical sector size.</param>
    /// <param name="hasValidDataTable">The parent has a valid-data table, which decides row validity instead of the row-valid bitmaps.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="overlay">The overlay.</param>
    public static bool TryLoad(SpaceStream child, SpaceMap space, uint sectorSize, bool hasValidDataTable, ILogger logger,
        [NotNullWhen(true)] out JournalOverlay? overlay)
    {
        ArgumentNullException.ThrowIfNull(child);
        return TryLoad([child], child.Record, space, sectorSize, hasValidDataTable, logger, out overlay);
    }

    /// <summary>
    ///     Loads the journal from each copy of the child, as Windows does (one open journal per copy; for each LSN the first copy with a data
    ///     record wins). False when a log region does not fit, a log does not open, or the replay fails as Windows' would.
    /// </summary>
    /// <param name="copies">One stream per copy of the child (or a single stream over its first readable copy).</param>
    /// <param name="child">The child's record (usage 5, or 3).</param>
    /// <param name="space">The layout of the parent space.</param>
    /// <param name="sectorSize">The pool's logical sector size.</param>
    /// <param name="hasValidDataTable">The parent has a valid-data table.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="overlay">The overlay; without a write cache it is empty.</param>
    public static bool TryLoad(IReadOnlyList<Stream> copies, SpaceRecord child, SpaceMap space, uint sectorSize, bool hasValidDataTable, ILogger logger,
        [NotNullWhen(true)] out JournalOverlay? overlay)
    {
        ArgumentNullException.ThrowIfNull(copies);
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(logger);
        overlay = null;

        if (!TryGetRegions(child, space, logger, out var regions) || !TryGetWindow(space, logger, out var windowBytes))
        {
            return false;
        }

        var logs = new JournalLog?[2];

        foreach (var (index, offset, length) in regions)
        {
            if (!JournalLog.TryOpen(copies, index, offset, length, sectorSize, windowBytes, logger, out logs[index]))
            {
                return false;
            }
        }

        var builder = new Builder(space, logger);
        var rowBitmaps = new Dictionary<ulong, byte[]>();

        if ((logs[0] is { } data && !builder.Reconcile(data, rowBitmaps)) || (logs[1] is { } parity && !builder.Reconcile(parity, rowBitmaps)))
        {
            return false;
        }

        overlay = new JournalOverlay(space, logs, builder.Resolve(), rowBitmaps, hasValidDataTable, builder.Records);
        return true;
    }

    /// <summary>
    ///     Overlays the journal onto <paramref name="buffer" />, which holds the space's home data read at <paramref name="offset" />: rows the
    ///     row-valid bitmaps mark invalid become zeros, then every logged write newer than home is copied in.
    /// </summary>
    /// <exception cref="IOException">A logged write's record cannot be read from any copy of the child.</exception>
    public void Apply(ulong offset, Span<byte> buffer)
    {
        var end = offset + (ulong)buffer.Length;

        if (HasRowBitmaps)
        {
            ZeroInvalidRows(offset, buffer);
        }

        for (var i = FirstSegmentEndingAfter(offset); i < _segments.Length && _segments[i].Start < end; i++)
        {
            ref readonly var segment = ref _segments[i];
            var from = Math.Max(offset, segment.Start);
            var to = Math.Min(end, segment.End);
            var entry = Fetch(segment);

            if (!entry.TryGetPayload(segment.PayloadOffset + (from - segment.Start), to - from, out var payload))
            {
                throw new IOException($"Journal log {segment.Log}: record {segment.Lsn} does not hold the logged bytes at space offset {from}.");
            }

            payload.CopyTo(buffer[(int)(from - offset)..]);
        }
    }

    /// <summary>
    ///     Whether the stripe row holding space offset <paramref name="offset" /> is valid by the row-valid bitmaps of log 1,
    ///     as the parity layout decides it; true when the slab has no bitmap.
    /// </summary>
    public bool IsRowValid(ulong offset)
    {
        var slabStart = offset / _space.SlabSize * _space.SlabSize;

        if (!_rowBitmaps.TryGetValue(slabStart, out var bitmap))
        {
            return true;
        }

        var g = _space.GeometryAt(slabStart);
        var row = (offset - slabStart) / ((ulong)g.DataColumns * g.Interleave);
        return row >= (ulong)bitmap.Length * 8 || BitmapEncoder.IsSet(bitmap, (uint)row);
    }

    private static bool TryGetRegions(SpaceRecord child, SpaceMap space, ILogger logger, out List<(int Index, ulong Offset, ulong Length)> regions)
    {
        // As Windows lays out the journal when it opens it: log 0 is the write cache; log 1 (parity) follows it; log 2 (the stripe-state child) is not read here.
        regions = [];
        var writeCache = SpaceRecord.WriteCacheSize(space.Space.Layout);
        var childSize = SpaceRecord.ProvisionedCapacity(child.Layout);

        if (writeCache == 0)
        {
            return true;
        }

        if (child.Layout.Usage is not (SpaceUsage.CacheLog or SpaceUsage.Journal))
        {
            OverlayLog.JournalGeometryInvalid(logger, $"child usage {child.Layout.Usage} is not a journal");
            return false;
        }

        var mirrorTier = space.TierRegions.Any(t => t.Geometry.Resiliency == ResiliencyType.Mirror);
        var parityTier = space.TierRegions.Any(t => t.Geometry.Resiliency == ResiliencyType.Parity);
        var offset0 = child.Layout.Usage == SpaceUsage.Journal && (mirrorTier || space.Space.Layout.ResiliencyType == ResiliencyType.Mirror) ? LegacyMirrorOffset : 0;
        regions.Add((0, offset0, writeCache));

        if (parityTier || space.Space.Layout.ResiliencyType == ResiliencyType.Parity)
        {
            var offset1 = writeCache + offset0;

            if (writeCache > SmallWriteCache && childSize <= offset1)
            {
                OverlayLog.JournalGeometryInvalid(logger, $"log 1 starts at {offset1}, past the child's {childSize} bytes");
                return false;
            }

            var length1 = writeCache <= SmallWriteCache ? ParityLogLength : childSize - offset1;

            if (length1 < 0x24000000 && writeCache >= 0x40000000)
            {
                OverlayLog.JournalGeometryInvalid(logger, $"log 1 of {length1} bytes is too small for a write cache of {writeCache} bytes");
                return false;
            }

            regions.Add((1, offset1, length1));
        }

        foreach (var (index, offset, length) in regions)
        {
            if (offset + length > childSize)
            {
                OverlayLog.JournalGeometryInvalid(logger, $"log {index} region {offset}+{length} is past the child's {childSize} bytes");
                return false;
            }
        }

        return true;
    }

    private static bool TryGetWindow(SpaceMap space, ILogger logger, out uint windowBytes)
    {
        // The replay at open: the scan buffer of each copy is 2 × (interleave × parity columns + 1 MiB), with the overflow checks Windows
        // makes when the feature that adds them is on.
        windowBytes = 0;
        ulong unit = space.Space.Layout.Interleave;

        if (space.Space.Layout.ResiliencyType == ResiliencyType.Parity)
        {
            unit *= space.Base.Columns - space.Base.DataColumns;
        }

        var bytes = 2 * (unit + 0x100000);

        if (unit > uint.MaxValue || bytes > uint.MaxValue)
        {
            OverlayLog.JournalGeometryInvalid(logger, $"scan buffer of {bytes} bytes");
            return false;
        }

        windowBytes = (uint)bytes;
        return true;
    }

    private int FirstSegmentEndingAfter(ulong offset)
    {
        int low = 0, high = _segments.Length;

        while (low < high)
        {
            var mid = (low + high) >>> 1;

            if (_segments[mid].End <= offset)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        return low;
    }

    private JournalEntry Fetch(in Segment segment)
    {
        var key = (segment.Log, segment.Lsn, segment.HeaderBytes);

        if (_cachedEntry is not null && _cachedKey == key)
        {
            return _cachedEntry;
        }

        if (!_logs[segment.Log]!.TryRead(segment.Lsn, segment.HeaderBytes, out var entry))
        {
            throw new IOException($"Journal log {segment.Log}: record {segment.Lsn} cannot be read from any copy.");
        }

        _cachedKey = key;
        _cachedEntry = entry;
        return entry;
    }

    private void ZeroInvalidRows(ulong offset, Span<byte> buffer)
    {
        var end = offset + (ulong)buffer.Length;
        var position = offset;

        while (position < end)
        {
            var slabStart = position / _space.SlabSize * _space.SlabSize;
            var slabEnd = Math.Min(end, slabStart + _space.SlabSize);

            if (!_rowBitmaps.TryGetValue(slabStart, out var bitmap))
            {
                position = slabEnd;
                continue;
            }

            var g = _space.GeometryAt(slabStart);
            var rowBytes = (ulong)g.DataColumns * g.Interleave;

            while (position < slabEnd)
            {
                var row = (position - slabStart) / rowBytes;
                var rowEnd = Math.Min(slabEnd, slabStart + ((row + 1) * rowBytes));

                if (row < (ulong)bitmap.Length * 8 && !BitmapEncoder.IsSet(bitmap, (uint)row))
                {
                    buffer[(int)(position - offset)..(int)(rowEnd - offset)].Clear();
                }

                position = rowEnd;
            }
        }
    }

    /// <summary>A byte range of the space that one logged write overrides (after newest-wins resolution).</summary>
    private readonly record struct Segment(ulong Start, ulong Length, int Log, JournalLsn Lsn, uint HeaderBytes, ulong PayloadOffset)
    {
        public ulong End => Start + Length;
    }

    /// <summary>A piece of a logged write inside one interleave unit, in the order Windows adds it.</summary>
    private readonly record struct Piece(ulong Start, ulong Length, int Log, JournalLsn Lsn, uint HeaderBytes, ulong PayloadOffset, int Order);

    /// <summary>Reconciles the logs into pieces (the replay at open).</summary>
    private sealed class Builder(SpaceMap space, ILogger logger)
    {
        private readonly List<Piece> _pieces = [];
        private int _order;

        public int Records { get; private set; }

        public bool Reconcile(JournalLog log, Dictionary<ulong, byte[]> rowBitmaps)
        {
            var baseLsn = log.Control.BaseLsn;
            var start = baseLsn;
            var checkpoint = JournalLsn.Null;

            if (log.Index == 0)
            {
                (start, checkpoint) = ReconcileCheckpoints(log, baseLsn);
            }

            OverlayLog.JournalScan(logger, log.Index, start);
            var lsn = start;
            var records = 0;
            int elements;
            var bitmapLsn = JournalLsn.Null;
            JournalBitmapHeader bitmapHeader = default;
            Span<byte> headerData = stackalloc byte[JournalElement.CheckpointSize];

            while (true)
            {
                JournalEntry? entry = null;
                var dataNext = JournalLsn.Invalid;
                var skipNext = JournalLsn.Invalid;

                for (var copy = 0; copy < log.CopyCount; copy++)
                {
                    var result = log.Scan(copy, lsn, out var found, out var next);

                    if (result == JournalScanResult.Data)
                    {
                        entry = found;
                        dataNext = next;
                        break;
                    }

                    if (result == JournalScanResult.Skip && next < skipNext)
                    {
                        skipNext = next;
                    }
                }

                var advance = entry is not null ? dataNext : skipNext;

                if (advance == JournalLsn.Invalid || advance <= lsn)
                {
                    break;
                }

                if (entry is not null)
                {
                    records++;
                    entry.CopyHeaderData(headerData);
                    var kind = (JournalRecordKind)headerData[0];
                    var flags = (JournalRecordFlags)headerData[1];

                    switch (kind)
                    {
                        case JournalRecordKind.Data or JournalRecordKind.Parity or JournalRecordKind.DataColumn:
                            if (!AddElement(new JournalElement(headerData[..JournalElement.RecordSize]), lsn, log.Index))
                            {
                                return false;
                            }

                            break;
                        case JournalRecordKind.Bitmap:
                            bitmapLsn = lsn;
                            bitmapHeader = new JournalBitmapHeader(headerData[..JournalBitmapHeader.Size]);
                            break;
                        default:
                            if (!flags.HasFlag(JournalRecordFlags.Checkpoint))
                            {
                                OverlayLog.JournalRecordUnknown(logger, log.Index, lsn, kind);
                                return false;
                            }

                            break;
                    }
                }

                lsn = advance;
            }

            OverlayLog.JournalEnded(logger, log.Index, lsn, records, _pieces.Count - elements);
            Records += records;

            if (log.Index == 0 && lsn < checkpoint)
            {
                OverlayLog.JournalEndsBeforeCheckpoint(logger, lsn, checkpoint);
                return false;
            }

            if (log.Index == 1)
            {
                if (bitmapLsn == JournalLsn.Null)
                    // Windows' check whether a log has advanced: a parity log whose base LSN (from the chosen control area) has moved
                    // past the first data LSN must hold a bitmap record.
                {
                    return log.Control.BaseLsn.Value <= log.FirstOffset;
                }

                return ReadBitmaps(log, bitmapLsn, bitmapHeader, rowBitmaps);
            }

            return true;
        }

        public Segment[] Resolve()
        {
            // The newest LSN wins (an equal LSN: the one added later). Walk newest first and keep only what is not covered yet.
            _pieces.Sort(static (a, b) => b.Lsn != a.Lsn ? b.Lsn.CompareTo(a.Lsn) : b.Order.CompareTo(a.Order));
            var segments = new List<Segment>();

            foreach (var piece in _pieces)
            {
                var position = piece.Start;
                var end = piece.Start + piece.Length;
                var index = FirstEndingAfter(segments, position);

                while (position < end)
                {
                    var next = index < segments.Count ? segments[index] : default;
                    var gapEnd = index < segments.Count ? Math.Min(end, next.Start) : end;

                    if (gapEnd > position)
                    {
                        segments.Insert(index++, new Segment(position, gapEnd - position, piece.Log, piece.Lsn, piece.HeaderBytes,
                            piece.PayloadOffset + (position - piece.Start)));

                        position = gapEnd;
                    }

                    if (index < segments.Count && position < end)
                    {
                        position = Math.Max(position, segments[index].End);
                        index++;
                    }
                }
            }

            return [.. segments];
        }

        private static int FirstEndingAfter(List<Segment> segments, ulong offset)
        {
            int low = 0, high = segments.Count;

            while (low < high)
            {
                var mid = (low + high) >>> 1;

                if (segments[mid].End <= offset)
                {
                    low = mid + 1;
                }
                else
                {
                    high = mid;
                }
            }

            return low;
        }

        private (JournalLsn Start, JournalLsn Checkpoint) ReconcileCheckpoints(JournalLog log, JournalLsn baseLsn)
        {
            // The replay at open: walk the chain from the newest checkpoint; when it fails, drop its elements and walk again from the
            // previous one; after a second failure replay from base.
            var host = log.Control.HostInfo;
            var pointer = host.Newest;

            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (TryWalkCheckpoints(log, pointer, baseLsn, out var start))
                {
                    return (start, pointer.Lsn);
                }

                _pieces.Clear();
                pointer = attempt == 0 ? host.Previous : default;
            }

            return (baseLsn, JournalLsn.Null);
        }

        private bool TryWalkCheckpoints(JournalLog log, JournalCheckpointPointer pointer, JournalLsn baseLsn, out JournalLsn start)
        {
            // The checkpoint replay: each checkpoint adds its elements at or after base, then points to the previous one.
            var firstHigh = JournalLsn.Null;
            Span<byte> headerData = stackalloc byte[JournalCheckpointHeader.Size];

            while (true)
            {
                if (pointer.Lsn < baseLsn)
                {
                    start = firstHigh != JournalLsn.Null ? firstHigh : baseLsn;
                    return true;
                }

                start = baseLsn;

                if (!log.TryRead(pointer.Lsn, pointer.HeaderBytes, out var entry))
                {
                    OverlayLog.CheckpointInvalid(logger, pointer.Lsn, "not readable");
                    return false;
                }

                entry.CopyHeaderData(headerData);
                var header = new JournalCheckpointHeader(headerData);

                if (header.Kind != JournalRecordKind.Checkpoint || header.PayloadLength != pointer.Length ||
                    (ulong)JournalElement.CheckpointSize * header.ElementCount > pointer.Length)
                {
                    OverlayLog.CheckpointInvalid(logger, pointer.Lsn, "not a checkpoint of the expected length");
                    return false;
                }

                if (header.Previous.Lsn >= pointer.Lsn)
                {
                    OverlayLog.CheckpointInvalid(logger, pointer.Lsn, $"previous checkpoint {header.Previous.Lsn} is not older");
                    return false;
                }

                if (!entry.TryGetPayload(0, pointer.Length, out var payload))
                {
                    OverlayLog.CheckpointInvalid(logger, pointer.Lsn, "payload does not decode");
                    return false;
                }

                OverlayLog.CheckpointLoaded(logger, pointer.Lsn, header.ElementCount, header.LowLsn, header.HighLsn, header.Previous.Lsn);

                for (var i = 0; i < (int)header.ElementCount; i++)
                {
                    var element = new JournalElement(payload.Slice(i * JournalElement.CheckpointSize, JournalElement.CheckpointSize));

                    if (element.Lsn >= baseLsn && !AddElement(element, element.Lsn, log.Index))
                    {
                        return false;
                    }
                }

                if (firstHigh == JournalLsn.Null && header.HighLsn >= baseLsn)
                {
                    firstHigh = header.HighLsn;
                }

                pointer = header.Previous;
            }
        }

        private bool AddElement(JournalElement element, JournalLsn lsn, int logIndex)
        {
            // As the striping layer adds a logged write: on the slab holding the element's slab start field (+0x18); the data starts at
            // that field − slab start in the record's payload.
            var slabSize = space.SlabSize;
            var slabStart = element.SlabStart / slabSize * slabSize;

            if (slabStart >= SpaceRecord.ProvisionedCapacity(space.Space.Layout) || !space.TryGetExtent(0, 0, slabStart, out _, out _))
            {
                OverlayLog.JournalElementDropped(logger, lsn, "no allocated slab", element.SlabStart, element.Column);
                return true;
            }

            if (element.Kind == JournalRecordKind.Parity)
                // Journaled parity is replayed to home; it changes no data byte.
            {
                return true;
            }

            var g = space.GeometryAt(slabStart);
            var column = element.Kind == JournalRecordKind.Data ? element.Column / Math.Max(1u, g.Copies) : element.Column;

            if (column >= g.Columns)
            {
                OverlayLog.JournalElementDropped(logger, lsn, "column out of range", element.SlabStart, element.Column);
                return false;
            }

            var parity = g.Resiliency == ResiliencyType.Parity;
            var p = g.Columns - g.DataColumns;
            var mask = (ulong)g.Interleave - 1;
            var payloadBase = element.SlabStart - slabStart;
            var columnOffset = element.ColumnOffset;
            ulong done = 0;

            while (done < element.Length)
            {
                var inner = columnOffset & mask;
                var chunk = Math.Min(element.Length - done, g.Interleave - inner);
                var row = columnOffset >> g.Shift;
                ulong unit;
                var data = true;

                if (parity)
                {
                    // As the parity layout maps a column back to a virtual offset: undo the rotation; a parity column holds no data.
                    var logical = g.Rotated ? (column + (row * p)) % g.Columns : column;
                    data = logical < g.DataColumns;
                    unit = logical + (row * g.DataColumns);
                }
                else
                {
                    unit = column + (g.Columns * row);
                }

                var objectOffset = (unit << g.Shift) + inner;

                if (data && objectOffset + chunk <= slabSize)
                {
                    _pieces.Add(new Piece(slabStart + objectOffset, chunk, logIndex, lsn, element.HeaderBytes, payloadBase + done, _order++));
                }

                columnOffset += chunk;
                done += chunk;
            }

            return true;
        }

        private bool ReadBitmaps(JournalLog log, JournalLsn lsn, JournalBitmapHeader header, Dictionary<ulong, byte[]> rowBitmaps)
        {
            // The journal's bitmap blocks: each block goes to the parity layout of the slab it names; a block for no slab is ignored, one
            // that does not decode fails the replay.
            if (header.PayloadLength == 0)
            {
                return true;
            }

            if (!log.TryRead(lsn, header.HeaderBytes, out var entry) || !entry.TryGetPayload(0, header.PayloadLength, out var payload))
            {
                OverlayLog.RowBitmapsInvalid(logger, lsn);
                return false;
            }

            for (var i = 0u; i < header.Count; i++)
            {
                if (!JournalBitmapBlock.TryParse(payload, out var block))
                {
                    OverlayLog.RowBitmapsInvalid(logger, lsn);
                    return false;
                }

                var slabStart = block.SlabStart;
                OverlayLog.RowBitmapBlock(logger, slabStart, block.Encoding, block.Length);

                if (slabStart % space.SlabSize == 0 && slabStart < SpaceRecord.ProvisionedCapacity(space.Space.Layout) && space.TryGetExtent(0, 0, slabStart, out _, out _) &&
                    space.GeometryAt(slabStart) is { Resiliency: ResiliencyType.Parity } g)
                {
                    var bits = (uint)(g.AllocationSize >> g.Shift);
                    var bitmap = new byte[BitmapEncoder.BufferSize(bits)];

                    if (!BitmapEncoder.TryDecode(block.Encoding, block.Data, bitmap, bits))
                    {
                        OverlayLog.RowBitmapsInvalid(logger, lsn);
                        return false;
                    }

                    rowBitmaps[slabStart] = bitmap;
                }

                payload = payload[Math.Min(block.Stride, payload.Length)..];
            }

            OverlayLog.RowBitmapsLoaded(logger, rowBitmaps.Count, lsn);
            return true;
        }
    }
}