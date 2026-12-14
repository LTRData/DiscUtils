using System.Globalization;
#if NET8_0_OR_GREATER
using System.Numerics;
#endif
using DiscUtils.Streams;
using LTRData.Extensions.Compatibility;

namespace DiscUtils.ReFs.Entries;

/// <summary>
///     The 128-bit file id of a ReFS file or directory, as Windows reports it in <c>FILE_ID_INFO</c> and <c>fsutil file queryFileID</c>: the id of the
///     directory whose table holds the file's record and the file's number within that directory. A directory's id is its own table id with number 0.
/// </summary>
/// <remarks>
///     <para>
///         In the <c>FILE_ID_128</c> bytes the number comes first (bytes 0 to 7) and the directory second (bytes 8 to 15), so read as one little-endian
///         128-bit value the directory is the high half (<see cref="ToString" />).
///     </para>
///     <para>
///         <see cref="ToInt64" /> gives the 64-bit form Windows reports in <c>FileInternalInformation</c>, <c>GetFileInformationByHandle</c>, the
///         <c>FileIdBothDirectoryInformation</c> listings and USN V2 records. It packs both halves reversibly and is -1 when they do not fit. The packing
///         matches current Windows; what older Windows versions report was not checked.
///     </para>
/// </remarks>
/// <param name="Directory">The id of the directory whose table holds the record (bytes 8 to 15 of <c>FILE_ID_128</c>).</param>
/// <param name="Index">The file's number within <paramref name="Directory" />, never reused there (bytes 0 to 7 of <c>FILE_ID_128</c>); 0 for a directory.</param>
public readonly record struct ReFsFileId(ulong Directory, ulong Index)
{
    /// <summary>The 64-bit id of a file whose 128-bit id cannot be packed (Windows' <c>FILE_INVALID_FILE_ID</c>).</summary>
    public const long Invalid = -1;

    private const int NibbleShift = 60;
    private const ulong PackedMask = (1UL << NibbleShift) - 1;

    /// <summary>The id of the 16 bytes of <c>FILE_ID_128</c> (<see cref="Index" /> then <see cref="Directory" />, little-endian).</summary>
    public static ReFsFileId FromBytes(ReadOnlySpan<byte> bytes) =>
        new(EndianUtilities.ToUInt64LittleEndian(bytes.Slice(8, 8)), EndianUtilities.ToUInt64LittleEndian(bytes.Slice(0, 8)));

    /// <summary>
    ///     The 64-bit form: <c>(shift / 4) &lt;&lt; 60 | Index &lt;&lt; shift | Directory</c>, where shift is the bit length of <see cref="Directory" />
    ///     rounded up to a multiple of 4. 0 when <see cref="Directory" /> is 0; <see cref="Invalid" /> when shift exceeds 60 or <see cref="Index" />
    ///     does not fit below bit 60 (a 60-bit directory id of all ones with number 0 also packs to -1, as in Windows).
    /// </summary>
    public long ToInt64()
    {
        if (Directory == 0)
        {
            return 0;
        }

        var shift = (BitLength(Directory) + 3) & ~3;

        if (shift > NibbleShift || (Index >> (NibbleShift - shift)) != 0)
        {
            return Invalid;
        }

        return unchecked((long)(((ulong)(shift / 4) << NibbleShift) | (Index << shift) | Directory));
    }

    /// <summary>
    ///     Unpacks a 64-bit id made by <see cref="ToInt64" /> (or reported by Windows). False for <see cref="Invalid" /> and for values packing cannot
    ///     produce (a zero width nibble, or a directory field whose top nibble is zero). 0 gives the zero id.
    /// </summary>
    public static bool TryFromInt64(long value, out ReFsFileId id)
    {
        id = default;

        if (value == 0)
        {
            return true;
        }

        var bits = unchecked((ulong)value);
        var shift = (int)(bits >> NibbleShift) * 4;

        if (value == Invalid || shift == 0 || shift > NibbleShift)
        {
            return false;
        }

        var directory = bits & ((1UL << shift) - 1);

        if (directory >> (shift - 4) == 0)
        {
            return false;
        }

        id = new ReFsFileId(directory, (bits & PackedMask) >> shift);
        return true;
    }

    /// <summary>The 16 bytes of <c>FILE_ID_128</c>: <see cref="Index" /> then <see cref="Directory" />, little-endian.</summary>
    public byte[] ToByteArray()
    {
        var bytes = new byte[16];
        EndianUtilities.WriteBytesLittleEndian(Index, bytes, 0);
        EndianUtilities.WriteBytesLittleEndian(Directory, bytes, 8);
        return bytes;
    }

    /// <summary>Parses the form <see cref="ToString" /> gives (and fsutil prints): <c>0x</c> and up to 32 hex digits.</summary>
    public static ReFsFileId Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var digits = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text.Substring(2) : text;

        if (digits.Length is 0 or > 32)
        {
            throw new FormatException($"'{text}' is not a 128-bit hexadecimal file id.");
        }

        var split = Math.Max(0, digits.Length - 16);
        var directory = split == 0 ? 0 : ulong.Parse(digits.Substring(0, split), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        return new ReFsFileId(directory, ulong.Parse(digits.Substring(split), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
    }

    /// <summary>The id as <c>fsutil file queryFileID</c> prints it: <c>0x</c>, then <see cref="Directory" /> and <see cref="Index" /> as 16 hex digits each.</summary>
    public override string ToString() => string.Format(CultureInfo.InvariantCulture, "0x{0:x16}{1:x16}", Directory, Index);

#if NET7_0_OR_GREATER
    /// <summary>The id of a 128-bit value (directory in the high half).</summary>
    public ReFsFileId(UInt128 value) : this((ulong)(value >> 64), (ulong)value) { }

    /// <summary>The id as one 128-bit value, <see cref="Directory" /> in the high half: the <c>FILE_ID_128</c> bytes read little-endian.</summary>
    public UInt128 ToUInt128() => new(Directory, Index);

    /// <summary>The id as one 128-bit value (<see cref="ToUInt128" />); lossless.</summary>
    public static implicit operator UInt128(ReFsFileId id) => id.ToUInt128();

    /// <summary>The id of a 128-bit value (directory in the high half); lossless.</summary>
    public static implicit operator ReFsFileId(UInt128 value) => new(value);
#endif

    private static int BitLength(ulong value)
    {
#if NET8_0_OR_GREATER
        return 64 - BitOperations.LeadingZeroCount(value);
#else
        var length = 0;

        while (value != 0)
        {
            value >>= 1;
            length++;
        }

        return length;
#endif
    }
}