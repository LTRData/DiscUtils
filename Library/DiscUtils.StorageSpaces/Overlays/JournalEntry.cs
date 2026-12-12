namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>
///     A journal entry read and validated from one copy of a log: its whole bytes (T sectors) with the header fix-ups restored, and the payload
///     fix-ups restored on first use, as Windows decodes a journal entry's header and payload.
/// </summary>
internal sealed class JournalEntry
{
    private readonly byte[] _buffer;
    private readonly uint _sectorSize;
    private bool _payloadDecoded;

    /// <param name="buffer">The entry's sectors, header fix-ups restored.</param>
    /// <param name="header">The entry header.</param>
    /// <param name="record">The record header.</param>
    /// <param name="sectorSize">The log's sector size.</param>
    /// <param name="payloadBase">Where the payload starts (the header bytes the caller gave, or header sectors × sector size).</param>
    /// <param name="copy">The copy it was read from.</param>
    public JournalEntry(byte[] buffer, JournalEntryHeader header, JournalRecordHeader record, uint sectorSize, uint payloadBase, int copy)
    {
        _buffer = buffer;
        _sectorSize = sectorSize;
        Header = header;
        Record = record;
        PayloadBase = payloadBase;
        Copy = copy;
    }

    /// <summary>The entry header.</summary>
    public JournalEntryHeader Header { get; }

    /// <summary>The record header.</summary>
    public JournalRecordHeader Record { get; }

    /// <summary>Offset of the payload in the entry.</summary>
    public uint PayloadBase { get; }

    /// <summary>The copy of the log it was read from.</summary>
    public int Copy { get; }

    /// <summary>The record's header data.</summary>
    public ReadOnlySpan<byte> HeaderData => _buffer.AsSpan((int)(Header.RecordOffset + Record.HeaderDataOffset), (int)Record.HeaderDataLength);

    /// <summary>
    ///     Copies the header data into <paramref name="destination" /> as Windows does when it completes a journal record read: at most the record's header data
    ///     length; the rest of <paramref name="destination" /> is cleared.
    /// </summary>
    public void CopyHeaderData(Span<byte> destination)
    {
        var data = HeaderData;
        var length = Math.Min(data.Length, destination.Length);
        data[..length].CopyTo(destination);
        destination[length..].Clear();
    }

    /// <summary>
    ///     The payload bytes [<paramref name="offset" />, +<paramref name="length" />) with their fix-ups restored; false when the range is past
    ///     the record's payload length or the entry has no payload fix-ups (as Windows' journal record read fails).
    /// </summary>
    public bool TryGetPayload(ulong offset, ulong length, out ReadOnlySpan<byte> payload)
    {
        payload = default;

        if (offset + length > Record.PayloadLength || PayloadBase + offset + length > (ulong)_buffer.Length)
        {
            return false;
        }

        if (length != 0 && !_payloadDecoded)
        {
            if (!Header.Flags.HasFlag(JournalEntryFlags.PayloadFixups) || Header.TotalSectors == 0)
            {
                return false;
            }

            // Payload sector k (from PayloadBase) is restored from fix-up slot HeaderSectors + k.
            var sectors = ((ulong)_buffer.Length - PayloadBase) / _sectorSize;

            for (ulong k = 0; k < sectors; k++)
            {
                var slot = Header.FixupOffset + (2 * (Header.HeaderSectors + k));
                var tail = PayloadBase + ((k + 1) * _sectorSize) - 2;

                if (slot + 2 > (ulong)_buffer.Length)
                {
                    return false;
                }

                _buffer[tail] = _buffer[slot];
                _buffer[tail + 1] = _buffer[slot + 1];
            }

            _payloadDecoded = true;
        }

        payload = _buffer.AsSpan((int)(PayloadBase + offset), (int)length);
        return true;
    }
}