using System.Runtime.InteropServices;

namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>
///     A journal LSN (8 bytes): +0 u32 sector offset in the log region, +4 u32 lap (incremented on each wrap). Compared as a
///     u64, so the lap orders first. The null LSN is 0 and the invalid LSN is all ones.
/// </summary>
/// <param name="Value">The LSN as a u64 (lap in the high half).</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct JournalLsn(ulong Value) : IComparable<JournalLsn>
{
    /// <summary>The null LSN (0).</summary>
    public static JournalLsn Null => default;

    /// <summary>The invalid LSN (all ones).</summary>
    public static JournalLsn Invalid => new JournalLsn(ulong.MaxValue);

    /// <summary>Builds an LSN from its halves.</summary>
    public JournalLsn(uint offset, uint lap) : this(((ulong)lap << 32) | offset) { }

    /// <summary>+0: sector offset in the log region.</summary>
    public uint Offset => unchecked((uint)Value);

    /// <summary>+4: lap.</summary>
    public uint Lap => (uint)(Value >> 32);

    /// <summary>The USN of an entry at this LSN: byte +4 (the low byte of the lap), stored in the last byte of every sector.</summary>
    public byte Usn => unchecked((byte)Lap);

    /// <inheritdoc />
    public int CompareTo(JournalLsn other) => Value.CompareTo(other.Value);

    /// <summary>Compares as u64.</summary>
    public static bool operator <(JournalLsn left, JournalLsn right) => left.Value < right.Value;

    /// <summary>Compares as u64.</summary>
    public static bool operator >(JournalLsn left, JournalLsn right) => left.Value > right.Value;

    /// <summary>Compares as u64.</summary>
    public static bool operator <=(JournalLsn left, JournalLsn right) => left.Value <= right.Value;

    /// <summary>Compares as u64.</summary>
    public static bool operator >=(JournalLsn left, JournalLsn right) => left.Value >= right.Value;

    /// <inheritdoc />
    public override string ToString() => $"{Lap}:{Offset}";
}