using System.Collections.Generic;
using DiscUtils.Internal;

namespace DiscUtils;

/// <summary>Optional capability of a <see cref="LogicalVolumeFactory"/> that can reconstruct whole disks.</summary>
/// <remarks>
/// Register the factory once through the existing logical-volume registration APIs. Disk and volume
/// discovery can run independently in either order. The manager passes the same read-only member
/// snapshot to both mapping methods until another disk is added, so providers can share discovery
/// by snapshot. Registered factories can be used by multiple managers and must not retain members
/// in global state.
/// </remarks>
public interface ILogicalDiskProvider
{
    /// <summary>Describes reconstructed disks without opening them or enumerating their volumes.</summary>
    /// <param name="disks">Borrowed member disks in the order supplied to the manager.</param>
    /// <param name="result">An empty dictionary for this provider. Add each disk once using its
    /// <see cref="LogicalDiskInfo.Identity"/> as the key. Identities must be unique across providers.</param>
    void MapLogicalDisks(IEnumerable<VirtualDisk> disks, Dictionary<string, LogicalDiskInfo> result);
}
