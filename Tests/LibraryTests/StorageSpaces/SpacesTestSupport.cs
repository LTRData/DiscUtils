using System;
using System.IO;
using System.Security.Cryptography;
using DiscUtils;
using DiscUtils.Complete;

namespace LibraryTests.StorageSpaces;

/// <summary>Shared checks of the Storage Spaces tests; those that read the dataset's fixtures are in <c>SpacesTestSupport.Fixtures.cs</c>.</summary>
internal static partial class SpacesTestSupport
{
    /// <summary>The namespace of the volume identities (the package README's "Volume identities").</summary>
    public static readonly Guid IdentityNamespace = new Guid("e9c4529b-b21f-4308-8be0-b0b358c80f8a");

    /// <summary>
    ///     The documented identity of a volume of a space: a version 5 UUID (SHA-1) in <see cref="IdentityNamespace" /> of the pool id, the
    ///     space's VirtualDiskId (both in RFC byte order) and the partition number as a little-endian int32 (0 for the whole space). Computed
    ///     here from the recipe, not by the library.
    /// </summary>
    public static Guid ExpectedIdentity(Guid poolId, Guid spaceId, int index)
    {
        var name = new byte[16 + 16 + 16 + 4];
        RfcBytes(IdentityNamespace).CopyTo(name, 0);
        RfcBytes(poolId).CopyTo(name, 16);
        RfcBytes(spaceId).CopyTo(name, 32);
        BitConverter.GetBytes(index).CopyTo(name, 48);

        if (!BitConverter.IsLittleEndian)
        {
            Array.Reverse(name, 48, 4);
        }

        byte[] hash;

        using (var sha1 = SHA1.Create())
        {
            hash = sha1.ComputeHash(name);
        }

        var uuid = new byte[16];
        Array.Copy(hash, uuid, 16);
        uuid[6] = (byte)((uuid[6] & 0x0F) | 0x50);
        uuid[8] = (byte)((uuid[8] & 0x3F) | 0x80);

        // RFC (big-endian) order to System.Guid's mixed-endian layout.
        Array.Reverse(uuid, 0, 4);
        Array.Reverse(uuid, 4, 2);
        Array.Reverse(uuid, 6, 2);
        return new Guid(uuid);
    }

    /// <summary><see cref="LogicalVolumeInfo.Identity" /> of a volume with GUID <paramref name="id" />.</summary>
    public static string VolumeIdentity(Guid id) => "VLG" + id.ToString("B");

    /// <summary>The status a space should have from Windows' <c>HealthStatus</c> (0 healthy, 1 warning, 2 unhealthy).</summary>
    public static LogicalVolumeStatus StatusOf(int healthStatus) => healthStatus switch
    {
        0 => LogicalVolumeStatus.Healthy,
        1 => LogicalVolumeStatus.FailedRedundancy,
        _ => LogicalVolumeStatus.Failed
    };

    /// <summary>Registers every provider of the DiscUtils meta-package, as an application using it would.</summary>
    public static void Register() => SetupHelper.SetupComplete();

    public static void ReadExactly(Stream stream, byte[] buffer, int count)
    {
        var done = 0;

        while (done < count)
        {
            var read = stream.Read(buffer, done, count - done);
            Assert.True(read > 0, $"End of stream at {stream.Position}, {count - done} bytes short.");
            done += read;
        }
    }

    internal static byte[] RfcBytes(Guid guid)
    {
        var bytes = guid.ToByteArray();
        Array.Reverse(bytes, 0, 4);
        Array.Reverse(bytes, 4, 2);
        Array.Reverse(bytes, 6, 2);
        return bytes;
    }
}
