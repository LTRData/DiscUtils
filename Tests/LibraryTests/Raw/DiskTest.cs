using System;
using System.IO;
using DiscUtils;
using DiscUtils.Partitions;
using DiscUtils.Raw;
using DiscUtils.Streams;

namespace LibraryTests.Raw;

/// <summary>Logical sector sizes exposed by raw disks and their partition and volume views.</summary>
public class DiskTest
{
    /// <summary>A partition's inclusive LBA range must describe the same bytes through every view.</summary>
    [Theory]
    [InlineData(512, false)]
    [InlineData(4096, false)]
    [InlineData(512, true)]
    [InlineData(4096, true)]
    public void VolumeLengthsMatchPartitionStreams(int sectorSize, bool gpt)
    {
        const long capacity = 64L << 20;
        const long first = 256;
        const long last = 8191;
        var geometry = Geometry.FromCapacity(capacity, sectorSize);
        var buffer = new SparseMemoryBuffer(16 * 1024);
        using (var stream = new SparseMemoryStream(buffer, FileAccess.ReadWrite))
        using (var disk = Disk.Initialize(stream, Ownership.None, capacity, geometry))
        {
            if (gpt)
            {
                GuidPartitionTable.Initialize(disk).Create(first, last, GuidPartitionTypes.WindowsBasicData, 0, "data");
            }
            else
            {
                BiosPartitionTable.Initialize(disk).CreatePrimaryBySector(first, last, BiosPartitionTypes.Ntfs, false);
            }

            stream.Position = first * sectorSize;
            stream.WriteByte(0x5A);
            stream.Position = (last + 1) * sectorSize - 1;
            stream.WriteByte(0xA5);
        }

        using var source = new SparseMemoryStream(buffer, FileAccess.Read);
        using var reopened = new Disk(source, Ownership.None, geometry);
        var manager = new VolumeManager(reopened);
        var physical = Assert.Single(manager.GetPhysicalVolumes());
        var logical = Assert.Single(manager.GetLogicalVolumes());
        var expected = (last - first + 1) * sectorSize;

        Assert.Equal(expected, physical.Length);
        Assert.Equal(expected, logical.Length);
        if (!gpt)
        {
            Assert.EndsWith($":PO{first * sectorSize:X}", physical.Identity);
        }

        using var partition = physical.Open();
        using var volume = logical.Open();
        Assert.Equal(expected, partition.Length);
        Assert.Equal(expected, volume.Length);
        Assert.Equal(0x5A, volume.ReadByte());
        volume.Position = expected - 1;
        Assert.Equal(0xA5, volume.ReadByte());
        Assert.Equal(-1, volume.ReadByte());
    }

    /// <summary>Reopening a raw GPT image without explicit geometry uses the detected logical sector size.</summary>
    [Fact]
    public void DetectedGptGeometrySurvivesReopen()
    {
        const long capacity = 64L << 20;
        using var stream = new SparseMemoryStream();
        using (var disk = Disk.Initialize(stream, Ownership.None, capacity, Geometry.FromCapacity(capacity, 4096)))
        {
            GuidPartitionTable.Initialize(disk).Create(256, 8191, GuidPartitionTypes.WindowsBasicData, 0, "data");
        }

        using var reopened = new Disk(stream, Ownership.None);
        Assert.Equal(4096, reopened.Geometry?.BytesPerSector);
        Assert.Equal(4096, reopened.BlockSize);
        Assert.Equal(4096, reopened.SectorSize);
        Assert.Equal((8192L - 256) * 4096, Assert.Single(VolumeManager.GetPhysicalVolumes(stream)).Length);
    }

    /// <summary>Initialization rounds to whole logical sectors and clears the 512-byte MBR.</summary>
    [Theory]
    [InlineData(512, 4097, 4608)]
    [InlineData(4096, 4095, 4096)]
    [InlineData(4096, 4096, 4096)]
    [InlineData(4096, 4097, 8192)]
    public void InitializeRoundsUpToLogicalSectors(int sectorSize, long requested, long expected)
    {
        using var stream = new MemoryStream();
        stream.SetLength(8192);
        stream.WriteByte(0xFF);
        stream.Position = 512;
        stream.WriteByte(0x5A);
        var geometry = Geometry.FromCapacity(requested, sectorSize);
        using var disk = Disk.Initialize(stream, Ownership.None, requested, geometry);
        Assert.Equal(expected, disk.Capacity);
        Assert.Equal(sectorSize, disk.BlockSize);
        Assert.Equal(sectorSize, disk.SectorSize);
        Assert.Equal(sectorSize, disk.BiosGeometry.BytesPerSector);
        using var synchronized = disk.AsSynchronized(Ownership.None);
        Assert.Equal(sectorSize, synchronized.SectorSize);
        Assert.Equal(new byte[512], disk.GetMasterBootRecord());
        stream.Position = 512;
        Assert.Equal(0x5A, stream.ReadByte());
    }

    /// <summary>Opening an existing stream preserves even a partial final sector.</summary>
    [Fact]
    public void OpenPreservesUnalignedLength()
    {
        using var stream = new MemoryStream(new byte[4097], writable: false);
        using var disk = new Disk(stream, Ownership.None, Geometry.FromCapacity(stream.Length, 4096));
        Assert.Equal(4096, disk.SectorSize);
        Assert.Equal(4097, disk.Capacity);
    }

    /// <summary>Both omitted and zero-initialized geometry select the usual 512-byte fallback.</summary>
    [Fact]
    public void UnspecifiedGeometryUsesDefaultSectorSize()
    {
        using var stream = new MemoryStream();
        using (var disk = Disk.Initialize(stream, Ownership.None, 4097))
        {
            Assert.Equal(4608, disk.Capacity);
            Assert.Equal(512, disk.SectorSize);
        }

        using var initialized = Disk.Initialize(stream, Ownership.None, 4097, default(Geometry));
        Assert.Equal(4608, initialized.Capacity);
        Assert.Equal(512, initialized.Geometry?.BytesPerSector);
        Assert.Equal(512, initialized.SectorSize);
    }

    /// <summary>Clearing an old boot record must never extend the initialized image.</summary>
    [Theory]
    [InlineData(4096, 0, 0)]
    [InlineData(256, 1, 256)]
    public void BootRecordClearingRespectsCapacity(int sectorSize, long requested, long expected)
    {
        using var stream = new MemoryStream();
        stream.WriteByte(0xFF);
        using var disk = Disk.Initialize(stream, Ownership.None, requested, Geometry.FromCapacity(requested, sectorSize));
        Assert.Equal(expected, disk.Capacity);
        Assert.Equal(new byte[expected], stream.ToArray());
    }

    /// <summary>Reject invalid or overflowing requests before resizing or clearing the original stream.</summary>
    [Fact]
    public void InvalidCapacityPreservesStream()
    {
        using var stream = new MemoryStream();
        stream.WriteByte(0x5A);
        var geometry = Geometry.FromCapacity(4096, 4096);
        Assert.Throws<ArgumentOutOfRangeException>(() => Disk.Initialize(stream, Ownership.None, -1, geometry));
        Assert.Throws<OverflowException>(() => Disk.Initialize(stream, Ownership.None, long.MaxValue, geometry));
        Assert.Equal(new byte[] { 0x5A }, stream.ToArray());
    }
}
