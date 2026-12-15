#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value
#if !NET8_0_OR_GREATER
using System.Runtime.InteropServices;
using DiscUtils.Streams;
#endif

namespace DiscUtils.StorageSpaces.Disks.Internal;

/// <summary>A GUID stored big-endian (all three integer parts), as the records' field encoding stores GUIDs.</summary>
internal readonly struct GuidBE
{
    private readonly Bytes16 _stored;

#if NET8_0_OR_GREATER
    /// <summary>The value.</summary>
    public Guid Value => new Guid(_stored, true);
#else
    /// <summary>The value.</summary>
    public Guid Value
    {
        get
        {
            // No Guid(ReadOnlySpan<byte>, bool) before .NET 8. Put the stored bytes back in order and read them big-endian.
            Span<byte> bytes = stackalloc byte[16];
            var low = _stored.Low;
            var high = _stored.High;
            MemoryMarshal.Write(bytes, ref low);
            MemoryMarshal.Write(bytes[8..], ref high);
            return EndianUtilities.ToGuidBigEndian(bytes);
        }
    }
#endif
}