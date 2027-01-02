using System;
using System.Collections.Generic;
using System.IO;
using DiscUtils.Streams;
using LTRData.Extensions.Compatibility;

namespace DiscUtils.Fat;

public sealed partial class FatFileSystem
{
    /// <summary>
    ///     One past the last cluster that both lies in the data region and has an entry in the FAT. Clusters start at 2.
    /// </summary>
    private uint EndDataCluster
    {
        get
        {
            var dataSectors = Math.Max(0, TotalSectors - ClusterReader.FirstDataSector);
            return (uint)Math.Min(Fat.NumEntries, 2 + (dataSectors / ClusterReader.SectorsPerCluster));
        }
    }

    /// <inheritdoc />
    /// <remarks>
    ///     FAT stores file content as it is, so no range has any flags. The ranges describe the file as it was when this method
    ///     was called. After the file system has allocated or freed any cluster, for this file or another, the next step of an
    ///     enumeration throws <see cref="InvalidOperationException" />. A cluster chain that ends or loops before the length of
    ///     the file, leaves the data region, or runs into a free or bad cluster throws <see cref="IOException" /> when the
    ///     enumeration reaches that point. This also holds when only the FAT entry of the last cluster of the file says free or
    ///     bad, although reading such a file can still succeed. Ranges are not checked against the length of the underlying
    ///     stream, so those of a truncated image can lie beyond its end.
    /// </remarks>
    public IEnumerable<FileExtent> GetFileExtents(string path)
    {
        ObjectDisposedException.ThrowIf(IsClosed, this);

        var entry = GetDirectoryEntry(path) ?? throw new FileNotFoundException("File not found", path);

        if (entry.Attributes.HasFlag(FatAttributes.Directory))
        {
            throw new IOException("Attempt to query file allocation for a directory");
        }

        return EnumerateFileExtents(entry.FirstCluster, entry.FileSize, Fat.Version);
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Lists the clusters of the data region whose entry in the active FAT is zero. After the file system has allocated or
    ///     freed any cluster, the next step of an enumeration throws <see cref="InvalidOperationException" />; enumerating the
    ///     sequence again starts over with the new state.
    /// </remarks>
    public IEnumerable<StreamExtent> GetFreeExtents()
    {
        ObjectDisposedException.ThrowIf(IsClosed, this);
        CheckMutationState();

        return EnumerateFreeExtents();
    }

    private IEnumerable<FileExtent> EnumerateFileExtents(uint firstCluster, long fileLength, long fatVersion)
    {
        CheckExtentState(fatVersion);

        long clusterSize = ClusterReader.ClusterSize;
        var endCluster = EndDataCluster;

        // One bit per visited cluster, in words that are only created where the chain goes, to detect loops.
        var visited = new Dictionary<uint, ulong>();

        var cluster = firstCluster;
        long offset = 0;
        long runFileOffset = 0;
        long runVolumeOffset = 0;
        long runLength = 0;

        // The length of the file bounds the walk. Clusters that the chain has beyond it are not looked at.
        while (offset < fileLength)
        {
            // On the very largest FAT32 volumes the numbers of the end marks are within the range of the clusters.
            if (cluster < 2 || cluster >= endCluster || Fat.IsEndOfChain(cluster))
            {
                throw new IOException(
                    $"Corrupt FAT: the cluster chain ends or leaves the data region at file offset {offset} (cluster 0x{cluster:X})");
            }

            var next = Fat.GetNext(cluster);

            if (FileAllocationTable.IsFree(next) || Fat.IsBadCluster(next))
            {
                throw new IOException($"Corrupt FAT: the cluster chain uses the free or bad cluster 0x{cluster:X}");
            }

            visited.TryGetValue(cluster >> 6, out var word);
            var bit = 1UL << (int)(cluster & 63);

            if ((word & bit) != 0)
            {
                throw new IOException($"Corrupt FAT: the cluster chain loops at cluster 0x{cluster:X}");
            }

            visited[cluster >> 6] = word | bit;

            var volumeOffset = ClusterReader.GetBaseStreamPositionForCluster(cluster);
            var length = Math.Min(clusterSize, fileLength - offset);

            if (runLength > 0 && volumeOffset == runVolumeOffset + runLength)
            {
                runLength += length;
            }
            else
            {
                if (runLength > 0)
                {
                    yield return new FileExtent(runFileOffset, runLength, runVolumeOffset, runLength, 0, FileExtentFlags.None);
                    CheckExtentState(fatVersion);
                }

                runFileOffset = offset;
                runVolumeOffset = volumeOffset;
                runLength = length;
            }

            offset += length;
            cluster = next;
        }

        if (runLength > 0)
        {
            yield return new FileExtent(runFileOffset, runLength, runVolumeOffset, runLength, 0, FileExtentFlags.None);
            CheckExtentState(fatVersion);
        }
    }

    private IEnumerable<StreamExtent> EnumerateFreeExtents()
    {
        ObjectDisposedException.ThrowIf(IsClosed, this);
        CheckMutationState();

        var fatVersion = Fat.Version;
        long clusterSize = ClusterReader.ClusterSize;
        var endCluster = EndDataCluster;

        for (uint cluster = 2; cluster < endCluster; cluster++)
        {
            if (!FileAllocationTable.IsFree(Fat.GetNext(cluster)))
            {
                continue;
            }

            var first = cluster;

            while (cluster + 1 < endCluster && FileAllocationTable.IsFree(Fat.GetNext(cluster + 1)))
            {
                cluster++;
            }

            yield return new StreamExtent(ClusterReader.GetBaseStreamPositionForCluster(first), (cluster - first + 1) * clusterSize);

            CheckExtentState(fatVersion);
        }
    }

    private void CheckExtentState(long fatVersion)
    {
        ObjectDisposedException.ThrowIf(IsClosed, this);
        CheckMutationState();

        if (Fat.Version != fatVersion)
        {
            throw new InvalidOperationException("The file allocation table was changed during the enumeration");
        }
    }
}