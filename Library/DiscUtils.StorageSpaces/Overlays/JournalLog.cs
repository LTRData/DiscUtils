using System.Diagnostics.CodeAnalysis;

namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>
///     One journal log region (a journal as Windows opens it, on every copy of the child): two 4 KiB control slots
///     at the region's first and last 4 KiB, data entries between them addressed by LSN (sector offset in the region and lap).
/// </summary>
internal sealed class JournalLog
{
    /// <summary>Bytes of a control slot.</summary>
    public const int ControlSlotSize = 4096;

    /// <summary>Largest header data of a data record (Windows' limit in the forward scan).</summary>
    public const uint MaxHeaderDataLength = 0x100000;

    /// <summary>
    ///     Largest entry this reader buffers (not a Windows limit: Windows reads the payload into an allocation of its own size). Writes are
    ///     split far below it; a larger header count is treated as an unreadable entry.
    /// </summary>
    public const ulong MaxEntryBytes = 0x10000000;

    private readonly JournalControlArea?[] _controls;

    private readonly IReadOnlyList<Stream> _copies;
    private readonly JournalScanState[] _states;
    private readonly ulong _windowSectors;

    private JournalLog(IReadOnlyList<Stream> copies, int index, ulong offset, ulong length, uint sectorSize, uint windowBytes,
        JournalControlArea?[] controls, int controlCopy)
    {
        _copies = copies;
        _controls = controls;
        _states = new JournalScanState[copies.Count];

        for (var i = 0; i < _states.Length; i++)
        {
            _states[i] = new JournalScanState();
        }

        Index = index;
        RegionOffset = offset;
        RegionLength = length;
        SectorSize = sectorSize;
        StartSector = offset / sectorSize;
        EndSector = StartSector + ((length - ControlSlotSize) / sectorSize);
        FirstOffset = ControlSlotSize / sectorSize;
        Slot1Offset = (uint)(EndSector - StartSector);
        _windowSectors = windowBytes / sectorSize;
        ControlCopy = controlCopy;
        Control = controls[controlCopy]!;
    }

    /// <summary>Which log of the space (0 the data journal, 1 the parity journal).</summary>
    public int Index { get; }

    /// <summary>Byte offset of the region in the child.</summary>
    public ulong RegionOffset { get; }

    /// <summary>Bytes of the region.</summary>
    public ulong RegionLength { get; }

    /// <summary>Sector size (the pool's logical sector size).</summary>
    public uint SectorSize { get; }

    /// <summary>First sector of the region in the child (control area +0x08).</summary>
    public ulong StartSector { get; }

    /// <summary>Sector of control slot 1 in the child (control area +0x10).</summary>
    public ulong EndSector { get; }

    /// <summary>LSN offset of the first data sector (4096 / sector size).</summary>
    public uint FirstOffset { get; }

    /// <summary>LSN offset of control slot 1, where the data area ends.</summary>
    public uint Slot1Offset { get; }

    /// <summary>The control area of the copy with the highest base LSN.</summary>
    public JournalControlArea Control { get; }

    /// <summary>The copy <see cref="Control" /> was read from.</summary>
    public int ControlCopy { get; }

    /// <summary>The number of copies.</summary>
    public int CopyCount => _copies.Count;

