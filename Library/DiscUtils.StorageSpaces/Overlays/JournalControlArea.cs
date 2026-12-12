using System.Buffers.Binary;
using DiscUtils.Streams;

namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>
///     The control area of a log (the journal control area, 0xE40 bytes; the header data of the control record in each control slot, read
///     and chosen as Windows does when it opens the journal).
///     <para>
///         Layout: +0x00 u64 sequence, +0x08 u64 first sector of the region in the child, +0x10 u64 sector of control slot 1, +0x18 base
///         LSN (oldest live record), +0x20 end LSN (as of the last flush), +0x28 GUID of the log, +0x38 u32 generation, +0x3C u32 (not known),
///         +0x40 host info (<see cref="JournalHostInfo" />, 40 bytes). The remaining bytes up to 0xE40 are not used by a reader and not known.
///     </para>
/// </summary>
internal sealed class JournalControlArea
{
    /// <summary>Bytes of the control area.</summary>
    public const int Size = 0xE40;

    /// <summary>Parses a control area.</summary>
    public JournalControlArea(ReadOnlySpan<byte> data)
    {
        Sequence = BinaryPrimitives.ReadUInt64LittleEndian(data);
        StartSector = BinaryPrimitives.ReadUInt64LittleEndian(data[0x08..]);
        EndSector = BinaryPrimitives.ReadUInt64LittleEndian(data[0x10..]);
        BaseLsn = new JournalLsn(BinaryPrimitives.ReadUInt64LittleEndian(data[0x18..]));
        EndLsn = new JournalLsn(BinaryPrimitives.ReadUInt64LittleEndian(data[0x20..]));
        LogId = EndianUtilities.ToGuidLittleEndian(data.Slice(0x28, 16));
        Generation = BinaryPrimitives.ReadUInt32LittleEndian(data[0x38..]);
        Field3C = BinaryPrimitives.ReadUInt32LittleEndian(data[0x3C..]);
        HostInfo = new JournalHostInfo(data.Slice(0x40, JournalHostInfo.Size));
    }

    /// <summary>+0x00: sequence; of the two slots, slot 0 wins unless slot 1's is higher.</summary>
    public ulong Sequence { get; }

    /// <summary>+0x08: first sector of the log region in the child (region offset / sector size); must match.</summary>
    public ulong StartSector { get; }

    /// <summary>+0x10: start sector + (region length − 4096) / sector size: where control slot 1 is; must match.</summary>
    public ulong EndSector { get; }

    /// <summary>+0x18: base LSN, the oldest record still needed; the copy with the highest one is opened.</summary>
    public JournalLsn BaseLsn { get; }

    /// <summary>+0x20: end LSN as of the last flush (may lag the real end).</summary>
    public JournalLsn EndLsn { get; }

    /// <summary>+0x28: the log's GUID; every entry carries it.</summary>
    public Guid LogId { get; }

    /// <summary>+0x38: generation (session number, incremented on each open).</summary>
    public uint Generation { get; }

    /// <summary>+0x3C: not known.</summary>
    public uint Field3C { get; }

    /// <summary>+0x40: host info (checkpoint pointers of log[0]).</summary>
    public JournalHostInfo HostInfo { get; }
}