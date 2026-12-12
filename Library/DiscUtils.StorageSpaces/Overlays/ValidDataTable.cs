using System.Diagnostics.CodeAnalysis;
using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Overlays.Internal;
using DiscUtils.StorageSpaces.Records;
#if !NET8_0_OR_GREATER
using DiscUtils.StorageSpaces.Compat;
#endif

namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>
///     The valid-data table (VDT) of a space (child usage 10): which granules of the space hold written data. A read returns zeros
///     for a granule that is not valid, as Windows' reads do. Loaded as Windows loads it at open: the newer checkpoint, then the slots in
///     ring order with a strictly increasing sequence.
/// </summary>
internal sealed class ValidDataTable
{
    /// <summary>A group that is valid as a whole (Windows marks it with a sentinel group pointer, one value for a forced tier and one otherwise).</summary>
    private static readonly byte[] WholeGroup = [];

    private readonly uint _granules;

    private readonly Dictionary<ulong, byte[]> _groups = [];
    private readonly ulong _spaceSize;

    private ValidDataTable(ValidDataTableHeader header, ulong spaceSize)
    {
        Header = header;
        _spaceSize = spaceSize;
        _granules = (uint)header.GranulesPerGroup;
    }

    /// <summary>The SPVDT header.</summary>
    public ValidDataTableHeader Header { get; }

    /// <summary>Bytes of the space per group.</summary>
    public ulong GroupSize => Header.GroupSize;

    /// <summary>Bytes per bitmap bit.</summary>
    public uint Granule => Header.Granule;

    /// <summary>Groups with any valid data.</summary>
    public int GroupCount => _groups.Count;

    /// <summary>Sequence of the checkpoint the table was loaded from (0 without one).</summary>
    public ulong CheckpointSequence { get; private set; }

    /// <summary>Slots applied after the checkpoint.</summary>
    public int SlotsApplied { get; private set; }

    /// <summary>The newest sequence applied (the checkpoint's or the last slot's).</summary>
    public ulong LastSequence { get; private set; }