    /// <summary>
    ///     Opens the log of region [<paramref name="offset" />, +<paramref name="length" />) on every copy, choosing the control
    ///     area as Windows does when it opens the journal; false when the geometry is invalid or no copy has a valid control area.
    /// </summary>
    /// <param name="copies">The child's copies, one stream each.</param>
    /// <param name="index">The log's index (for logging).</param>
    /// <param name="offset">Byte offset of the region in the child.</param>
    /// <param name="length">Bytes of the region.</param>
    /// <param name="sectorSize">The pool's logical sector size.</param>
    /// <param name="windowBytes">Bytes of the scan read buffer (2 × (interleave × parity columns + 1 MiB)).</param>
    /// <param name="logger">Logger.</param>
    /// <param name="log">The log.</param>
    public static bool TryOpen(IReadOnlyList<Stream> copies, int index, ulong offset, ulong length, uint sectorSize, uint windowBytes,
        ILogger logger, [NotNullWhen(true)] out JournalLog? log)
    {
        log = null;

        if (sectorSize < JournalEntryHeader.Size + 2 || ControlSlotSize % sectorSize != 0 || length <= 2 * ControlSlotSize ||
            length % sectorSize != 0 || offset % sectorSize != 0 || (length - ControlSlotSize) / sectorSize > uint.MaxValue)
        {
            OverlayLog.JournalGeometryInvalid(logger, $"log {index} region {offset}+{length} with sector size {sectorSize}");
            return false;
        }

        var startSector = offset / sectorSize;
        var endSector = startSector + ((length - ControlSlotSize) / sectorSize);
        OverlayLog.JournalRegion(logger, index, offset, length, startSector, endSector);
        var controls = new JournalControlArea?[copies.Count];
        var best = -1;

        for (var copy = 0; copy < copies.Count; copy++)
        {
            var slot0 = TryReadControl(copies[copy], offset, sectorSize, out var area0);

            if (!slot0)
            {
                OverlayLog.JournalControlInvalid(logger, index, 0, copy);
            }

            var slot1 = TryReadControl(copies[copy], offset + length - ControlSlotSize, sectorSize, out var area1);

            if (!slot1)
            {
                OverlayLog.JournalControlInvalid(logger, index, 1, copy);
            }

            var area = slot0 && (!slot1 || area0!.Sequence >= area1!.Sequence) ? area0 : slot1 ? area1 : null;

            if (area is null || area.StartSector != startSector || area.EndSector != endSector ||
                (area.HostInfo.Length != 0 && area.HostInfo.Length != JournalHostInfo.Size))
            {
                continue;
            }

            controls[copy] = area;

            if (best < 0 || area.BaseLsn > controls[best]!.BaseLsn)
            {
                best = copy;
            }
        }

        if (best < 0)
        {
            OverlayLog.JournalOpenFailed(logger, index);
            return false;
        }

        log = new JournalLog(copies, index, offset, length, sectorSize, windowBytes, controls, best);
        OverlayLog.JournalOpened(logger, index, best, log.Control.Sequence, log.Control.BaseLsn, log.Control.EndLsn, log.Control.Generation);
        return true;
    }

    /// <summary>The LSN after an entry of <paramref name="totalSectors" /> at <paramref name="lsn" />, wrapping past control slot 1 to the next lap.</summary>
    public JournalLsn NextRecordLsn(JournalLsn lsn, uint totalSectors)
    {
        var next = (ulong)lsn.Offset + totalSectors <= uint.MaxValue ? new JournalLsn(lsn.Offset + totalSectors, lsn.Lap) : JournalLsn.Invalid;
        return next.Offset == Slot1Offset ? new JournalLsn(FirstOffset, lsn.Lap + 1) : next;
    }

    /// <summary>Whether <paramref name="lsn" /> is a valid data LSN at or after the base of <paramref name="copy" /> (Windows' check before it scans a record).</summary>
    public bool IsScannable(int copy, JournalLsn lsn) => _controls[copy] is { } control && lsn.Offset >= FirstOffset && lsn.Offset < Slot1Offset && lsn >= control.BaseLsn;

