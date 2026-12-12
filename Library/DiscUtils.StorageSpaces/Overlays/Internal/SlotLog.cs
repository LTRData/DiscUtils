using System.Diagnostics.CodeAnalysis;
#if !NET8_0_OR_GREATER
using DiscUtils.StorageSpaces.Compat;
#endif

namespace DiscUtils.StorageSpaces.Overlays.Internal;

/// <summary>
///     Reads the slot-log areas of a valid-data table or write-back cache child: the newer checkpoint and then the slot ring, in the order
///     Windows reads them at open. The caller decodes the entries.
/// </summary>
internal sealed class SlotLog
{
    private readonly Stream _child;
    private readonly ILogger _logger;

    private SlotLog(Stream child, SlotsHeader layout, Guid deviceId, uint sectorSize, string kind, ILogger logger)
    {
        _child = child;
        _logger = logger;
        Layout = layout;
        DeviceId = deviceId;
        SectorSize = sectorSize;
        Kind = kind;
    }

    /// <summary>The header's slot and checkpoint layout.</summary>
    public SlotsHeader Layout { get; }

    /// <summary>The device GUID every unit must carry.</summary>
    public Guid DeviceId { get; }

    /// <summary>Unit of the child's reads (the pool's logical sector size).</summary>
    public uint SectorSize { get; }

    /// <summary>"SPVDT" or "SPCACHE", for messages.</summary>
    public string Kind { get; }

    /// <summary>The selected checkpoint's header, or null when neither area holds one.</summary>
    public CheckpointHeader? Checkpoint { get; private set; }

    /// <summary>Area of the selected checkpoint (0 or 1).</summary>
    public int CheckpointArea { get; private set; }

    /// <summary>Where the ring walk starts: the checkpoint's next slot, or 0 without a checkpoint.</summary>
    public uint StartSlot { get; private set; }

    /// <summary>The newest accepted sequence: the checkpoint's, then each accepted slot's.</summary>
    public ulong LastSequence { get; private set; }

    /// <summary>Slots the ring walk accepted.</summary>
    public int SlotsAccepted { get; private set; }

    /// <summary>The pool's logical sector size: a power of two from 512 to 4096, as Windows checks when it loads the pool.</summary>
    internal static bool IsValidSectorSize(uint sectorSize) => sectorSize is >= 512 and <= 4096 && (sectorSize & (sectorSize - 1)) == 0;

    /// <summary>
    ///     Reads the header unit at child offset 0 (one sector) and creates the header with <paramref name="create" />. Fails when the unit is not
    ///     valid, the header is smaller than 0x60 bytes or not version 1, or the areas it names do not fit in the child.
    /// </summary>
    public static bool TryOpen<T>(Stream child, ulong signature, Guid deviceId, uint sectorSize, string kind, ILogger logger, Func<byte[], T> create, [NotNullWhen(true)] out T? header, [NotNullWhen(true)] out SlotLog? log)
        where T : SlotsHeader
    {
        header = null;
        log = null;

        // The sector size is stored as a shift (up to 2 GiB): check it before allocating a unit of that size.
        if (!IsValidSectorSize(sectorSize))
        {
            CacheLog.HeaderInvalid(logger, kind, deviceId);
            return false;
        }

        var unit = new byte[sectorSize];

        if (!TryRead(child, 0, unit) || !SlotUnitHeader.IsValid(unit, signature, deviceId, sectorSize))
        {
            CacheLog.HeaderInvalid(logger, kind, deviceId);
            return false;
        }

        var prefix = new SlotUnitHeader(unit);

        if (prefix.UnitSize < SlotsHeader.MinimumSize || prefix.Version != 1)
        {
            CacheLog.HeaderUnsupported(logger, kind, prefix.Version, prefix.UnitSize);
            return false;
        }

        header = create(unit);
        var length = (ulong)child.Length;

        if (header.SlotsOffset > length || (ulong)header.SlotSize * header.SlotCount > length - header.SlotsOffset
                                        || header.CheckpointOffset > length || 2ul * header.CheckpointAreaSize > length - header.CheckpointOffset)
        {
            CacheLog.LayoutInvalid(logger, kind, header.SlotsOffset, header.SlotSize, header.SlotCount, header.CheckpointOffset, header.CheckpointAreaSize);
            return false;
        }

        log = new SlotLog(child, header, deviceId, sectorSize, kind, logger);
        return true;
    }

