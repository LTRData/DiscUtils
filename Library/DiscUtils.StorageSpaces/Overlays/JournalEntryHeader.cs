using System.Buffers.Binary;
using DiscUtils.Streams;

namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>
///     The header at the start of every journal entry (the journal entry header, 0x60 bytes, little-endian; as Windows
///     writes it for a new entry and checks it when it reads an entry).
///     <para>
///         Layout: +0x00 u64 "SPACELOG", +0x08 u32 version 1, +0x0C u32 sector size, +0x10 GUID of the log (control area +0x28),
///         +0x20 u32 generation (control area +0x38 when written), +0x24 u32 (zero), +0x28 LSN (+0x2C low byte = USN), +0x30 u32 total
///         sectors, +0x34 u32 header sectors, +0x38 u32 flags, +0x3C u32 fix-up array offset (0x60), +0x40 u32 record offset
///         ((2 × total + 103) &amp; ~7). +0x44..+0x5F are zero and never read. The fix-up array holds the saved last two bytes of each sector.
///     </para>
/// </summary>
internal readonly struct JournalEntryHeader
{
    /// <summary>Bytes of the fixed header.</summary>
    public const int Size = 0x60;

    /// <summary>"SPACELOG" read as a little-endian u64.</summary>
    public const ulong ExpectedSignature = 0x474F4C4543415053;

    /// <summary>Parses the first <see cref="Size" /> bytes of an entry.</summary>
    public JournalEntryHeader(ReadOnlySpan<byte> data)
    {
        Signature = BinaryPrimitives.ReadUInt64LittleEndian(data);
        Version = BinaryPrimitives.ReadUInt32LittleEndian(data[0x08..]);
        SectorSize = BinaryPrimitives.ReadUInt32LittleEndian(data[0x0C..]);
        LogId = EndianUtilities.ToGuidLittleEndian(data.Slice(0x10, 16));
        Generation = BinaryPrimitives.ReadUInt32LittleEndian(data[0x20..]);
        Field24 = BinaryPrimitives.ReadUInt32LittleEndian(data[0x24..]);
        Lsn = new JournalLsn(BinaryPrimitives.ReadUInt64LittleEndian(data[0x28..]));
        TotalSectors = BinaryPrimitives.ReadUInt32LittleEndian(data[0x30..]);
        HeaderSectors = BinaryPrimitives.ReadUInt32LittleEndian(data[0x34..]);
        Flags = (JournalEntryFlags)BinaryPrimitives.ReadUInt32LittleEndian(data[0x38..]);
        FixupOffset = BinaryPrimitives.ReadUInt32LittleEndian(data[0x3C..]);
        RecordOffset = BinaryPrimitives.ReadUInt32LittleEndian(data[0x40..]);
    }

    /// <summary>+0x00: "SPACELOG".</summary>
    public ulong Signature { get; }

    /// <summary>+0x08: version (1).</summary>
    public uint Version { get; }

    /// <summary>+0x0C: sector size; must equal the log's.</summary>
    public uint SectorSize { get; }

    /// <summary>+0x10: the log's GUID; must equal the control area's.</summary>
    public Guid LogId { get; }

    /// <summary>+0x20: generation (session) of the writer; the forward scan rejects a lower one than seen before.</summary>
    public uint Generation { get; }

    /// <summary>+0x24: zero (cleared when Windows writes the entry header; never read).</summary>
    public uint Field24 { get; }

    /// <summary>+0x28: the entry's LSN; must equal where it was read from.</summary>
    public JournalLsn Lsn { get; }

    /// <summary>+0x30: sectors of the whole entry.</summary>
    public uint TotalSectors { get; }

    /// <summary>+0x34: sectors of the header part (entry header, fix-up array, record header, header data); the payload follows.</summary>
    public uint HeaderSectors { get; }

    /// <summary>+0x38: which parts carry fix-ups.</summary>
    public JournalEntryFlags Flags { get; }

    /// <summary>+0x3C: offset of the fix-up array (2 bytes per sector).</summary>
    public uint FixupOffset { get; }

    /// <summary>+0x40: offset of the record header (<see cref="JournalRecordHeader" />).</summary>
    public uint RecordOffset { get; }
}