    /// <summary>
    ///     Reads the entry at <paramref name="lsn" /> on <paramref name="copy" /> during the forward scan, as Windows scans it: header
    ///     and payload validated (with the generation rule), header fix-ups decoded; <paramref name="next" /> is set for Data and Skip.
    /// </summary>
    public JournalScanResult Scan(int copy, JournalLsn lsn, out JournalEntry? entry, out JournalLsn next)
    {
        entry = null;
        next = JournalLsn.Invalid;

        if (!IsScannable(copy, lsn))
        {
            return JournalScanResult.Error;
        }

        var control = _controls[copy]!;
        var state = _states[copy];
        UpdateWindow(state, lsn);
        var stream = _copies[copy];
        var position = Position(lsn);
        var first = new byte[SectorSize];

        if (!JournalChildReader.TryRead(stream, position, first))
        {
            return Failed(state, lsn, out next);
        }

        var header = new JournalEntryHeader(first);
        var a4 = Math.Max(SectorSize, (ulong)header.HeaderSectors * SectorSize);
        var total = (ulong)header.TotalSectors * SectorSize;

        if (header.TotalSectors < header.HeaderSectors || total > RegionLength || total > MaxEntryBytes)
            // Windows' entry header check rejects T < H; an entry longer than the region cannot be read.
        {
            return Failed(state, lsn, out next);
        }

        var buffer = new byte[Math.Max(a4, total)];
        first.CopyTo(buffer, 0);

        if (a4 > SectorSize && !JournalChildReader.TryRead(stream, position + SectorSize, buffer.AsSpan((int)SectorSize, (int)(a4 - SectorSize))))
        {
            return Failed(state, lsn, out next);
        }

        if (!ValidateHeader(buffer, header, (uint)a4, SectorSize, control, lsn, state))
        {
            return Failed(state, lsn, out next);
        }

        var headerBytes = (ulong)header.HeaderSectors * SectorSize;
        var payloadBytes = total - headerBytes;

        if (payloadBytes != 0)
        {
            var payload = buffer.AsSpan((int)headerBytes, (int)payloadBytes);

            if (!JournalChildReader.TryRead(stream, position + headerBytes, payload) || !ValidatePayload(payload, header, SectorSize))
            {
                return Failed(state, lsn, out next);
            }
        }

        if (!DecodeHeader(buffer, header, SectorSize))
        {
            return JournalScanResult.Error;
        }

        var record = new JournalRecordHeader(buffer.AsSpan((int)header.RecordOffset, JournalRecordHeader.Size));
        var result = JournalScanResult.Skip;

        if ((uint)record.Type == (uint)JournalRecordType.Data)
        {
            if (record.HeaderDataLength > MaxHeaderDataLength || !ValidateMetadata(header, record, (uint)a4))
            {
                return JournalScanResult.Error;
            }

            entry = new JournalEntry(buffer, header, record, SectorSize, (uint)headerBytes, copy);
            result = JournalScanResult.Data;
        }

        next = NextRecordLsn(lsn, header.TotalSectors);
        return result;
    }

    /// <summary>
    ///     Reads the record at <paramref name="lsn" /> whose payload starts <paramref name="headerBytes" /> into its entry, trying every copy in
    ///     turn, as Windows reads a journal record: the entry header is checked against the copy's log
    ///     (GUID and LSN) and its header fix-ups decoded.
    /// </summary>
    public bool TryRead(JournalLsn lsn, uint headerBytes, [NotNullWhen(true)] out JournalEntry? entry)
    {
        entry = null;

        if (lsn.Offset >= Slot1Offset || lsn.Offset < FirstOffset || headerBytes < SectorSize || headerBytes % SectorSize != 0 ||
            headerBytes / SectorSize > Slot1Offset - lsn.Offset)
        {
            return false;
        }

        for (var copy = 0; copy < _copies.Count; copy++)
        {
            if (_controls[copy] is not { } control)
            {
                continue;
            }

            var position = Position(lsn);
            var head = new byte[headerBytes];

            if (!JournalChildReader.TryRead(_copies[copy], position, head))
            {
                continue;
            }

            var header = new JournalEntryHeader(head);
            var total = (ulong)header.TotalSectors * SectorSize;

            if (!ValidateHeader(head, header, headerBytes, SectorSize, control, lsn, null) || total > RegionLength || total > MaxEntryBytes)
            {
                continue;
            }

            var buffer = head;

            if (total > headerBytes)
            {
                buffer = new byte[total];
                head.CopyTo(buffer, 0);

                if (!JournalChildReader.TryRead(_copies[copy], position + headerBytes, buffer.AsSpan((int)headerBytes)))
                {
                    continue;
                }
            }

            if (!DecodeHeader(buffer, header, SectorSize))
            {
                continue;
            }

            var record = new JournalRecordHeader(buffer.AsSpan((int)header.RecordOffset, JournalRecordHeader.Size));

            if (!ValidateMetadata(header, record, headerBytes))
            {
                continue;
            }

            entry = new JournalEntry(buffer, header, record, SectorSize, headerBytes, copy);
            return true;
        }

        return false;
    }

