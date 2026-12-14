#if NET8_0_OR_GREATER
using System.Runtime.CompilerServices;
#endif

namespace DiscUtils.StorageSpaces.Disks.Internal;

#if NET8_0_OR_GREATER
/// <summary>16 bytes as stored.</summary>
[InlineArray(16)]
internal struct Bytes16
{
    private byte _element0;
}
#else
// Inline arrays need .NET 8. Before that, two 8-byte fields hold the same 16 stored bytes, in stored order, and keep the struct
// blittable and 16 bytes long for the fixed layouts read with MemoryMarshal. GuidBE reads the bytes back with MemoryMarshal.Write.
#pragma warning disable CS0649 // Only ever filled by MemoryMarshal.Read of the containing layout.
/// <summary>16 bytes as stored.</summary>
internal readonly struct Bytes16
{
    /// <summary>Stored bytes 0–7, in memory order.</summary>
    internal readonly ulong Low;

    /// <summary>Stored bytes 8–15, in memory order.</summary>
    internal readonly ulong High;
}
#endif