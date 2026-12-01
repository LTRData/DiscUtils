using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class ClusterAllocationTest
{
    private const int Clusters = 4096;
    private const int ClusterBytes = 4096;

    private static NtfsFileSystem Format(Stream image)
    {
        // Exactly 512 bitmap bytes, followed on disk by the backup boot sector.
        long sectors = Clusters * 8 + 1;
        var geometry = Geometry.FromCapacity(sectors * 512);
        return NtfsFileSystem.Format(image, "", geometry, 0, sectors);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AllocationStopsAtLastVolumeCluster(bool asyncIo)
    {
        using var image = new SparseMemoryStream();
        using (var fs = Format(image))
        {
            // A caller can supply a backing stream longer than the NTFS volume.
            image.SetLength(image.Length + 128 * ClusterBytes);
            fs.WriteAllBytes("file", new byte[ClusterBytes]);
            using var handle = NtfsTestVolume.OpenData(fs, "file", out var buffer);
            int highFree = Enumerable.Range(Clusters / 8, Clusters - Clusters / 8)
                .Count(i => !fs.IsClusterInUse(i));
            var extension = new byte[highFree * ClusterBytes];
            extension[extension.Length - 1] = 123;
            if (asyncIo)
                await buffer.WriteAsync(ClusterBytes, extension, default);
            else
                buffer.Write(ClusterBytes, extension, 0, extension.Length);
        }

        using var reopened = new NtfsFileSystem(image);
        Assert.True(reopened.IsClusterInUse(Clusters - 1));
        Assert.Equal(Clusters, reopened.PathToClusters("file").Max(r => r.Offset + r.Count));
        Assert.Equal(123, reopened.ReadAllBytes("file").Last());
        var before = reopened.UsedSpace;
        using (var stream = reopened.OpenFile("file", FileMode.Open))
            Assert.Throws<IOException>(() => stream.SetLength(stream.Length + (long)Clusters * ClusterBytes));
        using var cold = new NtfsFileSystem(image);
        Assert.Equal(before, cold.UsedSpace);
    }
}