    /// <summary>
    ///     Checks an entry header as Windows does with its optional checks on: signature, sector size,
    ///     record offset, the sector markers and USN of the header sectors, and the buffer bounds of <paramref name="a4" /> bytes. With
    ///     <paramref name="control" />, also the log GUID and the LSN; with <paramref name="state" /> (the forward scan), the generation rule.
    /// </summary>
    internal static bool ValidateHeader(ReadOnlySpan<byte> buffer, JournalEntryHeader header, uint a4, uint sectorSize,
        JournalControlArea? control, JournalLsn lsn, JournalScanState? state)
    {
        ulong t = header.TotalSectors;
        ulong h = header.HeaderSectors;

        if (a4 < sectorSize || a4 > (uint)buffer.Length || header.Signature != JournalEntryHeader.ExpectedSignature ||
            header.SectorSize != sectorSize || header.RecordOffset < JournalEntryHeader.Size || header.RecordOffset > sectorSize * t || t < h)
        {
            return false;
        }

        var usn = header.Lsn.Usn;

        if (!ValidateSector(buffer, 0, sectorSize, t == 1 ? JournalSectorMarker.Only : JournalSectorMarker.First, usn))
        {
            return false;
        }

        if (control is not null && (header.LogId != control.LogId || header.Lsn != lsn))
        {
            return false;
        }

        if (state is not null)
        {
            if (header.Generation > state.MaxGeneration)
            {
                state.MaxGeneration = header.Generation;
            }
            else if (header.Generation < state.MaxGeneration)
            {
                return false;
            }
        }

        if (a4 < h * sectorSize || header.RecordOffset > a4 || a4 - header.RecordOffset < JournalRecordHeader.Size || header.RecordOffset % 8 != 0 ||
            header.FixupOffset > a4 || t > (a4 - header.FixupOffset) / 2)
        {
            return false;
        }

        if (h <= 1)
        {
            return true;
        }

        for (ulong k = 1; k < h - 1; k++)
        {
            if (!ValidateSector(buffer, k, sectorSize, JournalSectorMarker.Middle, usn))
            {
                return false;
            }
        }

        return ValidateSector(buffer, h - 1, sectorSize, h == t ? JournalSectorMarker.Last : JournalSectorMarker.Middle, usn);
    }

    /// <summary>
    ///     Checks the payload sectors of an entry (all of them, from the end of the header sectors) as Windows does:
    ///     marker 4, the entry's last sector 0x24, and the entry's USN.
    /// </summary>
    internal static bool ValidatePayload(ReadOnlySpan<byte> payload, JournalEntryHeader header, uint sectorSize)
    {
        var length = (ulong)payload.Length;
        var payloadSectors = (ulong)header.TotalSectors - header.HeaderSectors;

        if (length < sectorSize || length % sectorSize != 0 || length / sectorSize > payloadSectors)
        {
            return false;
        }

        var sectors = length / sectorSize;
        var usn = header.Lsn.Usn;

        for (ulong k = 0; k + 1 < sectors; k++)
        {
            if (!ValidateSector(payload, k, sectorSize, JournalSectorMarker.Middle, usn))
            {
                return false;
            }
        }

        return ValidateSector(payload, sectors - 1, sectorSize, length == sectorSize * payloadSectors ? JournalSectorMarker.Last : JournalSectorMarker.Middle, usn);
    }

    /// <summary>
    ///     Restores the last two bytes of each header sector from the fix-up array, as Windows decodes an entry header: sector i takes
    ///     slot i, in order and in place.
    /// </summary>
    internal static bool DecodeHeader(Span<byte> buffer, JournalEntryHeader header, uint sectorSize)
    {
        ulong h = header.HeaderSectors;

        if (header.TotalSectors == 0 || !header.Flags.HasFlag(JournalEntryFlags.HeaderFixups) || header.FixupOffset >= sectorSize * h ||
            h * sectorSize > (ulong)buffer.Length)
        {
            return false;
        }

        for (ulong i = 0; i < h; i++)
        {
            var slot = (int)(header.FixupOffset + (2 * i));
            var tail = (int)(((i + 1) * sectorSize) - 2);
            buffer[tail] = buffer[slot];
            buffer[tail + 1] = buffer[slot + 1];
        }

        return true;
    }

