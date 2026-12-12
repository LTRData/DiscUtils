using System.Diagnostics.CodeAnalysis;
using DiscUtils.Partitions;
using DiscUtils.Raw;
using DiscUtils.StorageSpaces.Disks.Internal;
using DiscUtils.Streams;

namespace DiscUtils.StorageSpaces.Volumes.Internal;

/// <summary>
///     The logical volumes of a space: one per partition of the partition table inside it (as DiscUtils parses it), or the whole space when it
///     has none. Identities (<see cref="LogicalVolumeInfo.Identity" />): a GPT partition's unique GUID; otherwise
///     <see cref="VolumeIdentity.Derive" /> of the pool id, the space's <c>VirtualDiskId</c> and the partition number (0 for the whole space).
/// </summary>
internal static class SpaceVolumes
{
    /// <summary>
    ///     The volumes of <paramref name="space" />. The partition table inside the space is read the first time and kept with the space
    ///     (<see cref="OpenedSpace.Partitions" />); each call returns new volume objects.
    /// </summary>
    public static List<LogicalVolumeInfo> Map(OpenedSpace space)
    {
        return Map(space.Partitions, space.Open, space.Length, space.Pool.Id, space.Id, space.Status, $"Storage Spaces {space.Resiliency} space");
    }

    /// <summary>
    ///     The volumes of a space's content, given its opener, length and sector size: what <see cref="Map(OpenedSpace)" /> does for an opened
    ///     space (split out so the partition handling can be tested on synthetic content, which no Windows-made fixture has).
    /// </summary>
    internal static List<LogicalVolumeInfo> Map(Func<SparseStream> open, long spaceLength, int sectorSize, Guid poolId, Guid spaceId, LogicalVolumeStatus status, string wholeSpaceType) =>
        Map(Partitions(open, spaceLength, sectorSize), open, spaceLength, poolId, spaceId, status, wholeSpaceType);

    /// <summary>The partitions inside an opened space (null when it has no partition table, or it cannot be read).</summary>
    internal static List<(PartitionInfo Partition, long Offset, long Length)>? Partitions(OpenedSpace space) => Partitions(space.Open, space.Length, SectorSize(space));

    private static List<(PartitionInfo Partition, long Offset, long Length)>? Partitions(Func<SparseStream> open, long spaceLength, int sectorSize) =>
        TryGetPartitions(open, spaceLength, sectorSize, out var partitions) ? partitions : null;

    private static List<LogicalVolumeInfo> Map(IReadOnlyList<(PartitionInfo Partition, long Offset, long Length)>? partitions, Func<SparseStream> open,
        long spaceLength, Guid poolId, Guid spaceId, LogicalVolumeStatus status, string wholeSpaceType)
    {
        var volumes = new List<LogicalVolumeInfo>();

        if (partitions is not null)
        {
            for (var i = 0; i < partitions.Count; i++)
            {
                var (partition, offset, length) = partitions[i];
                var id = partition is GuidPartitionInfo { Identity: var unique } && unique != Guid.Empty
                    ? unique
                    : VolumeIdentity.Derive(poolId, spaceId, i + 1);

                volumes.Add(new LogicalVolumeInfo(id, null, () => new SubStream(open(), Ownership.Dispose, offset, length), length,
                    partition.BiosType, status, partition.TypeAsString));
            }

            return volumes;
        }

        volumes.Add(new LogicalVolumeInfo(VolumeIdentity.Derive(poolId, spaceId, 0), null, () => open(), spaceLength, 0, status, wholeSpaceType));
        return volumes;
    }

    /// <summary>A disk over a space, with the pool's logical sector size so a GPT inside a 4096-byte-sector space is found.</summary>
    public static Disk OpenDisk(OpenedSpace space) => OpenDisk(space.Open(), space.Length, SectorSize(space));

    private static Disk OpenDisk(SparseStream content, long length, int sectorSize) => new Disk(content, Ownership.Dispose, Geometry.FromCapacity(length, sectorSize));

    /// <summary>
    ///     The partitions inside a space, each inside the space; false when the space has no partition table, or it cannot be read (a failed
    ///     space then maps whole, with its status).
    /// </summary>
    private static bool TryGetPartitions(Func<SparseStream> open, long spaceLength, int sectorSize, [NotNullWhen(true)] out List<(PartitionInfo, long, long)>? partitions)
    {
        partitions = null;

        try
        {
            using var disk = OpenDisk(open(), spaceLength, sectorSize);

            if (disk.Partitions is not { } table)
            {
                return false;
            }

            partitions = new List<(PartitionInfo, long, long)>();

            foreach (var partition in table.Partitions)
            {
                if (!PartitionOffsets.TryGet(disk, table, partition, out var offset, out var length) || offset < 0 || length <= 0 || offset > spaceLength - length)
                {
                    continue;
                }

                partitions.Add((partition, offset, length));
            }

            return true;
        }
        catch (Exception e) when (OpenedPool.IsDataError(e))
        {
            partitions = null;
            return false;
        }
    }

    private static int SectorSize(OpenedSpace space)
    {
        var size = space.Pool.Pool.Pool.Layout.LogicalSectorSize;
        return size is 512 or 4096 ? (int)size : 512;
    }
}