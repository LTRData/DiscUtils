using System.Buffers.Binary;

namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>
///     The host info of a log (40 bytes at control area +0x40; Windows reads it when it opens the journal and writes it with each
///     journal checkpoint).
///     <para>
///         Layout: +0x00 u32 size (0 or 40), +0x04 u32 zero, +0x08 newest checkpoint (<see cref="JournalCheckpointPointer" />), +0x18 the
///         checkpoint before it.
///     </para>
/// </summary>
internal readonly struct JournalHostInfo
{
    /// <summary>Bytes of the host info.</summary>
    public const int Size = 40;

    /// <summary>Parses the host info.</summary>
    public JournalHostInfo(ReadOnlySpan<byte> data)
    {
        Length = BinaryPrimitives.ReadUInt32LittleEndian(data);
        Field04 = BinaryPrimitives.ReadUInt32LittleEndian(data[0x04..]);
        Newest = new JournalCheckpointPointer(data.Slice(0x08, JournalCheckpointPointer.Size));
        Previous = new JournalCheckpointPointer(data.Slice(0x18, JournalCheckpointPointer.Size));
    }

    /// <summary>+0x00: size, 0 (none written) or 40; Windows rejects any other when it opens the journal.</summary>
    public uint Length { get; }

    /// <summary>+0x04: zero.</summary>
    public uint Field04 { get; }

    /// <summary>+0x08: the newest checkpoint.</summary>
    public JournalCheckpointPointer Newest { get; }

    /// <summary>+0x18: the checkpoint before it (the fallback when the newest does not validate).</summary>
    public JournalCheckpointPointer Previous { get; }
}