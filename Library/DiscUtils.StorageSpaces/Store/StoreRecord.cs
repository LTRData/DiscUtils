using System.Buffers.Binary;
using DiscUtils.StorageSpaces.Enums;

namespace DiscUtils.StorageSpaces.Store;

/// <summary>
///     One record of a metadata store, reassembled from its blocks as Windows does when it loads the store.
///     <para>
///         Block (64 bytes): +0x00 "SDBB", +0x04 u32 own block index, +0x08 u32 record id (0 = free), +0x0C u16 fragment index, +0x0E u16
///         fragment count, then 48 data bytes. Fragment 0 starts with the record header (8 bytes: u8 type, u8 version, 2 bytes, u16 flags, u16 body
///         length) and carries 40 body bytes; fragment i carries 48 at body offset i·48 − 8. Big-endian.
///     </para>
/// </summary>
internal sealed class StoreRecord
{
    /// <summary>Bytes of the record header in fragment 0.</summary>
    public const int HeaderSize = 8;

    internal StoreRecord(uint blockRecordId, ReadOnlySpan<byte> header, ReadOnlyMemory<byte> body)
    {
        BlockRecordId = blockRecordId;
        Type = (RecordType)header[0];
        Version = header[1];
        Field2 = BinaryPrimitives.ReadUInt16BigEndian(header[2..]);
        Flags = (RecordFlags)BinaryPrimitives.ReadUInt16BigEndian(header[4..]);
        Body = body;
    }

    /// <summary>Block +0x08: the store's record id for the blocks of this record.</summary>
    public uint BlockRecordId { get; }

    /// <summary>Header +0x00: record type.</summary>
    public RecordType Type { get; }

    /// <summary>Header +0x01: record version.</summary>
    public byte Version { get; }

    /// <summary>Header +0x02: two bytes the loader skips.</summary>
    public ushort Field2 { get; }

    /// <summary>Header +0x04: flags.</summary>
    public RecordFlags Flags { get; }

    /// <summary>The body (header +0x06 gives its length), decoded by the type's field table.</summary>
    public ReadOnlyMemory<byte> Body { get; }
}