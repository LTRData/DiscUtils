using System.Buffers.Binary;
using System.Security.Cryptography;
#if !NET8_0_OR_GREATER
using DiscUtils.StorageSpaces.Compat;
#endif
using DiscUtils.Streams;

namespace DiscUtils.StorageSpaces.Volumes.Internal;

/// <summary>
///     Stable volume GUIDs for volumes that have no GUID of their own: a whole space, or an MBR partition inside one. Each is a name-based
///     UUID (RFC 9562 §5.5, version 5, SHA-1) in the namespace <see cref="Namespace" />, over the name
///     <c>pool id ‖ space VirtualDiskId ‖ index</c>: both GUIDs in RFC (big-endian) byte order, the index as a 4-byte little-endian integer,
///     0 for the whole space and the 1-based partition number otherwise. The same pool and space give the same GUID in every process.
/// </summary>
internal static class VolumeIdentity
{
    /// <summary>The namespace of these GUIDs, chosen at random for this library.</summary>
    public static readonly Guid Namespace = new Guid("e9c4529b-b21f-4308-8be0-b0b358c80f8a");

    /// <summary>The GUID of volume <paramref name="index" /> (0: the whole space) of a space.</summary>
    public static Guid Derive(Guid poolId, Guid spaceId, int index)
    {
        Span<byte> name = stackalloc byte[(16 * 3) + 4];
        EndianUtilities.WriteBytesBigEndian(Namespace, name.Slice(0, 16));
        EndianUtilities.WriteBytesBigEndian(poolId, name.Slice(16, 16));
        EndianUtilities.WriteBytesBigEndian(spaceId, name.Slice(32, 16));
        BinaryPrimitives.WriteInt32LittleEndian(name.Slice(48), index);

        // RFC 9562 §5.5 prescribes SHA-1 for version 5; it is an identifier here, not a security measure.
#pragma warning disable CA5350
        using var sha1 = SHA1.Create();
#pragma warning restore CA5350
        Span<byte> hash = stackalloc byte[20];
        if (!sha1.TryComputeHash(name, hash, out _))
        {
            throw new InvalidOperationException("SHA-1 did not produce a hash.");
        }

        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return EndianUtilities.ToGuidBigEndian(hash.Slice(0, 16));
    }
}