    /// <summary>
    ///     Checks the record's header data bounds, as Windows checks them: offset at least 0x30 and inside the
    ///     <paramref name="a4" /> bytes after the record header's start, and the header data length fitting after it.
    /// </summary>
    internal static bool ValidateMetadata(JournalEntryHeader header, JournalRecordHeader record, uint a4)
    {
        var room = a4 - header.RecordOffset;
        return record.HeaderDataOffset >= JournalRecordHeader.Size && record.HeaderDataOffset <= room &&
               room - record.HeaderDataOffset >= record.HeaderDataLength;
    }

    private static bool ValidateSector(ReadOnlySpan<byte> buffer, ulong sector, uint sectorSize, JournalSectorMarker marker, byte usn)
    {
        var tail = (int)(((sector + 1) * sectorSize) - 2);
        return buffer[tail] == (byte)marker && buffer[tail + 1] == usn;
    }

    private static bool TryReadControl(Stream copy, ulong offset, uint sectorSize, out JournalControlArea? area)
    {
        // As Windows reads a control record: one 4 KiB slot, the header checked without GUID or LSN, its fix-ups decoded, then the record
        // must carry exactly a control area as header data.
        area = null;
        var buffer = new byte[ControlSlotSize];

        if (!JournalChildReader.TryRead(copy, offset, buffer))
        {
            return false;
        }

        var header = new JournalEntryHeader(buffer);

        if (!ValidateHeader(buffer, header, ControlSlotSize, sectorSize, null, default, null) || !DecodeHeader(buffer, header, sectorSize))
        {
            return false;
        }

        var record = new JournalRecordHeader(buffer.AsSpan((int)header.RecordOffset, JournalRecordHeader.Size));

        if (!ValidateMetadata(header, record, ControlSlotSize) || record.HeaderDataLength != JournalControlArea.Size)
        {
            return false;
        }

        area = new JournalControlArea(buffer.AsSpan((int)(header.RecordOffset + record.HeaderDataOffset), JournalControlArea.Size));
        return true;
    }

    private ulong Position(JournalLsn lsn) => (lsn.Offset + StartSector) * SectorSize;

    private JournalScanResult Failed(JournalScanState state, JournalLsn lsn, out JournalLsn next)
    {
        // Near the ring end an invalid entry is where the writer wrapped (status 261): continue at the first data LSN of the next lap.
        if (state.NearEnd)
        {
            next = new JournalLsn(FirstOffset, lsn.Lap + 1);
            return JournalScanResult.Skip;
        }

        next = JournalLsn.Invalid;
        return JournalScanResult.Error;
    }

    private void UpdateWindow(JournalScanState state, JournalLsn lsn)
    {
        // As Windows fetches records in the forward scan: the window is reset when lsn leaves it, shifted to lsn once half of it is consumed; the near-end flag is
        // recomputed only when the window starts at lsn.
        var windowBase = state.WindowBase;

        if (lsn.Lap != windowBase.Lap || lsn.Offset < windowBase.Offset || lsn.Offset - windowBase.Offset >= state.WindowSectors)
        {
            state.WindowSectors = 0;
            state.WindowBase = lsn;
        }
        else if (state.WindowSectors == 0)
        {
            state.WindowBase = lsn;
        }
        else
        {
            var consumed = lsn.Offset - windowBase.Offset;

            if (2 * consumed >= _windowSectors)
            {
                state.WindowSectors -= consumed;
                state.WindowBase = lsn;
            }
        }

        if (state.WindowBase != lsn)
        {
            return;
        }

        state.NearEnd = false;
        ulong left = Slot1Offset - lsn.Offset;

        if (left > _windowSectors)
        {
            state.WindowSectors = _windowSectors;
        }
        else
        {
            state.WindowSectors = left;
            state.NearEnd = lsn.Offset != FirstOffset;
        }
    }
}