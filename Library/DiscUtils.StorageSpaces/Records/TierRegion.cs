using System.Runtime.InteropServices;

namespace DiscUtils.StorageSpaces.Records;

/// <summary>A byte range of a space's virtual offsets that a tier holds (a tier region entry: two big-endian u64).</summary>
/// <param name="Start">+0x00: first virtual offset.</param>
/// <param name="Length">+0x08: length in bytes.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct TierRegion(ulong Start, ulong Length);