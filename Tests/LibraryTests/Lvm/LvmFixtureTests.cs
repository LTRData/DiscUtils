using DiscUtils;
using DiscUtils.Raw;
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace LibraryTests.Lvm;

/// <summary>Optional Linux LVM2 2.03.31 image pairs and independent payload hashes from LVM-fixtures.md.</summary>
public class LvmFixtureTests
{
    private const string Variable = "DISCUTILS_LVM_FIXTURES";

    /// <summary>A configured directory must contain all six raw images.</summary>
    public sealed class FixtureTheoryAttribute : TheoryAttribute
    {
        public FixtureTheoryAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Variable)))
            {
                Skip = $"Set {Variable} to the LVM2 fixture directory.";
            }
        }
    }

    // Linux 7.0 statfs on the offline ext4 volumes. DiscUtils reports f_bfree, including reserved space.
    [FixtureTheory]
    [InlineData("linear", 90116096, 31367168, 58748928)]
    [InlineData("raid0", 90116096, 88580096, 1536000)]
    [InlineData("raid1", 35094528, 33558528, 1536000)]
    public void SpaceMatchesLinux(string layout, long size, long free, long used)
    {
        using var first = OpenDisk(layout, 1);
        using var second = OpenDisk(layout, 2);
        var volume = Discover(first, second);
        using var fs = Assert.Single(FileSystemManager.DetectFileSystems(volume)).Open(volume);
        Assert.Equal(size, fs.Size);
        Assert.Equal(free, fs.AvailableSpace);
        Assert.Equal(used, fs.UsedSpace);
        var allocation = Assert.IsAssignableFrom<IClusterBasedFileSystem>(fs);
        Assert.Equal(volume.Length, allocation.TotalClusters * allocation.ClusterSize);
        Assert.Equal(volume.Length, allocation.TotalSectors * allocation.SectorSize);
    }

    [FixtureTheory]
    [InlineData("linear", 96, "ffbb9c0b1a6b686c537e549b91db76e2fd1e1392a13b73c9a7b2bc639ec9d784")]
    [InlineData("raid0", 96, "b8ee08185da3bdad1e0f99ddd9f1a31f0255289ecc07491373bde9a5d76169f9")]
    [InlineData("raid1", 40, "b28d168ed264dbc183c46bb6bde0ae136f570efec026f92e87abe8cb83428da4")]
    public async Task ReadPayload(string layout, int sizeMiB, string sha256)
    {
        using var first = OpenDisk(layout, 1);
        using var second = OpenDisk(layout, 2);
        var volume = Discover(second, first);
        Assert.Equal(sizeMiB * 1024L * 1024, volume.Length);
        var info = Assert.Single(FileSystemManager.DetectFileSystems(volume));
        using var fs = info.Open(volume);
        Assert.Equal("LVM_" + layout.ToUpperInvariant(), fs.VolumeLabel);
        Assert.Equal($"LVM {layout} fixture", Encoding.UTF8.GetString(fs.ReadAllBytes("fixture.txt")).TrimEnd());
        using var payload = fs.OpenFile("payload.txt", FileMode.Open, FileAccess.Read);
        using var hash = SHA256.Create();
        var sync = hash.ComputeHash(payload);
        Assert.Equal(sha256, BitConverter.ToString(sync).Replace("-", "").ToLowerInvariant());
        payload.Position = 0;
        using var sink = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
        await payload.CopyToAsync(sink);
        sink.FlushFinalBlock();
        Assert.Equal(sync, hash.Hash);
    }

    private static Disk OpenDisk(string layout, int member)
    {
        var path = Environment.GetEnvironmentVariable(Variable) ?? throw new InvalidOperationException(Variable);
        return new Disk(Path.Combine(path, $"lvm-{layout}-{member}.raw"), FileAccess.Read, useAsync: true);
    }

    private static LogicalVolumeInfo Discover(Disk first, Disk second)
    {
        DiscUtils.Lvm.Formats.Register();
        DiscUtils.Ext.Formats.Register();
        var manager = new VolumeManager(first);
        manager.AddDisk(second);
        Assert.Equal(2, manager.GetPhysicalVolumes().Length);
        var volume = Assert.Single(manager.GetLogicalVolumes());
        Assert.Equal(LogicalVolumeStatus.Healthy, volume.Status);
        return volume;
    }
}
