using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using DiscUtils;
using DiscUtils.Partitions;
using DiscUtils.Raw;
using DiscUtils.StorageSpaces;
using DiscUtils.StorageSpaces.Disks;
using DiscUtils.Streams;

namespace LibraryTests.StorageSpaces;

/// <summary>
///     Disks whose Storage Spaces partition does not hold a readable pool, built in memory with DiscUtils' own partition writers (no dataset):
///     discovery must not throw and must not report a Storage Spaces volume, and <see cref="StorageSpacesPool.Open(System.Collections.Generic.IEnumerable{DiscUtils.VirtualDisk})" />
///     must fail with <see cref="InvalidDataException" /> as documented. The drive headers are synthetic (see <see cref="SpacesDriveHeaderTest" />).
/// </summary>
public class SpacesUntrustedInputTest
{
    private const long Capacity = 8L << 20;
    private const long FirstSector = 2048;

    public static IEnumerable<object[]> Contents() =>
    [
        ["zeros"],
        ["random bytes"],
        ["signature, then random bytes"],
        ["header with a 256-byte size field"],
        ["header with a bad checksum"],
        ["valid header, zero store"],
        ["valid header, random store"]
    ];

    [Theory]
    [MemberData(nameof(Contents))]
    public void GptSpacesPartition_WithoutAReadablePool_IsNotAVolumeAndDoesNotOpen(string content)
    {
        using var disk = GptDisk(Content(content), GuidPartitionTypes.WindowsStorageSpaces, 4096);
        AssertNoPool(disk, content);
    }

    [Fact]
    public void GptSpacesPartition_OneSectorWithAValidHeader_DoesNotOpen()
    {
        // The header fits; the store the header points past would lie outside the partition.
        using var disk = GptDisk(SpacesDriveHeaderTest.Seal(SpacesDriveHeaderTest.Header(3)), GuidPartitionTypes.WindowsStorageSpaces, 1);
        AssertNoPool(disk, "one-sector partition");
    }

    [Fact]
    public void MbrSpacesPartition_WithAValidHeader_IsAMemberButHasNoStore()
    {
        using var disk = Disk();
        var mbr = BiosPartitionTable.Initialize(disk);
        var index = mbr.CreatePrimaryBySector(FirstSector, FirstSector + 4095, 0xE7, false);
        Write(disk, mbr[index].FirstSector * 512, SpacesDriveHeaderTest.Seal(SpacesDriveHeaderTest.Header(3)));

        Assert.True(PoolDisk.TryOpen(disk, out var member));
        Assert.Equal(FirstSector * 512, member!.PartitionOffset);
        Assert.Equal(4096L * 512, member.PartitionLength);
        AssertNoPool(disk, "MBR 0xE7, header only");
    }

    [Fact]
    public void ReplicaPartition_WithAValidHeader_IsNotAMember()
    {
        using var disk = GptDisk(SpacesDriveHeaderTest.Seal(SpacesDriveHeaderTest.Header(3)), GuidPartitionTypes.WindowsStorageSpacesReplica, 4096);
        Assert.False(PoolDisk.TryOpen(disk, out _));
        Assert.Empty(StorageSpacesPool.OpenAll([disk]));
    }

    [Fact]
    public void DiskWithoutPartitions_IsIgnored()
    {
        using var disk = Disk();
        Assert.False(PoolDisk.TryOpen(disk, out _));
        var e = Assert.Throws<InvalidDataException>(() => StorageSpacesPool.Open([disk]));
        Assert.Contains("None of the disks", e.Message);
    }

    private static void AssertNoPool(VirtualDisk disk, string what)
    {
        SpacesTestSupport.Register();
        var manager = new VolumeManager();
        manager.AddDisk(disk);
        var volumes = manager.GetLogicalVolumes();
        Assert.DoesNotContain(volumes, v => v.TypeAsString?.StartsWith("Storage Spaces", StringComparison.Ordinal) == true);

        Assert.Throws<InvalidDataException>(() => StorageSpacesPool.Open([disk]));
        Assert.Empty(StorageSpacesPool.OpenAll([disk]));
        Assert.NotNull(what);
    }

    private static byte[] Content(string kind)
    {
        var random = new byte[64 << 10];
        new Random(5).NextBytes(random);

        switch (kind)
        {
            case "zeros":
                return new byte[64 << 10];
            case "random bytes":
                return random;
            case "signature, then random bytes":
                Encoding.ASCII.GetBytes("SPACEDB ").CopyTo(random, 0);
                return random;
            case "header with a 256-byte size field":
            {
                var header = SpacesDriveHeaderTest.Header(3);
                BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(0x0A), 0x100);
                return SpacesDriveHeaderTest.Seal(header);
            }
            case "header with a bad checksum":
            {
                var header = SpacesDriveHeaderTest.Seal(SpacesDriveHeaderTest.Header(3));
                header[0x0F] ^= 0x01;
                return header;
            }
            case "valid header, zero store":
                return SpacesDriveHeaderTest.Seal(SpacesDriveHeaderTest.Header(3));
            case "valid header, random store":
                SpacesDriveHeaderTest.Seal(SpacesDriveHeaderTest.Header(3)).CopyTo(random, 0);
                return random;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    private static VirtualDisk GptDisk(byte[] partitionContent, Guid type, long sectors)
    {
        var disk = Disk();
        var gpt = GuidPartitionTable.Initialize(disk);
        var index = gpt.Create(FirstSector, FirstSector + sectors - 1, type, 0, "Storage pool");
        var partition = (GuidPartitionInfo)gpt[index];
        var length = Math.Min(partitionContent.Length, partition.SectorCount * 512);
        Write(disk, partition.FirstSector * 512, partitionContent.AsSpan(0, (int)length).ToArray());
        return disk;
    }

    private static Disk Disk() => DiscUtils.Raw.Disk.Initialize(new MemoryStream(), Ownership.Dispose, Capacity, Geometry.FromCapacity(Capacity, 512));

    private static void Write(VirtualDisk disk, long offset, byte[] data)
    {
        disk.Content.Position = offset;
        disk.Content.Write(data, 0, data.Length);
    }
}