    /// <summary>
    ///     Selects and reads the newer checkpoint as Windows does: the first sector of each area is read as a unit (an
    ///     invalid one has sequence 0); area 1 wins only with a strictly greater sequence. With both at 0 there is no checkpoint, and the walk
    ///     starts at slot 0. Otherwise the chosen area must hold a valid version 1 checkpoint whose next slot is in the ring; there is no fallback
    ///     to the other area. Returns the checkpoint bytes (empty without one).
    /// </summary>
    public bool TryReadCheckpoint(out byte[] checkpoint)
    {
        checkpoint = [];
        var sector = new byte[SectorSize];
        var sequences = new ulong[2];
        var totals = new uint[2];

        for (var area = 0; area < 2; area++)
        {
            TryRead(_child, Layout.CheckpointOffset + ((ulong)area * Layout.CheckpointAreaSize), sector);

            if (SlotUnitHeader.IsValid(sector, SlotUnitHeader.CheckpointSignature, DeviceId, SectorSize) && sector.Length >= CheckpointHeader.Size)
            {
                var header = new CheckpointHeader(sector);
                sequences[area] = header.Unit.Sequence;
                totals[area] = header.TotalSize;
            }
        }

        if (sequences[0] == 0 && sequences[1] == 0)
        {
            CacheLog.NoCheckpoint(_logger, Kind);
            return true;
        }

        var chosen = sequences[1] > sequences[0] ? 1 : 0;
        var total = totals[chosen];

        if (total < CheckpointHeader.Size || total > Layout.CheckpointAreaSize)
        {
            CacheLog.CheckpointInvalid(_logger, Kind, chosen, sequences[chosen]);
            return false;
        }

        var buffer = new byte[(total + SectorSize - 1) / SectorSize * SectorSize];
        TryRead(_child, Layout.CheckpointOffset + ((ulong)chosen * Layout.CheckpointAreaSize), buffer);
        var checkpointHeader = new CheckpointHeader(buffer);

        if (!checkpointHeader.IsValid(buffer, Layout.CheckpointAreaSize) || checkpointHeader.Unit.Version != 1
                                                                         || checkpointHeader.NextSlot >= Layout.SlotCount)
        {
            CacheLog.CheckpointInvalid(_logger, Kind, chosen, sequences[chosen]);
            return false;
        }

        Checkpoint = checkpointHeader;
        CheckpointArea = chosen;
        StartSlot = checkpointHeader.NextSlot;
        LastSequence = checkpointHeader.Unit.Sequence;
        CacheLog.CheckpointSelected(_logger, Kind, chosen, LastSequence, checkpointHeader.EntryCount, StartSlot);
        checkpoint = buffer;
        return true;
    }

    /// <summary>The slot ring from <see cref="StartSlot" />; call after <see cref="TryReadCheckpoint" />.</summary>
    public SlotRing Slots() => new SlotRing(this, new byte[Layout.SlotSize]);

    private void Accept(ulong sequence)
    {
        LastSequence = sequence;
        SlotsAccepted++;
    }

    /// <summary>Reads <paramref name="buffer" />.Length bytes at <paramref name="offset" />; false when they are not all in the child.</summary>
    private static bool TryRead(Stream child, ulong offset, Span<byte> buffer)
    {
        var length = (ulong)child.Length;

        if (offset > length || (ulong)buffer.Length > length - offset)
        {
            return false;
        }

        child.Position = (long)offset;
        child.ReadExactly(buffer);
        return true;
    }

    /// <summary>
    ///     The ring walk Windows makes over the slots: every slot once, in ring order from the start slot. A slot that is not a valid unit
    ///     reads as sequence 0; a slot whose sequence is not greater than the last accepted one is skipped (the walk goes on).
    /// </summary>
    internal ref struct SlotRing(SlotLog log, byte[] buffer)
    {
        private uint _visited;
        private uint _index = log.StartSlot;

        /// <summary>Index of the slot <see cref="TryGetNext" /> returned last.</summary>
        public uint Index { get; private set; }

        /// <summary>The next accepted slot; false when the ring has been walked.</summary>
        public bool TryGetNext([NotNullWhen(true)] out SlotHeader? header, out ReadOnlySpan<byte> slot)
        {
            var layout = log.Layout;

            while (_visited < layout.SlotCount)
            {
                var index = _index;
                _visited++;
                _index = _index + 1 == layout.SlotCount ? 0 : _index + 1;
                TryRead(log._child, layout.SlotsOffset + ((ulong)index * layout.SlotSize), buffer);

                if (!SlotUnitHeader.IsValid(buffer, SlotUnitHeader.SlotSignature, log.DeviceId, layout.SlotSize))
                {
                    continue;
                }

                var candidate = new SlotHeader(buffer);

                if (candidate.Unit.Sequence <= log.LastSequence)
                {
                    continue;
                }

                log.Accept(candidate.Unit.Sequence);
                Index = index;
                header = candidate;
                slot = buffer;
                return true;
            }

            header = null;
            slot = default;
            return false;
        }
    }
}