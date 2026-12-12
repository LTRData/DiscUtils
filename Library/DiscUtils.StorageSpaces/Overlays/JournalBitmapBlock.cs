using System.Buffers.Binary;
using DiscUtils.StorageSpaces.Overlays.Internal;

namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>
///     The row-valid bitmap of one parity slab in a bitmap record's payload (as Windows writes it from the parity layout's row-valid
///     state, and at replay hands each block back to the parity layout of its slab, decoded with the bitmap encoding).
///     <para>
///         Layout: +0x00 u64 slab start, +0x08 u32 encoding, +0x0C u32 data length, +0x10 data. The next block
///         starts (length + 23) &amp; ~7 bytes later. Bit i covers stripe row i of the slab (data columns × interleave bytes).
///     </para>
/// </summary>
internal readonly ref struct JournalBitmapBlock
{
    /// <summary>Bytes before the data.</summary>
    public const int HeaderSize = 16;

    /// <summary>Parses a block; <paramref name="data" /> must hold at least <see cref="HeaderSize" /> bytes (see <see cref="TryParse" />).</summary>
    private JournalBitmapBlock(ReadOnlySpan<byte> data, uint length)
    {
        SlabStart = BinaryPrimitives.ReadUInt64LittleEndian(data);
        // The field is a u32 here; a value past the u16 encodings is no encoding (the decoder rejects it).
        var encoding = BinaryPrimitives.ReadUInt32LittleEndian(data[0x08..]);
        Encoding = encoding <= ushort.MaxValue ? (BitmapEncoding)encoding : default;
        Length = length;
        Data = data.Slice(HeaderSize, (int)length);
    }

    /// <summary>+0x00: start of the slab (virtual offset in the space).</summary>
    public ulong SlabStart { get; }

    /// <summary>+0x08: encoding (u32 here; 1 raw, 2 run-length, 3 all set).</summary>
    public BitmapEncoding Encoding { get; }

    /// <summary>+0x0C: bytes of data.</summary>
    public uint Length { get; }

    /// <summary>+0x10: the encoded bitmap.</summary>
    public ReadOnlySpan<byte> Data { get; }

    /// <summary>Bytes from this block to the next: (length + 23) &amp; ~7.</summary>
    public int Stride => (int)((Length + 23) & ~7u);

    /// <summary>Parses the block at the start of <paramref name="data" />; false when it does not fit.</summary>
    public static bool TryParse(ReadOnlySpan<byte> data, out JournalBitmapBlock block)
    {
        block = default;

        if (data.Length < HeaderSize)
        {
            return false;
        }

        var length = BinaryPrimitives.ReadUInt32LittleEndian(data[0x0C..]);

        if (length > (uint)(data.Length - HeaderSize))
        {
            return false;
        }

        block = new JournalBitmapBlock(data, length);
        return true;
    }
}