    /// <summary>
    ///     Loads the table from the <see cref="SpaceUsage.ValidDataTracking" /> child of <paramref name="parent" />. Fails when the header,
    ///     layout, newer checkpoint or an entry is invalid, as Windows does when it opens the table.
    /// </summary>
    public static bool TryLoad(SpaceStream child, PoolRecord pool, SpaceRecord parent, ILogger logger, [NotNullWhen(true)] out ValidDataTable? table)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(parent);
        return TryLoad(child, parent.Layout.VirtualDiskId, SpaceRecord.ProvisionedCapacity(parent.Layout), pool.Layout.LogicalSectorSize, logger, out table);
    }

    /// <summary>Loads the table from <paramref name="child" />, whose units carry <paramref name="deviceId" />.</summary>
    /// <param name="child">The child space's bytes.</param>
    /// <param name="deviceId">The parent's virtual disk GUID.</param>
    /// <param name="spaceSize">The parent's size; an entry for an offset beyond it is invalid.</param>
    /// <param name="sectorSize">The pool's logical sector size (the unit of the child's reads).</param>
    /// <param name="logger">Logger.</param>
    /// <param name="table">The table.</param>
    internal static bool TryLoad(Stream child, Guid deviceId, ulong spaceSize, uint sectorSize, ILogger logger, [NotNullWhen(true)] out ValidDataTable? table)
    {
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(logger);
        table = null;

        if (!SlotLog.TryOpen(child, SlotUnitHeader.VdtSignature, deviceId, sectorSize, "SPVDT", logger, b => new ValidDataTableHeader(b),
                out var header, out var log))
        {
            return false;
        }

        if (!header.IsValid(sectorSize))
        {
            CacheLog.LayoutInvalid(logger, log.Kind, header.SlotsOffset, header.SlotSize, header.SlotCount, header.CheckpointOffset, header.CheckpointAreaSize);
            return false;
        }

        var loaded = new ValidDataTable(header, spaceSize);

        if (!log.TryReadCheckpoint(out var checkpoint))
        {
            return false;
        }

        if (log.Checkpoint is { } cp)
        {
            var cursor = cp.EntriesOffset;

            for (uint i = 0; i < cp.EntryCount; i++)
            {
                if (!loaded.TryApply(checkpoint.AsSpan((int)cursor, (int)(cp.TotalSize - cursor)), out var size))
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
            var cursor = SlotHeader.EntriesOffset;

            for (uint i = 0; i < slot.EntryCount; i++)
            {
                if (!loaded.TryApply(bytes[cursor..], out var size))
                {
                    CacheLog.EntryInvalid(logger, log.Kind, i, $"slot {ring.Index}");
                    return false;
                }

                cursor += (int)size;
            }
        }

        loaded.CheckpointSequence = log.Checkpoint?.Unit.Sequence ?? 0;
        loaded.SlotsApplied = log.SlotsAccepted;
        loaded.LastSequence = log.LastSequence;
        CacheLog.VdtLoaded(logger, deviceId, loaded.GroupCount, header.GroupSize, header.Granule, loaded.SlotsApplied, loaded.LastSequence);
        table = loaded;
        return true;
    }

    /// <summary>
    ///     Applies one entry as Windows decodes a VDT entry: <see cref="BitmapEncoding.AllSet" /> makes the group valid as a whole;
    ///     otherwise the entry's bitmap replaces the group's (an absent group starts from a clear bitmap, a whole one from a set bitmap), and an
    ///     entry of length 2 that leaves every bit clear drops the group.
    /// </summary>
    private bool TryApply(ReadOnlySpan<byte> remaining, out uint size)
    {
        size = 0;

        if (!ValidDataTableEntry.TryCreate(remaining, out var entry) || entry.Offset >= _spaceSize)
        {
            return false;
        }

        size = entry.EntrySize;
        var index = entry.Offset / GroupSize;

        if (entry.Encoding == BitmapEncoding.AllSet)
        {
            _groups[index] = WholeGroup;
            return true;
        }

        if (!_groups.TryGetValue(index, out var bitmap) || ReferenceEquals(bitmap, WholeGroup))
        {
            // As Windows allocates a group's bitmap: a new bitmap is clear, but one replacing a whole-valid group starts all set
            // (RtlSetAllBits), which a raw entry shorter than the bitmap leaves in place.
            var whole = bitmap is not null;
            bitmap = new byte[BitmapEncoder.BufferSize(_granules)];

            if (whole)
            {
                BitmapEncoder.SetAll(bitmap, _granules);
            }

            _groups[index] = bitmap;
        }

        if (!BitmapEncoder.TryDecode(entry.Encoding, entry.Data, bitmap, _granules))
        {
            return false;
        }

        if (entry.Length == 2 && BitmapEncoder.AreClear(bitmap, _granules))
        {
            _groups.Remove(index);
        }

        return true;
    }

    /// <summary>
    ///     Marks <c>[offset, offset + length)</c> valid as whole groups, stepping by the group size from <paramref name="offset" />, as
    ///     Windows does after loading for each tier region whose resiliency is not parity (unless a flag Windows keeps for the space at run
    ///     time, not stored in the space record, is set).
    /// </summary>
    public void ForceValid(ulong offset, ulong length)
    {
        for (var position = offset; position - offset < length; position += GroupSize)
        {
            _groups[position / GroupSize] = WholeGroup;
        }
    }

    /// <summary>
    ///     Whether every granule of <c>[offset, offset + length)</c> is valid. As in Windows, an
    ///     empty range is not valid.
    /// </summary>
    public bool IsValid(ulong offset, ulong length)
    {
        var valid = false;
        var end = offset + length;

        for (var position = offset; position < end;)
        {
            var inGroup = position % GroupSize;
            var chunk = Math.Min(end - position, GroupSize - inGroup);

            if (!_groups.TryGetValue(position / GroupSize, out var bitmap))
            {
                return false;
            }

            if (!ReferenceEquals(bitmap, WholeGroup))
            {
                var last = (inGroup + chunk - 1) / Granule;

                for (var granule = inGroup / Granule; granule <= last; granule++)
                {
                    if (granule >= _granules || !BitmapEncoder.IsSet(bitmap, (uint)granule))
                    {
                        return false;
                    }
                }
            }

            valid = true;
            position += chunk;
        }

        return valid;
    }

    /// <summary>
    ///     Zeros the bytes of <paramref name="buffer" /> (read from the space at <paramref name="offset" />) that are not valid: all of a group
    ///     that has no entry, and each granule whose bit is clear.
    /// </summary>
    public void ZeroInvalid(ulong offset, Span<byte> buffer)
    {
        var done = 0;

        while (done < buffer.Length)
        {
            var position = offset + (ulong)done;
            var inGroup = position % GroupSize;
            var chunk = (int)Math.Min((ulong)(buffer.Length - done), GroupSize - inGroup);

            if (!_groups.TryGetValue(position / GroupSize, out var bitmap))
            {
                buffer.Slice(done, chunk).Clear();
            }
            else if (!ReferenceEquals(bitmap, WholeGroup))
            {
                ZeroInvalidInGroup(bitmap, inGroup, buffer.Slice(done, chunk));
            }

            done += chunk;
        }
    }

    private void ZeroInvalidInGroup(byte[] bitmap, ulong inGroup, Span<byte> piece)
    {
        var start = inGroup;
        var end = inGroup + (ulong)piece.Length;

        while (start < end)
        {
            var granule = start / Granule;
            ulong runEnd;
            bool set;

            if (granule >= _granules)
            {
                set = false;
                runEnd = end;
            }
            else
            {
                set = BitmapEncoder.IsSet(bitmap, (uint)granule);
                runEnd = Math.Min(end, (granule + BitmapEncoder.RunLength(bitmap, (uint)granule, _granules)) * Granule);
            }

            if (!set)
            {
                piece[(int)(start - inGroup)..(int)(runEnd - inGroup)].Clear();
            }

            start = runEnd;
        }
    }
}