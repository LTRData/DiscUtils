using DiscUtils.StorageSpaces.Disks;
using DiscUtils.StorageSpaces.Records;

namespace DiscUtils.StorageSpaces;

/// <summary>A drive of the pool: its record, and its member disk when one of the given disks is it.</summary>
/// <param name="Record">The DRIVE record.</param>
/// <param name="Disk">The member disk, or null when it was not given (missing).</param>
/// <param name="Regions">The drive's data regions, in data-area order (extents are relative to the area); empty when the disk is missing.</param>
internal sealed record PoolDrive(DriveRecord Record, PoolDisk? Disk, IReadOnlyList<DriveRegion> Regions)
{
    /// <summary>Disk offset of the start of the data area (the first region); -1 when the drive has no region.</summary>
    public long DataPosition => Regions.Count > 0 ? checked((long)Regions[0].Offset) : -1;

    /// <summary>
    ///     Translates an offset in the data area to a disk offset through the regions, as Windows maps a drive's
    ///     regions and the striping layer uses that map (Windows Server 2028 preview, build 29706). <paramref name="contiguous" /> is how many bytes from there lie in the same region.
    ///     Fails when the offset is past the last region.
    /// </summary>
    public bool TryTranslate(ulong dataOffset, out long diskOffset, out ulong contiguous)
    {
        var start = 0UL;

        foreach (var region in Regions)
        {
            if (dataOffset >= start && dataOffset - start < region.Length)
            {
                var into = dataOffset - start;
                diskOffset = checked((long)(region.Offset + into));
                contiguous = region.Length - into;
                return true;
            }

            start = checked(start + region.Length);
        }

        diskOffset = -1;
        contiguous = 0;
        return false;
    }
}