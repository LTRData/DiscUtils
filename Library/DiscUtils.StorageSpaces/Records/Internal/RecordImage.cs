using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using DiscUtils.Streams;
#if !NET8_0_OR_GREATER
using DiscUtils.StorageSpaces.Compat;
#endif

namespace DiscUtils.StorageSpaces.Records.Internal;

/// <summary>
///     A record body decoded the way Windows decodes it: Windows' decoder writes each field into its own copy of the record at the
///     field's destination offset, little-endian. This image is that copy; the typed records read their fields from it by those
///     offsets. Strings, blobs and lists, which Windows allocates separately, are kept beside it by destination offset.
/// </summary>
internal sealed class RecordImage
{
    /// <summary>Covers every destination offset of every table, and the blob counts of the pool and space records.</summary>
    private const int ImageSize = 0x140;

    private readonly Dictionary<ushort, byte[]> _blobs = [];

    private readonly byte[] _image = new byte[ImageSize];
    private readonly Dictionary<ushort, string> _strings = [];
    private int _position;

    private RecordImage(ReadOnlyMemory<byte> body)
    {
        Body = body;
    }

    /// <summary>The record body as stored.</summary>
    public ReadOnlyMemory<byte> Body { get; }

    /// <summary>True when every body byte was consumed (Windows requires this of a record).</summary>
    public bool IsComplete => _position == Body.Length;

    /// <summary>Bytes of the body not decoded yet.</summary>
    public int Remaining => Body.Length - _position;

    /// <summary>The record as Windows holds it, for fix-ups.</summary>
    public Span<byte> Raw => _image;

    /// <summary>
    ///     True when <paramref name="count" /> list entries of at least <paramref name="minimumEntrySize" /> bytes each can still fit in the
    ///     undecoded rest of the body. Checked before a list is allocated from a stored count; divides rather than multiplies so it cannot overflow.
    /// </summary>
    public bool FitsEntries(uint count, int minimumEntrySize) => count <= (uint)Remaining / (uint)minimumEntrySize;

    /// <summary>
    ///     Decodes the record id (one v32 field, as every record starts) and then the type's fields; the caller decodes
    ///     the lists that follow with <see cref="TryDecode(ReadOnlySpan{WireField}, Span{byte})" />.
    /// </summary>
    public static bool TryCreate(ReadOnlyMemory<byte> body, ReadOnlySpan<WireField> fields, [NotNullWhen(true)] out RecordImage? image, out uint recordId)
    {
        image = new RecordImage(body);
        Span<byte> id = stackalloc byte[0x20];
        recordId = 0;

        if (fields.IsEmpty || !image.TryDecode(RecordFieldTables.RecordId, id) || !image.TryDecode(fields, image._image))
        {
            image = null;
            return false;
        }

        recordId = BinaryPrimitives.ReadUInt32LittleEndian(id[0x18..]);
        return true;
    }

    /// <summary>Decodes a structure that has no record id (a drive or store header body); trailing bytes are allowed.</summary>
    public static bool TryCreateRaw(ReadOnlyMemory<byte> body, ReadOnlySpan<WireField> fields, [NotNullWhen(true)] out RecordImage? image)
    {
        image = new RecordImage(body);

        if (fields.IsEmpty || !image.TryDecode(fields, image._image))
        {
            image = null;
            return false;
        }

        return true;
    }

