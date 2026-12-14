using System.Diagnostics.CodeAnalysis;
using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Overlays.Internal;
using DiscUtils.StorageSpaces.Records;
using LTRData.Extensions.Compatibility;
#if !NET8_0_OR_GREATER
using DiscUtils.StorageSpaces.Compat;
#endif

namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>
///     The write-back cache of a space (child usage 11): lines in the cache child that hold newer sectors of the space. A
///     set bit of a data line is read from the cache, as Windows' reads do; parity lines (RAID5 write-hole backups) are never read for
///     data. Loaded as Windows loads the cache at open: the newer checkpoint (a full snapshot of the lines), then the slots in ring order with a strictly increasing sequence. The
///     child stream must stay open.
/// </summary>
internal sealed class WriteBackCache
{
    private readonly uint _bits;
    private readonly Stream _child;
    private readonly Dictionary<ulong, Line> _lines = [];
    private readonly Dictionary<ulong, Line> _parityLines = [];
    private readonly uint _sectorSize;
    private readonly ulong _spaceSize;
    private readonly HashSet<uint> _usedIndices = [];

    private WriteBackCache(Stream child, WriteBackCacheHeader header, uint sectorSize, ulong spaceSize)
    {
        _child = child;
        _sectorSize = sectorSize;
        _spaceSize = spaceSize;
        _bits = header.BitsPerLine(sectorSize);
        Header = header;
    }

    /// <summary>The SPCACHE header.</summary>
    public WriteBackCacheHeader Header { get; }

    /// <summary>
    ///     The cache's dirty state after reconcile: the checkpoint's <see cref="CheckpointFlags.Unclean" /> bit, replaced by each later
    ///     state-marker slot. Clear after a clean shutdown; set when the cache was in use at a crash.
    /// </summary>
    public DirtyStateFlags DirtyState { get; private set; }

    /// <summary>
    ///     Whether the cache was shut down cleanly (<see cref="DirtyState" /> clear). Lines may still hold data a clean shutdown left in the
    ///     cache, so <see cref="Apply" /> is needed either way; it does nothing when <see cref="LineCount" /> is 0.
    /// </summary>
    public bool IsClean => !DirtyState.HasFlag(DirtyStateFlags.Unclean);

    /// <summary>Data lines: lines whose set bits are read from the cache.</summary>
    public int LineCount => _lines.Count;

    /// <summary>Parity lines (RAID5 write-hole backups; not read for data).</summary>
    public int ParityLineCount => _parityLines.Count;

    /// <summary>Sequence of the checkpoint the cache was loaded from (0 without one).</summary>
    public ulong CheckpointSequence { get; private set; }

    /// <summary>Slots applied after the checkpoint.</summary>
    public int SlotsApplied { get; private set; }

    /// <summary>The newest sequence applied (the checkpoint's or the last slot's).</summary>
    public ulong LastSequence { get; private set; }

