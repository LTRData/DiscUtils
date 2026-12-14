//
// Copyright (c) 2016, Bianco Veigel
//
// Permission is hereby granted, free of charge, to any person obtaining a
// copy of this software and associated documentation files (the "Software"),
// to deal in the Software without restriction, including without limitation
// the rights to use, copy, modify, merge, publish, distribute, sublicense,
// and/or sell copies of the Software, and to permit persons to whom the
// Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.
//


using System.Collections.Generic;
using System.Linq;
using DiscUtils.Partitions;

namespace DiscUtils.Lvm;
/// <summary>
/// A class that understands Linux LVM structures, mapping physical volumes to logical volumes.
/// </summary>
public class LogicalVolumeManager
{
    private readonly List<PhysicalVolume> _devices = [];

    /// <summary>
    /// Initializes a new instance of the LogicalVolumeManager class.
    /// </summary>
    /// <param name="disks">The initial set of disks to manage.</param>
    public LogicalVolumeManager(IEnumerable<VirtualDisk> disks)
    {
        foreach (var disk in disks)
        {
            if (disk.IsPartitioned)
            {
                foreach (var partition in disk.Partitions.Partitions)
                {
                    if (PhysicalVolume.TryOpen(partition, out var pv))
                    {
                        _devices.Add(pv);
                    }
                }
            }
            else
            {
                if (PhysicalVolume.TryOpen(disk.Content, out var pv))
                {
                    _devices.Add(pv);
                }
            }
        }
    }

    /// <summary>
    /// Determines if a physical volume contains LVM data.
    /// </summary>
    /// <param name="volumeInfo">The volume to inspect.</param>
    /// <returns><c>true</c> if the physical volume contains LVM data, else <c>false</c>.</returns>
    public static bool HandlesPhysicalVolume(PhysicalVolumeInfo volumeInfo)
    {
        var partition = volumeInfo.Partition;
        return partition?.BiosType == BiosPartitionTypes.LinuxLvm ||
               partition?.GuidType == GuidPartitionTypes.LinuxLvm ||
               PhysicalVolume.CanOpen(volumeInfo);
    }

    /// <summary>
    /// Gets the logical volumes held across the set of managed disks.
    /// </summary>
    /// <returns>Visible logical volumes. Unsupported or incomplete mappings have
    /// <see cref="DiscUtils.LogicalVolumeStatus.Failed"/> status and cannot be opened.</returns>
    public IEnumerable<LogicalVolumeInfo> GetLogicalVolumes()
    {
        var devices = _devices.ToLookup(pv => pv.PvHeader.Uuid);
        var copies = from pv in _devices
                     where pv.VgMetadata?.ParsedMetadata != null
                     from groupMetadata in pv.VgMetadata.ParsedMetadata.VolumeGroupSections
                     group (Group: groupMetadata, pv.VgMetadata.Metadata) by groupMetadata.Id;

        foreach (var group in copies)
        {
            // Do not combine allocations from different committed versions of the same VG.
            var first = group.First();
            var conflicting = group.Any(copy => copy.Metadata != first.Metadata);
            var mapper = new LogicalVolumeMapper(first.Group, devices);
            foreach (var volume in first.Group.LogicalVolumes ?? [])
            {
                if ((volume.Status & LogicalVolumeStatus.Visible) != 0)
                {
                    yield return mapper.Map(volume, conflicting);
                }
            }
        }
    }
}
