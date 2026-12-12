using DiscUtils.Internal;
#if !NET8_0_OR_GREATER
using DiscUtils.StorageSpaces.Compat;
#endif
using DiscUtils.StorageSpaces.Disks;
using DiscUtils.StorageSpaces.Volumes.Internal;

namespace DiscUtils.StorageSpaces.Volumes;

/// <summary>
///     Maps Windows Storage Spaces pools to logical volumes. Every partition with a Spaces type (GPT <c>PARTITION_SPACES_GUID</c>, MBR 0xE7) is
///     claimed; the members are grouped by pool id and every pool is opened, read-only. Each top-level data space gives one volume per
///     partition inside it, or one for the whole space. A disk, pool or space that cannot be read is left out without failing the scan
///     (<see cref="OpenedPool.IsDataError" />).
/// </summary>
[LogicalVolumeFactory]
internal sealed class StorageSpacesVolumeFactory : LogicalVolumeFactory
{
    public override bool HandlesPhysicalVolume(PhysicalVolumeInfo volume) => volume.Partition is { } partition && PoolDisk.IsSpacesPartition(partition);

    public override void MapDisks(IEnumerable<VirtualDisk> disks, Dictionary<string, LogicalVolumeInfo> result)
    {
        // Within a StorageSpacesDiscoveryScope over these disks, the pools found there are reused rather than opened again.
        foreach (var found in StorageSpacesDiscoveryScope.Discover([.. disks]))
        {
            // A pool that does not open is left out; the others still map.
            if (found.Pool is null)
            {
                continue;
            }

            foreach (var space in found.Pool.Spaces)
            foreach (var volume in SpaceVolumes.Map(space))
            {
                // Another volume already has this identity only when two images of one space (or of one GPT) are in the same manager;
                // the first keeps it.
                result.TryAdd(volume.Identity, volume);
            }
        }
    }
}