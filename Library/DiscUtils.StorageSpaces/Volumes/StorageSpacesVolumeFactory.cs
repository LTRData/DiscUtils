using System.Runtime.CompilerServices;
using DiscUtils.Internal;
#if !NETSTANDARD2_1_OR_GREATER && !NETCOREAPP
using DiscUtils.StorageSpaces.Compat;
#endif
using DiscUtils.StorageSpaces.Disks;
using DiscUtils.StorageSpaces.Records;
using DiscUtils.StorageSpaces.Volumes.Internal;

namespace DiscUtils.StorageSpaces.Volumes;

/// <summary>
/// Maps each top-level data space to one read-only disk, and separately to its inner partitions
/// or a whole-space volume. The member partitions themselves are claimed by this factory.
/// </summary>
[LogicalVolumeFactory]
internal sealed class StorageSpacesVolumeFactory : LogicalVolumeFactory, ILogicalDiskProvider
{
    // VolumeManager gives both mapping methods the same immutable snapshot until a disk is added.
    // Key by snapshot identity so a registered factory never keeps a manager's disks alive.
    private readonly ConditionalWeakTable<IEnumerable<VirtualDisk>, OpenedPool[]> _pools = new();

    public override bool HandlesPhysicalVolume(PhysicalVolumeInfo volume) => volume.Partition is { } partition && PoolDisk.IsSpacesPartition(partition);

    public override void MapDisks(IEnumerable<VirtualDisk> disks, Dictionary<string, LogicalVolumeInfo> result)
    {
        foreach (var pool in GetPools(disks))
        {
            foreach (var space in pool.Spaces)
            {
                foreach (var volume in SpaceVolumes.Map(space))
                {
                    // Two images of the same volume can share a GPT identity. Keep the first.
                    result.TryAdd(volume.Identity, volume);
                }
            }
        }
    }

    /// <inheritdoc />
    public void MapLogicalDisks(IEnumerable<VirtualDisk> disks, Dictionary<string, LogicalDiskInfo> result)
    {
        foreach (var pool in GetPools(disks))
        {
            foreach (var space in pool.Spaces)
            {
                // A failed volume can still expose readable ranges. LogicalDiskStatus.Failed would
                // prevent OpenDisk altogether, including for recovery of those ranges.
                var identity = DiskIdentity(pool, space.Record);
                var status = space.Status == LogicalVolumeStatus.Healthy ? LogicalDiskStatus.Healthy : LogicalDiskStatus.Degraded;
                var description = status == LogicalDiskStatus.Healthy ? null
                    : $"{space.Status}, copy faults {space.CopyFaults}, overlay faults {space.OverlayCopyFaults}";
                result.TryAdd(identity, new LogicalDiskInfo(identity, space.Name, space.Record.TypeAsString, space.Length,
                    status, () => SpaceVolumes.OpenDisk(space), description));
            }

            foreach (var (space, error) in pool.Failures)
            {
                // A record with no representable capacity can only be reported through FailedSpaces.
                if (!SpaceRecord.TryGetLength(space.Layout, out var length))
                {
                    continue;
                }

                var identity = DiskIdentity(pool, space);
                result.TryAdd(identity, new LogicalDiskInfo(identity, space.Layout.Name, space.TypeAsString,
                    length, LogicalDiskStatus.Failed, null, error.Message));
            }
        }
    }

    private static string DiskIdentity(OpenedPool pool, SpaceRecord space) => $"StorageSpaces:{pool.Id:D}:{space.Layout.VirtualDiskId:D}";

    private OpenedPool[] GetPools(IEnumerable<VirtualDisk> disks) =>
        _pools.GetValue(disks, static snapshot => StorageSpacesDiscoveryScope.Discover(snapshot as IReadOnlyList<VirtualDisk> ?? [.. snapshot])
            .Select(found => found.Pool).OfType<OpenedPool>().ToArray());
}
