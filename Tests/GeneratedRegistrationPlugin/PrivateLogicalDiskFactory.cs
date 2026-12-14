using System.Collections.Generic;
using DiscUtils;
using DiscUtils.Internal;
using DiscUtils.Streams;

namespace GeneratedRegistrationPlugin;

/// <summary>Exercises the generated logical-volume registration path from an external library.</summary>
[LogicalVolumeFactory]
public sealed class PrivateLogicalDiskFactory : LogicalVolumeFactory, ILogicalDiskProvider
{
    public override bool HandlesPhysicalVolume(PhysicalVolumeInfo volume) => false;

    public override void MapDisks(IEnumerable<VirtualDisk> disks, Dictionary<string, LogicalVolumeInfo> result)
    {
    }

    public void MapLogicalDisks(IEnumerable<VirtualDisk> disks, Dictionary<string, LogicalDiskInfo> result)
    {
        foreach (var member in disks)
        {
            if (member.Capacity == 65536)
            {
                var info = new LogicalDiskInfo("generated:1", null, "Generated disk", 4096,
                    LogicalDiskStatus.Healthy, () => new DiscUtils.Raw.Disk(
                        new SubStream(member.Content, Ownership.None, 0, 4096), Ownership.Dispose));
                result.Add(info.Identity, info);
                break;
            }
        }
    }
}