    /// <summary>Decodes more fields from the current position into <paramref name="destination" /> (a list entry, for example).</summary>
    public bool TryDecode(ReadOnlySpan<WireField> fields, Span<byte> destination)
    {
        var wire = Body.Span;

        foreach (var field in fields)
        {
            var dest = destination[field.DestOffset..];

            switch (field.Type)
            {
                case WireFieldType.UInt8 or WireFieldType.UInt16 or WireFieldType.UInt32 or WireFieldType.UInt64:
                    if (!TryTake(wire, field.WireWidth, out var fixedBytes))
                    {
                        return false;
                    }

                    CopyReversed(fixedBytes, dest);
                    break;

                case WireFieldType.Byte:
                    if (!TryTake(wire, field.WireWidth, out var oneByte))
                    {
                        return false;
                    }

                    dest[..field.DestSize].Clear();
                    CopyReversed(oneByte, dest);
                    break;

                case WireFieldType.V32 or WireFieldType.V64:
                    if (!TryTake(wire, 1, out var length) || length[0] > field.DestSize || !TryTake(wire, length[0], out var variable))
                    {
                        return false;
                    }

                    dest[..field.DestSize].Clear();
                    CopyReversed(variable, dest);
                    break;

                case WireFieldType.Blob:
                    if (!TryTake(wire, 2, out var blobCount) || !TryTake(wire, BinaryPrimitives.ReadUInt16BigEndian(blobCount), out var blob))
                    {
                        return false;
                    }

                    // The count goes to the record's own offset DestSize, as Windows' decoder stores it.
                    BinaryPrimitives.WriteUInt16LittleEndian(destination[field.DestSize..], (ushort)blob.Length);
                    _blobs[field.DestOffset] = blob.ToArray();
                    break;

                case WireFieldType.String:
                    if (!TryTake(wire, 2, out var charCount) || !TryTake(wire, 2 * BinaryPrimitives.ReadUInt16BigEndian(charCount), out var chars))
                    {
                        return false;
                    }

                    _strings[field.DestOffset] = DecodeString(chars);
                    break;

                case WireFieldType.Guid:
                    if (!TryTake(wire, 16, out var guid))
                    {
                        return false;
                    }

                    EndianUtilities.WriteBytesLittleEndian(EndianUtilities.ToGuidBigEndian(guid), dest);
                    break;

                case WireFieldType.Log2:
                    // A C# uint shift masks the count to five bits even in a checked build. Only FF denotes zero.
                    if (!TryTake(wire, 1, out var shift) || shift[0] is >= 32 and not 0xFF)
                    {
                        return false;
                    }

                    BinaryPrimitives.WriteUInt32LittleEndian(dest, shift[0] == 0xFF ? 0u : 1u << shift[0]);
                    break;

                case WireFieldType.Skip:
                    if (!TryTake(wire, field.WireWidth, out _))
                    {
                        return false;
                    }

                    break;

                default:
                    return false;
            }
        }

        return true;
    }

    private bool TryTake(ReadOnlySpan<byte> wire, int count, out ReadOnlySpan<byte> bytes)
    {
        if (count > wire.Length - _position)
        {
            bytes = default;
            return false;
        }

        bytes = wire.Slice(_position, count);
        _position += count;
        return true;
    }

    private static void CopyReversed(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        for (var i = 0; i < source.Length; i++)
        {
            destination[i] = source[source.Length - 1 - i];
        }
    }

    private static string DecodeString(ReadOnlySpan<byte> bigEndianUtf16)
    {
        var count = bigEndianUtf16.Length / 2;

        if (count > 0 && BinaryPrimitives.ReadUInt16BigEndian(bigEndianUtf16[^2..]) == 0)
        {
            count--;
        }

        return string.Create(count, bigEndianUtf16.ToArray(), static (chars, bytes) =>
        {
            for (var i = 0; i < chars.Length; i++)
            {
                chars[i] = (char)BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(2 * i));
            }
        });
    }

    public byte U8(int offset) => _image[offset];

    public ushort U16(int offset) => EndianUtilities.ToUInt16LittleEndian(_image, offset);

    public uint U32(int offset) => EndianUtilities.ToUInt32LittleEndian(_image, offset);

    public ulong U64(int offset) => EndianUtilities.ToUInt64LittleEndian(_image, offset);

    public Guid Guid(int offset) => EndianUtilities.ToGuidLittleEndian(_image, offset);

    public void SetU32(int offset, uint value) => EndianUtilities.WriteBytesLittleEndian(value, _image, offset);

    public void SetU64(int offset, ulong value) => EndianUtilities.WriteBytesLittleEndian(value, _image, offset);

    public void SetU16(int offset, ushort value) => EndianUtilities.WriteBytesLittleEndian(value, _image, offset);

    public string String(int offset) => _strings.GetValueOrDefault((ushort)offset, "");

    public ReadOnlyMemory<byte> Blob(int offset) => _blobs.TryGetValue((ushort)offset, out var blob) ? blob : ReadOnlyMemory<byte>.Empty;

    /// <summary>Decodes <paramref name="count" /> GUID entries (the GUID entry table) that follow the fields.</summary>
    public bool TryDecodeGuids(uint count, out Guid[] guids)
    {
        if (!FitsEntries(count, 16))
        {
            guids = [];
            return false;
        }

        guids = new Guid[count];
        Span<byte> entry = stackalloc byte[16];

        for (var i = 0; i < guids.Length; i++)
        {
            if (!TryDecode(RecordFieldTables.GuidEntry, entry))
            {
                return false;
            }

            guids[i] = EndianUtilities.ToGuidLittleEndian(entry);
        }

        return true;
    }
}