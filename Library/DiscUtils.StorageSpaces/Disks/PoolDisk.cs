using System.Diagnostics.CodeAnalysis;
using DiscUtils.Partitions;
using DiscUtils.StorageSpaces.Disks.Internal;
using DiscUtils.StorageSpaces.Records;
using DiscUtils.StorageSpaces.Store;
using LTRData.Extensions.Compatibility;
#if !NET8_0_OR_GREATER
using DiscUtils.StorageSpaces.Compat;
#endif


namespace DiscUtils.StorageSpaces.Disks;

/// <summary>
///     A member disk of a pool: its Spaces partition and drive header. The pool store copy, when the drive holds one, starts 4096 bytes into
///     the partition; the data area follows it (or starts where the DRIVE record says).
/// </summary>
internal sealed class PoolDisk
{
    /// <summary>Offset of the pool store in the Spaces partition.</summary>
    public const long StoreOffset = 0x1000;

    /// <summary>Lengths before DRIVE version 7 are in 256 MiB units (Windows' drive record decoder shifts them by 28).</summary>
    private const int LegacyUnitShift = 28;

    /// <summary>MBR partition type of a Storage Spaces member.</summary>
    private const byte MbrSpacesType = 0xE7;

    private PoolDisk(Stream stream, long partitionOffset, long partitionLength, int sectorSize, DriveHeader header)
    {
        Stream = stream;
        PartitionOffset = partitionOffset;
        PartitionLength = partitionLength;
        SectorSize = sectorSize;
        Header = header;
    }

    /// <summary>The whole disk.</summary>
    public Stream Stream { get; }

    /// <summary>Byte offset of the Spaces partition on the disk.</summary>
    public long PartitionOffset { get; }

    /// <summary>Length of the Spaces partition in bytes.</summary>
    public long PartitionLength { get; }

    /// <summary>The member disk's sector size.</summary>
    public int SectorSize { get; }

    /// <summary>The drive header.</summary>
    public DriveHeader Header { get; }

    /// <summary>Disk offset of this drive's pool store copy.</summary>
    public long StorePosition => PartitionOffset + StoreOffset;

    /// <summary>
    ///     Whether a partition has a Spaces type: GPT <c>PARTITION_SPACES_GUID</c> (<see cref="GuidPartitionTypes.WindowsStorageSpaces" />) or
    ///     MBR 0xE7. The replica type (<see cref="GuidPartitionTypes.WindowsStorageSpacesReplica" />) is not a pool member.
    /// </summary>
    public static bool IsSpacesPartition(PartitionInfo partition)
    {
        ArgumentNullException.ThrowIfNull(partition);
        return partition switch
        {
            GuidPartitionInfo gpt => gpt.GuidType == GuidPartitionTypes.WindowsStorageSpaces,
            BiosPartitionInfo mbr => mbr.BiosType == MbrSpacesType,
            _ => false
        };
    }

    /// <summary>
    ///     Opens a disk as a pool member: it has a Spaces partition whose drive header validates. The first Spaces partition in table order
    ///     holds the header, as in the reader; the partition table is DiscUtils' (<see cref="VirtualDisk.Partitions" />, which prefers a GPT
    ///     to an MBR).
    /// </summary>
    /// <remarks>
    ///     The disk's own sector size and DiscUtils' partition parsing decide where the partitions are. A partition that ends past the
    ///     disk, or is too short for the header, is not a member.
    /// </remarks>
    public static bool TryOpen(VirtualDisk disk, [NotNullWhen(true)] out PoolDisk? member)
    {
        ArgumentNullException.ThrowIfNull(disk);
        member = null;

        if (disk.Partitions is not { } table)
        {
            return false;
        }

        var content = disk.Content;

        foreach (var partition in table.Partitions)
        {
            if (!IsSpacesPartition(partition))
            {
                continue;
            }

            // The first Spaces partition decides, as in the reader.
            if (!PartitionOffsets.TryGet(disk, table, partition, out var offset, out var length) || offset < 0 || length < DriveHeader.Size || offset > content.Length - DriveHeader.Size)
            {
                return false;
            }

            var sector = new byte[DriveHeader.Size];
            content.Position = offset;
            content.ReadExactly(sector);

            if (!DriveHeader.TryParse(sector, out var header))
            {
                return false;
            }

            member = new PoolDisk(content, offset, length, disk.SectorSize, header);
            return true;
        }

        return false;
    }

    /// <summary>
    ///     The drive's data regions, disk offsets in data-area order, as Windows finds them when it connects a drive (Windows Server 2028
    ///     preview, build 29706; older builds compute one data offset):
    ///     <list type="bullet">
    ///         <item>version 9: its stored regions;</item>
    ///         <item>
    ///             version 8 with a data offset: one region {offset, data length} (on the 2028 preview fixtures the offset equals the fallback,
    ///             0x21000000);
    ///         </item>
    ///         <item>
    ///             otherwise one region at partition start + 0x2000 + the store's size (4096 bytes of header area, the store, 4096 unused bytes)
    ///             with the record's data length, in bytes (stored in 256 MiB units before version 7). A length of 0 gives no region (build 29706
    ///             rejects it when it prepares the regions; assumed, not confirmed by a fixture, that the drive then has no data area).
    ///         </item>
    ///     </list>
    /// </summary>
    public IReadOnlyList<DriveRegion> DataRegions(DriveLayout drive, StoreHeader store)
    {
        ArgumentNullException.ThrowIfNull(store);
        return drive switch
        {
            IDriveLayoutV1To4 v => AfterStore(v.DataLength << LegacyUnitShift),
            IDriveLayoutV5To6 v => AfterStore(v.DataLength << LegacyUnitShift),
            DriveLayoutV7 v => AfterStore(v.DataLength),
            DriveLayoutV8 v when v.DataOffset != ulong.MaxValue => [new DriveRegion(v.DataOffset, v.DataLength)],
            DriveLayoutV8 v => AfterStore(v.DataLength),
            DriveLayoutV9 v => v.Regions
        };

        DriveRegion[] AfterStore(ulong length) => length == 0 ? [] : [new DriveRegion(checked((ulong)PartitionOffset + 0x2000 + store.Length), length)];
    }
}