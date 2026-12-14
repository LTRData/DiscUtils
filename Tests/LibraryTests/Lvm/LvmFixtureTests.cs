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

    [FixtureTheory]
    [InlineData("linear", 96, "ffbb9c0b1a6b686c537e549b91db76e2fd1e1392a13b73c9a7b2bc639ec9d784")]
    [InlineData("raid0", 96, "b8ee08185da3bdad1e0f99ddd9f1a31f0255289ecc07491373bde9a5d76169f9")]
    [InlineData("raid1", 40, "b28d168ed264dbc183c46bb6bde0ae136f570efec026f92e87abe8cb83428da4")]
    public async Task ReadPayload(string layout, int sizeMiB, string sha256)
    {
        var path = Environment.GetEnvironmentVariable(Variable) ?? throw new InvalidOperationException(Variable);
        DiscUtils.Lvm.Formats.Register();
        DiscUtils.Ext.Formats.Register();
        using var first = new Disk(Path.Combine(path, $"lvm-{layout}-1.raw"), FileAccess.Read, useAsync: true);
        using var second = new Disk(Path.Combine(path, $"lvm-{layout}-2.raw"), FileAccess.Read, useAsync: true);
        var manager = new VolumeManager(second);
        manager.AddDisk(first);
        Assert.Equal(2, manager.GetPhysicalVolumes().Length);
        var volume = Assert.Single(manager.GetLogicalVolumes());
        Assert.Equal(LogicalVolumeStatus.Healthy, volume.Status);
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
}
