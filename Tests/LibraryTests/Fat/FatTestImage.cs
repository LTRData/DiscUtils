using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using DiscUtils;
using DiscUtils.Fat;
using DiscUtils.Streams;

namespace LibraryTests.Fat;

/// <summary>
///     A FAT volume for tests, with its own reader and writer of the boot sector, the FAT and the root directory, so that
///     expected positions do not come from the code under test. Patch the image only while no file system is open on it, or
///     open a new one afterwards.
/// </summary>
internal sealed class FatTestImage
{
    private readonly int _bytesPerSector;
    private readonly int _fatCount;
    private readonly uint _fatSectors;
    private readonly int _firstDataSector;
    private readonly int _reservedSectors;
    private readonly uint _rootCluster;
    private readonly int _rootEntries;

    private FatTestImage(Stream stream)
    {
        Stream = stream;
        var boot = Read(0, 512);
        _bytesPerSector = BitConverter.ToUInt16(boot, 11);
        var sectorsPerCluster = boot[13];
        _reservedSectors = BitConverter.ToUInt16(boot, 14);
        _fatCount = boot[16];
        _rootEntries = BitConverter.ToUInt16(boot, 17);
        uint totalSectors = BitConverter.ToUInt16(boot, 19);

        if (totalSectors == 0)
        {
            totalSectors = BitConverter.ToUInt32(boot, 32);
        }

        _fatSectors = BitConverter.ToUInt16(boot, 22);

        if (_fatSectors == 0)
        {
            _fatSectors = BitConverter.ToUInt32(boot, 36);
        }

        _firstDataSector = (int)(_reservedSectors + (_fatCount * _fatSectors)
                                                  + (((_rootEntries * 32) + _bytesPerSector - 1) / _bytesPerSector));

        ClusterSize = sectorsPerCluster * _bytesPerSector;
        ClusterCount = (uint)((totalSectors - _firstDataSector) / sectorsPerCluster);
        Variant = ClusterCount < 4085 ? FatType.Fat12 : ClusterCount < 65525 ? FatType.Fat16 : FatType.Fat32;
        _rootCluster = Variant == FatType.Fat32 ? BitConverter.ToUInt32(boot, 44) : 0;
    }

    public Stream Stream { get; }

    public FatType Variant { get; }

    public int ClusterSize { get; }

    /// <summary>The number of clusters of the data region. The last one is this plus 1.</summary>
    public uint ClusterCount { get; }

    public uint EndCluster => ClusterCount + 2;

    public long FatEntries => _fatSectors * _bytesPerSector * 8 / Variant switch
    {
        FatType.Fat12 => 12,
        FatType.Fat16 => 16,
        _ => 32
    };

    public uint EndOfChain => Variant switch
    {
        FatType.Fat12 => 0xFFF,
        FatType.Fat16 => 0xFFFF,
        _ => 0x0FFFFFFF
    };

    public uint BadCluster => EndOfChain - 8;

    public uint ReservedValue => EndOfChain - 15;

    public static FatTestImage Format(FatType variant, int fat32Sectors = 1024 * 1024)
    {
        Stream stream = variant == FatType.Fat12 ? new MemoryStream() : new SparseMemoryStream();

        if (variant == FatType.Fat12)
        {
            FatFileSystem.FormatFloppy(stream, FloppyDiskType.HighDensity, null).Dispose();
        }
        else
        {
            var sectors = variant == FatType.Fat16 ? 20000 : fat32Sectors;
            stream.SetLength(sectors * 512L);
            FatFileSystem.FormatPartition(stream, null, new Geometry(1024, 255, 63), 0, sectors, 0).Dispose();
        }

        var image = new FatTestImage(stream);
        Assert.Equal(variant, image.Variant);
        return image;
    }

    public FatFileSystem Open() => new FatFileSystem(Stream);

    public long ClusterOffset(uint cluster)
        => (_firstDataSector + ((cluster - 2) * (ClusterSize / _bytesPerSector))) * _bytesPerSector;

    public byte[] Read(long position, int count)
    {
        var buffer = new byte[count];
        Stream.Position = position;
        Stream.ReadExactly(buffer, 0, count);
        return buffer;
    }

    public void Write(long position, byte[] buffer)
    {
        Stream.Position = position;
        Stream.Write(buffer, 0, buffer.Length);
    }

    private long EntryPosition(uint cluster) => Variant switch
    {
        FatType.Fat12 => cluster + (cluster / 2),
        FatType.Fat16 => cluster * 2L,
        _ => cluster * 4L
    };

    /// <summary>Reads the whole first FAT and returns every entry below <see cref="EndCluster" />.</summary>
    public uint[] ReadFat()
    {
        var fat = Read((long)_reservedSectors * _bytesPerSector, checked((int)(_fatSectors * _bytesPerSector)));
        var entries = new uint[EndCluster];

        for (uint cluster = 0; cluster < EndCluster; cluster++)
        {
            var position = (int)EntryPosition(cluster);
            entries[cluster] = Variant switch
            {
                FatType.Fat12 => (uint)(BitConverter.ToUInt16(fat, position) >> (int)((cluster & 1) * 4)) & 0xFFF,
                FatType.Fat16 => BitConverter.ToUInt16(fat, position),
                _ => BitConverter.ToUInt32(fat, position) & 0x0FFFFFFF
            };
        }

        return entries;
    }

