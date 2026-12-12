namespace DiscUtils.StorageSpaces.Records.Internal;

/// <summary>
///     The wire encoding of one record field (field descriptor +0x00, u32), as Windows' record decoder reads it.
///     Metadata store integers are big-endian.
/// </summary>
internal enum WireFieldType : uint
{
    /// <summary>Big-endian integer of <see cref="WireField.WireWidth" /> bytes (1).</summary>
    UInt8 = 1,

    /// <summary>Big-endian integer of <see cref="WireField.WireWidth" /> bytes (2).</summary>
    UInt16 = 2,

    /// <summary>Big-endian integer of <see cref="WireField.WireWidth" /> bytes (4).</summary>
    UInt32 = 3,

    /// <summary>Variable integer: a length byte N (at most the destination size), then N big-endian bytes.</summary>
    V32 = 4,

    /// <summary>Big-endian integer of <see cref="WireField.WireWidth" /> bytes (8).</summary>
    UInt64 = 5,

    /// <summary>Variable integer like <see cref="V32" />, up to 8 bytes.</summary>
    V64 = 6,

    /// <summary>Byte array: big-endian u16 count, then the bytes. The count is also stored at destination offset <see cref="WireField.DestSize" />.</summary>
    Blob = 7,

    /// <summary>UTF-16 string: big-endian u16 count of code units including the NUL, then big-endian code units.</summary>
    String = 8,

    /// <summary>GUID: Data1 big-endian u32, Data2 and Data3 big-endian u16, Data4 as is.</summary>
    Guid = 9,

    /// <summary>One byte n: the value is 1 &lt;&lt; n, and 0xFF is 0.</summary>
    Log2 = 10,

    /// <summary>One byte, zero-extended to the destination size.</summary>
    Byte = 11,

    /// <summary><see cref="WireField.WireWidth" /> bytes skipped.</summary>
    Skip = 12
}