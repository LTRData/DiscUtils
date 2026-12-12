using System.Buffers.Binary;
using System.Runtime.InteropServices;
using DiscUtils.Internal;
using DiscUtils.Streams;

namespace DiscUtils.StorageSpaces.Overlays.Internal;

/// <summary>
///     The 0x30-byte prefix every unit of a slot-log area starts with: the "SPVDT" and "SPCACHE" headers, the "SPCHECK" checkpoints
///     and the "SPSLOT" slots (little-endian). A unit is valid when Windows accepts it as it reads it: signature, device GUID,
///     <c>0x30 ≤ size ≤ unit</c> and the CRC32 over <c>size</c> bytes with the CRC field taken as zero. Windows reads an invalid unit as
///     zeros (sequence 0).
/// </summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct SlotUnitHeader
{
    /// <summary>Size of the prefix.</summary>
    public const int Size = 0x30;

    /// <summary>"SPVDT": the valid-data table header.</summary>
    public const ulong VdtSignature = 0x5444565053;

    /// <summary>"SPCACHE": the write-back cache header.</summary>
    public const ulong CacheSignature = 0x45484341435053;

    /// <summary>"SPCHECK": a checkpoint.</summary>
    public const ulong CheckpointSignature = 0x4B434548435053;

    /// <summary>"SPSLOT": a slot.</summary>
    public const ulong SlotSignature = 0x544F4C535053;

    /// <summary>Reads the prefix of <paramref name="unit" /> (at least <see cref="Size" /> bytes).</summary>
    public SlotUnitHeader(ReadOnlySpan<byte> unit)
    {
        Signature = BinaryPrimitives.ReadUInt64LittleEndian(unit);
        DeviceId = EndianUtilities.ToGuidLittleEndian(unit.Slice(0x08, 16));
        Version = BinaryPrimitives.ReadUInt32LittleEndian(unit[0x18..]);
        UnitSize = BinaryPrimitives.ReadUInt32LittleEndian(unit[0x1C..]);
        Flags = BinaryPrimitives.ReadUInt32LittleEndian(unit[0x20..]);
        Checksum = BinaryPrimitives.ReadUInt32LittleEndian(unit[0x24..]);
        Sequence = BinaryPrimitives.ReadUInt64LittleEndian(unit[0x28..]);
    }

    /// <summary>+0x00, u64: the signature, an ASCII string padded with zeros.</summary>
    public ulong Signature { get; }

    /// <summary>+0x08, GUID: the device (the parent space's virtual disk GUID).</summary>
    public Guid DeviceId { get; }

    /// <summary>+0x18, u32: version (1).</summary>
    public uint Version { get; }

    /// <summary>+0x1C, u32: bytes covered by the checksum (header size, checkpoint header size or slot size).</summary>
    public uint UnitSize { get; }

    /// <summary>+0x20, u32: flags; their meaning depends on the unit (<see cref="CheckpointFlags" />, <see cref="SlotFlags" />).</summary>
    public uint Flags { get; }

    /// <summary>+0x24, u32: CRC32 over <see cref="UnitSize" /> bytes with this field taken as zero.</summary>
    public uint Checksum { get; }

    /// <summary>+0x28, u64: sequence; checkpoints and slots share one counter. 1 in the SPVDT and SPCACHE headers.</summary>
    public ulong Sequence { get; }

    /// <summary>
    ///     Whether <paramref name="unit" /> is a valid unit with <paramref name="signature" /> for <paramref name="deviceId" />, at most
    ///     <paramref name="maxSize" /> bytes long.
    /// </summary>
    public static bool IsValid(ReadOnlySpan<byte> unit, ulong signature, Guid deviceId, uint maxSize)
    {
        if (unit.Length < Size)
        {
            return false;
        }

        var header = new SlotUnitHeader(unit);
        return header.Signature == signature && header.DeviceId == deviceId && header.UnitSize >= Size && header.UnitSize <= maxSize
               && header.UnitSize <= (uint)unit.Length && header.Checksum == Crc(unit[..(int)header.UnitSize]);
    }

    /// <summary>CRC32 (<c>RtlComputeCrc32</c>) of a unit with its checksum field (+0x24) taken as zero.</summary>
    public static uint Crc(ReadOnlySpan<byte> unit)
    {
        var crc = new Crc32LittleEndian(Crc32Algorithm.Common);
        crc.Process(unit[..0x24]);
        crc.Process([0, 0, 0, 0]);
        crc.Process(unit[0x28..]);
        return crc.Value;
    }
}