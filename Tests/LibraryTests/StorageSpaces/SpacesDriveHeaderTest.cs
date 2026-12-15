using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using DiscUtils.Internal;
using DiscUtils.StorageSpaces.Disks;
using DiscUtils.StorageSpaces.Disks.Internal;
using DiscUtils.StorageSpaces.Enums;

namespace LibraryTests.StorageSpaces;

/// <summary>
///     Two framework-dependent parts of the drive header path, without the dataset: the CRC-32 (DiscUtils' <c>Crc32LittleEndian</c>)
///     and the big-endian GUIDs over <c>Bytes16</c> (an inline array from .NET 8, two <c>ulong</c> fields before). The header is synthetic: its fields are placed by the documented
///     layout, not taken from a Windows pool.
/// </summary>
public class SpacesDriveHeaderTest
{
    private static readonly Guid PoolId = new Guid("00112233-4455-6677-8899-aabbccddeeff");
    private static readonly Guid DriveId = new Guid("10213243-5465-7687-98a9-bacbdcedfe0f");
    private static readonly Guid SplitId = new Guid("f0e1d2c3-b4a5-9687-7869-5a4b3c2d1e0f");

    [Fact]
    public void Crc32_HasTheStandardCheckValue()
    {
        var data = Encoding.ASCII.GetBytes("123456789");
        Assert.Equal(0xCBF43926u, Crc32LittleEndian.Compute(Crc32Algorithm.Common, data));
        Assert.Equal(0xCBF43926u, ReferenceCrc32(data));
    }

    [Fact]
    public void HeaderCrc_IsCrc32OfTheHeaderWithItsChecksumZeroed()
    {
        var header = Header(3);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0x0C), 0xDEADBEEF);
        var zeroed = (byte[])header.Clone();
        zeroed.AsSpan(0x0C, 4).Clear();

        Assert.Equal(ReferenceCrc32(zeroed), DriveHeader.Crc(header));
    }

    [Fact]
    public void GuidBE_ReadsTheBigEndianGuid()
    {
        Assert.Equal(16, Unsafe.SizeOf<Bytes16>());
        Assert.Equal(16, Unsafe.SizeOf<GuidBE>());

        var bytes = new byte[16];

        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)(i * 0x11);
        }

        Assert.Equal(PoolId, MemoryMarshal.Read<GuidBE>(bytes).Value);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void TryParse_VersionTwoOrThree_DecodesEveryFieldAtItsOffset(int version)
    {
        var header = Seal(Header(version));

        Assert.True(DriveHeader.TryParse(header, out var parsed));
        Assert.Equal(version, parsed!.Version);
        Assert.Equal(PoolId, parsed.Layout.PoolId);
        Assert.Equal(DriveId, parsed.Layout.DriveId);
        Assert.True(parsed.HoldsStoreCopy);
        Assert.True(parsed.Layout.TryGetValue(out DriveHeaderLayoutV2To3 v));
        Assert.Equal(0x0102030405060708ul, v.Generation);
        Assert.Equal(DriveHeaderFlags.HoldsStoreCopy, v.Flags);

        // After the 16 skipped bytes at +0x42: a wrong Bytes16 size would move it.
        Assert.Equal(SplitId, v.SplitId);
    }

    [Fact]
    public void TryParse_DamagedHeaders_AreRejected()
    {
        var good = Seal(Header(3));
        Assert.True(DriveHeader.TryParse(good, out _));

        var badCrc = (byte[])good.Clone();
        badCrc[0x30] ^= 1;
        Assert.False(DriveHeader.TryParse(badCrc, out _));

        var badSize = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(badSize.AsSpan(0x0A), 0x100);
        Assert.False(DriveHeader.TryParse(Seal(badSize), out _));

        var badVersion = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(badVersion.AsSpan(0x08), 9);
        Assert.False(DriveHeader.TryParse(Seal(badVersion), out _));

        Assert.False(DriveHeader.TryParse(good.AsSpan(0, DriveHeader.Size - 1), out _));
        Assert.False(DriveHeader.TryParse(new byte[DriveHeader.Size], out _));
    }

    /// <summary>A drive header of version 2 or 3 (checksum not set) with the test's ids, generation and the store-copy flag.</summary>
    internal static byte[] Header(int version, Guid? poolId = null)
    {
        var header = new byte[DriveHeader.Size];
        Encoding.ASCII.GetBytes("SPACEDB ").CopyTo(header, 0);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(0x08), (ushort)version);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(0x0A), DriveHeader.Size);
        BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(0x10), 0x0102030405060708ul);
        BigEndianGuid(poolId ?? PoolId).CopyTo(header, 0x20);
        BigEndianGuid(DriveId).CopyTo(header, 0x30);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(0x40), (ushort)DriveHeaderFlags.HoldsStoreCopy);

        for (var i = 0x42; i < 0x52; i++)
        {
            header[i] = 0xA5;
        }

        BigEndianGuid(SplitId).CopyTo(header, 0x52);
        return header;
    }

    /// <summary>Sets a header's checksum (CRC-32 of the 512 bytes with the field zeroed, stored big-endian at +0x0C).</summary>
    internal static byte[] Seal(byte[] header)
    {
        header.AsSpan(0x0C, 4).Clear();
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0x0C), ReferenceCrc32(header));
        return header;
    }

    /// <summary>Bitwise CRC-32 (IEEE 802.3, reflected, polynomial 0xEDB88320), independent of the library's.</summary>
    internal static uint ReferenceCrc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;

        foreach (var b in data)
        {
            crc ^= b;

            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return ~crc;
    }

    private static byte[] BigEndianGuid(Guid guid)
    {
        var bytes = guid.ToByteArray();
        Array.Reverse(bytes, 0, 4);
        Array.Reverse(bytes, 4, 2);
        Array.Reverse(bytes, 6, 2);
        return bytes;
    }
}