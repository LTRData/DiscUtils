namespace DiscUtils.StorageSpaces.Records.Internal;

/// <summary>
///     One field of a record's wire format (a field descriptor, 12 bytes): +0x00 u32 type, +0x04 u16 destination size, +0x06 u16 wire
///     width, +0x08 u16 destination offset in the record as Windows holds it, +0x0A u16 0.
/// </summary>
/// <param name="Type">How the field is encoded.</param>
/// <param name="DestSize">Size of the destination field (for <see cref="WireFieldType.Blob" />, the offset of its count).</param>
/// <param name="WireWidth">Bytes on the wire for fixed-width fields.</param>
/// <param name="DestOffset">Offset of the field in the record as Windows holds it (the offsets this library's records use).</param>
internal readonly record struct WireField(WireFieldType Type, ushort DestSize, ushort WireWidth, ushort DestOffset);