    /// <summary>
    ///     Loads the cache from the <see cref="SpaceUsage.CacheLines" /> child of <paramref name="parent" />. Fails when the header, layout, newer
    ///     checkpoint or a line entry is invalid, or a parity line has no data line, as Windows does when it opens the cache.
    /// </summary>
    public static bool TryLoad(SpaceStream child, PoolRecord pool, SpaceRecord parent, ILogger logger, [NotNullWhen(true)] out WriteBackCache? cache)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(parent);
        return TryLoad(child, parent.Layout.VirtualDiskId, SpaceRecord.ProvisionedCapacity(parent.Layout), pool.Layout.LogicalSectorSize, logger, out cache);
    }

    /// <summary>Loads the cache from <paramref name="child" />, whose units carry <paramref name="deviceId" />.</summary>
    /// <param name="child">The child space's bytes; kept for <see cref="Apply" />.</param>
    /// <param name="deviceId">The parent's virtual disk GUID.</param>
    /// <param name="spaceSize">The parent's size; a line beyond it is invalid.</param>
    /// <param name="sectorSize">The pool's logical sector size: the unit of the child's reads and of a line bitmap bit.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="cache">The cache.</param>
    internal static bool TryLoad(Stream child, Guid deviceId, ulong spaceSize, uint sectorSize, ILogger logger, [NotNullWhen(true)] out WriteBackCache? cache)
    {
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(logger);
        cache = null;

        if (!SlotLog.TryOpen(child, SlotUnitHeader.CacheSignature, deviceId, sectorSize, "SPCACHE", logger, b => new WriteBackCacheHeader(b),
                out var header, out var log))
        {
            return false;
        }

        var length = (ulong)child.Length;

        if (!header.IsValid(sectorSize) || header.LineBase > length || (ulong)header.LineCount * header.LineSize > length - header.LineBase)
        {
            CacheLog.LayoutInvalid(logger, log.Kind, header.SlotsOffset, header.SlotSize, header.SlotCount, header.CheckpointOffset, header.CheckpointAreaSize);
            return false;
        }

        var loaded = new WriteBackCache(child, header, sectorSize, spaceSize);

        if (!log.TryReadCheckpoint(out var checkpoint))
        {
            return false;
        }

        if (log.Checkpoint is { } cp)
        {
            loaded.DirtyState = cp.Flags.HasFlag(CheckpointFlags.Unclean) ? DirtyStateFlags.Unclean : DirtyStateFlags.None;
            var cursor = cp.EntriesOffset;

            for (uint i = 0; i < cp.EntryCount; i++)
            {
                if (!loaded.TryApply(checkpoint.AsSpan((int)cursor, (int)(cp.TotalSize - cursor)), logger, out var size))
                {
                    CacheLog.EntryInvalid(logger, log.Kind, i, "the checkpoint");
                    return false;
                }

                cursor += size;
            }
        }

        var ring = log.Slots();

        while (ring.TryGetNext(out var slot, out var bytes))
        {
            if (slot.Flags.HasFlag(SlotFlags.StateMarker))
            {
                loaded.DirtyState = slot.DirtyState & DirtyStateFlags.Unclean;
                continue;
            }

            var cursor = SlotHeader.EntriesOffset;

            for (uint i = 0; i < slot.EntryCount; i++)
            {
                if (!loaded.TryApply(bytes[cursor..], logger, out var size))
                {
                    CacheLog.EntryInvalid(logger, log.Kind, i, $"slot {ring.Index}");
                    return false;
                }

                cursor += (int)size;
            }
        }

        // Every parity line backs up a data line at the same home (checked in the cache's replay at open).
        foreach (var parity in loaded._parityLines.Values)
        {
            if (!loaded._lines.ContainsKey(parity.HomeOffset / header.LineSize))
            {
                CacheLog.ParityLineOrphan(logger, parity.HomeOffset);
                return false;
            }
        }

        loaded.CheckpointSequence = log.Checkpoint?.Unit.Sequence ?? 0;
        loaded.SlotsApplied = log.SlotsAccepted;
        loaded.LastSequence = log.LastSequence;
        CacheLog.CacheLoaded(logger, deviceId, loaded.LineCount, loaded.ParityLineCount, header.LineSize, loaded.SlotsApplied,
            loaded.IsClean ? "clean" : "unclean");

        cache = loaded;
        return true;
    }

    /// <summary>
    ///     Applies one line entry as Windows decodes a cache line entry: index <see cref="WriteBackCacheLineEntry.FreedIndex" /> frees the line;
    ///     a new line needs a free index below the line count; an existing line must keep its index; the entry's bitmap replaces the line's.
    ///     Data and parity lines are separate lines that share the index space.
    /// </summary>
    private bool TryApply(ReadOnlySpan<byte> remaining, ILogger logger, out uint size)
    {
        size = 0;

        if (!WriteBackCacheLineEntry.TryCreate(remaining, out var entry) || entry.HomeOffset >= _spaceSize)
        {
            return false;
        }

        size = entry.EntrySize;
        var lines = entry.IsParity ? _parityLines : _lines;
        var number = entry.HomeOffset / Header.LineSize;
        lines.TryGetValue(number, out var line);

        if (entry.LineIndex == WriteBackCacheLineEntry.FreedIndex)
        {
            if (line is not null)
            {
                lines.Remove(number);
                _usedIndices.Remove(line.Index);
            }

            return true;
        }

        if (line is null)
        {
            if (entry.LineIndex >= Header.LineCount || !_usedIndices.Add(entry.LineIndex))
            {
                CacheLog.LineIndexInvalid(logger, entry.HomeOffset, entry.LineIndex);
                return false;
            }

            line = new Line(number * Header.LineSize, entry.LineIndex, new byte[BitmapEncoder.BufferSize(_bits)]);
            lines.Add(number, line);
        }
        else if (line.Index != entry.LineIndex)
        {
            CacheLog.LineIndexInvalid(logger, entry.HomeOffset, entry.LineIndex);
            return false;
        }

        return BitmapEncoder.TryDecode(entry.Encoding, entry.Data, line.Bitmap, _bits);
    }

    /// <summary>
    ///     Overlays the cached sectors onto <paramref name="buffer" />, read from the space's home location at <paramref name="offset" /> (and
    ///     through the valid-data table first): each set bit of a data line replaces its sector's bytes with the cache's.
    /// </summary>
    public void Apply(ulong offset, Span<byte> buffer)
    {
        if (_lines.Count == 0 || buffer.IsEmpty)
        {
            return;
        }

        var end = offset + (ulong)buffer.Length;
        ulong lineSize = Header.LineSize;

        for (var number = offset / lineSize; number <= (end - 1) / lineSize; number++)
        {
            if (!_lines.TryGetValue(number, out var line))
            {
                continue;
            }

            var lineStart = number * lineSize;
            var from = Math.Max(offset, lineStart) - lineStart;
            var to = Math.Min(end, lineStart + lineSize) - lineStart;
            var bit = (uint)(from / _sectorSize);
            var lastBit = (uint)((to - 1) / _sectorSize);

            while (bit <= lastBit && bit < _bits)
            {
                var run = BitmapEncoder.RunLength(line.Bitmap, bit, _bits);

                if (BitmapEncoder.IsSet(line.Bitmap, bit))
                {
                    var runFrom = Math.Max(from, (ulong)bit * _sectorSize);
                    var runTo = Math.Min(to, (ulong)(bit + run) * _sectorSize);
                    var target = buffer[(int)(lineStart + runFrom - offset)..(int)(lineStart + runTo - offset)];
                    _child.Position = (long)(Header.LineBase + (line.Index * lineSize) + runFrom);
                    _child.ReadExactly(target);
                }

                bit += run;
            }
        }
    }

    /// <summary>A cache line: its line-aligned home offset, cache index and sector bitmap.</summary>
    private sealed record Line(ulong HomeOffset, uint Index, byte[] Bitmap);
}