    /// <summary>Sets FAT entries in every copy of the FAT.</summary>
    public void SetEntries(IEnumerable<(uint Cluster, uint Value)> entries)
    {
        var size = checked((int)(_fatSectors * _bytesPerSector));
        var start = (long)_reservedSectors * _bytesPerSector;
        var fat = Read(start, size);

        foreach (var (cluster, value) in entries)
        {
            var position = (int)EntryPosition(cluster);

            if (Variant == FatType.Fat12)
            {
                var old = BitConverter.ToUInt16(fat, position);
                var updated = (cluster & 1) != 0
                    ? (old & 0x000F) | (int)(value << 4)
                    : (old & 0xF000) | (int)value;

                fat[position] = (byte)updated;
                fat[position + 1] = (byte)(updated >> 8);
            }
            else
            {
                var bytes = BitConverter.GetBytes(value);
                Array.Copy(bytes, 0, fat, position, Variant == FatType.Fat16 ? 2 : 4);
            }
        }

        for (var copy = 0; copy < _fatCount; copy++)
        {
            Write(start + ((long)copy * size), fat);
        }
    }

    public void SetEntry(uint cluster, uint value) => SetEntries([(cluster, value)]);

    public void SetChain(params uint[] clusters)
        => SetEntries(clusters.Select((cluster, i) => (cluster, i + 1 < clusters.Length ? clusters[i + 1] : EndOfChain)));

    private long FindRootEntry(string name)
    {
        var dot = name.IndexOf('.');
        var shortName = Encoding.ASCII.GetBytes(dot < 0
            ? name.PadRight(11)
            : name.Substring(0, dot).PadRight(8) + name.Substring(dot + 1).PadRight(3));

        var (position, length) = Variant == FatType.Fat32
            ? (ClusterOffset(_rootCluster), ClusterSize)
            : ((_reservedSectors + (_fatCount * _fatSectors)) * _bytesPerSector, _rootEntries * 32);

        var directory = Read(position, length);

        for (var i = 0; i < length; i += 32)
        {
            if (directory.Skip(i).Take(11).SequenceEqual(shortName))
            {
                return position + i;
            }
        }

        throw new InvalidOperationException($"No entry for {name}");
    }

    public uint FirstCluster(string name)
    {
        var entry = Read(FindRootEntry(name), 32);
        var high = Variant == FatType.Fat32 ? BitConverter.ToUInt16(entry, 20) : 0;
        return (uint)(high << 16) | BitConverter.ToUInt16(entry, 26);
    }

    public void SetDirectoryEntry(string name, uint firstCluster, uint length)
    {
        var position = FindRootEntry(name);
        Write(position + 20, BitConverter.GetBytes((ushort)(firstCluster >> 16)));
        Write(position + 26, BitConverter.GetBytes((ushort)firstCluster));
        Write(position + 28, BitConverter.GetBytes(length));
    }

    /// <summary>
    ///     Creates a file in the root directory by hand: its content in the given clusters, its chain and its directory entry.
    /// </summary>
    public byte[] PlaceFile(string name, int length, params uint[] clusters)
    {
        using (var fs = Open())
        {
            fs.WriteAllBytes(name, []);
        }

        var content = Pattern(length);

        for (var i = 0; i < clusters.Length && i * ClusterSize < length; i++)
        {
            Write(ClusterOffset(clusters[i]),
                content.Skip(i * ClusterSize).Take(ClusterSize).ToArray());
        }

        if (clusters.Length > 0)
        {
            SetChain(clusters);
        }

        SetDirectoryEntry(name, clusters.Length > 0 ? clusters[0] : 0, (uint)length);
        return content;
    }

    /// <summary>Content that differs from one cluster to the next.</summary>
    public static byte[] Pattern(int length, int seed = 0)
        => Enumerable.Range(0, length).Select(i => (byte)(i + (i / 251) + seed)).ToArray();

    /// <summary>Reads the content of a file straight from the image.</summary>
    public byte[] ReadRanges(IEnumerable<FileExtent> extents)
        => extents.SelectMany(extent =>
        {
            Assert.True(extent.CanReadDirectly);
            return Read(extent.VolumeOffset, checked((int)extent.Length));
        }).ToArray();

    /// <summary>The ranges a file of the given length in the given clusters has.</summary>
    public List<FileExtent> Expected(long length, params uint[] clusters)
    {
        var result = new List<FileExtent>();
        long offset = 0;

        foreach (var cluster in clusters)
        {
            var count = Math.Min(ClusterSize, length - offset);

            if (count <= 0)
            {
                break;
            }

            var position = ClusterOffset(cluster);
            var last = result.Count - 1;

            if (last >= 0 && result[last].VolumeOffset + result[last].Length == position)
            {
                var joined = result[last].Length + count;
                result[last] = new FileExtent(result[last].FileOffset, joined, result[last].VolumeOffset, joined, 0, FileExtentFlags.None);
            }
            else
            {
                result.Add(new FileExtent(offset, count, position, count, 0, FileExtentFlags.None));
            }

            offset += count;
        }

        return result;
    }
}