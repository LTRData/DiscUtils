using DiscUtils.Partitions;

namespace DiscUtils.StorageSpaces.Disks.Internal;

/// <summary>Where a partition DiscUtils found lies on its disk, in bytes.</summary>
internal static class PartitionOffsets
{
    /// <summary>
    ///     The byte offset and length of <paramref name="partition" /> of <paramref name="table" /> on <paramref name="disk" />: from the
    ///     partition's own stream (<c>GetPositionInBaseStream</c>), or, when that stream does not lead back to the
    ///     disk's content, from its first sector and the sector size the table uses (the disk's geometry for a GPT, its BIOS geometry for an
    ///     MBR, as <c>GuidPartitionTable.Open</c> and <c>BiosPartitionTable.Open</c> compute it).
    /// </summary>
    public static bool TryGet(VirtualDisk disk, PartitionTable table, PartitionInfo partition, out long offset, out long length)
    {
        using var stream = partition.Open();
        length = stream.Length;

        if (stream.GetPositionInBaseStream(disk.Content, 0) is { } start)
        {
            offset = start;
            return true;
        }

        var geometry = table is GuidPartitionTable ? disk.Geometry : disk.BiosGeometry;
        var bytesPerSector = geometry?.BytesPerSector ?? 0;

        if (bytesPerSector <= 0 || partition.FirstSector < 0 || partition.FirstSector > long.MaxValue / bytesPerSector)
        {
            offset = 0;
            return false;
        }

        offset = partition.FirstSector * bytesPerSector;
        return true;
    }
}