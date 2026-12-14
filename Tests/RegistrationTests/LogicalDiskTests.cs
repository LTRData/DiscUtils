using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.Internal;
using DiscUtils.Streams;
using Xunit;
using Disk = DiscUtils.Raw.Disk;

namespace RegistrationTests;

public sealed class LogicalDiskTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DiscoverySharesOnlyTheCurrentMemberSnapshotAndOpensIndependentDisks(bool disksFirst)
    {
        var firstBytes = new byte[4096];
        var secondBytes = new byte[4096];
        firstBytes[4095] = 0x31;
        secondBytes[0] = 0x72;
        using var first = new MemoryStream(firstBytes, writable: false);
        using var second = new MemoryStream(secondBytes, writable: false);
        using var secondDisk = new Disk(second, Ownership.None);
        var diskScans = 0;
        var volumeScans = 0;
        var opens = 0;
        IEnumerable<VirtualDisk>? volumeMembers = null;
        IEnumerable<VirtualDisk>? diskMembers = null;

        using var provider = new Provider
        {
            Volumes = members =>
            {
                volumeScans++;
                volumeMembers = members;
            },
            Disks = (members, result) =>
            {
                diskScans++;
                diskMembers = members;
                var degraded = members.Count() == 1;
                var info = new LogicalDiskInfo("example:span", "Data", "Linear", members.Sum(d => d.Capacity),
                    degraded ? LogicalDiskStatus.Degraded : LogicalDiskStatus.Healthy,
                    () =>
                    {
                        opens++;
                        var views = members.Select(d => new SubStream(d.Content, Ownership.None, 0, d.Capacity)).ToArray();
                        return new Disk(new ConcatStream(Ownership.Dispose, views), Ownership.Dispose);
                    }, degraded ? "Missing second member" : null);
                result.Add(info.Identity, info);
            }
        };

        var manager = new VolumeManager();
        Assert.Empty(manager.GetLogicalDisks());
        Assert.Equal(0, diskScans);
        manager.AddDisk(first);
        if (disksFirst)
        {
            Assert.Single(manager.GetLogicalDisks());
            Assert.Equal(0, volumeScans);
        }
        else
        {
            Assert.Single(manager.GetPhysicalVolumes());
            Assert.Equal(0, diskScans);
        }

        var snapshot = manager.GetLogicalDisks();
        var original = Assert.Single(snapshot);
        var volume = Assert.Single(manager.GetPhysicalVolumes());
        Assert.Same(volume, manager.GetVolume(volume.Identity));
        Assert.Same(volumeMembers, diskMembers);
        Assert.Equal(LogicalDiskStatus.Degraded, original.Status);
        Assert.Equal("Missing second member", original.Description);
        Assert.Equal(4096, original.Capacity);
        Assert.Null(manager.GetVolume(original.Identity));
        Array.Clear(snapshot, 0, snapshot.Length);
        Assert.Same(original, Assert.Single(manager.GetLogicalDisks()));
        Assert.Equal(1, diskScans);
        Assert.Equal(1, volumeScans);

        var previousMembers = diskMembers;
        manager.AddDisk(secondDisk);
        var complete = Assert.Single(manager.GetLogicalDisks());
        Assert.Equal(2, manager.GetPhysicalVolumes().Length);
        Assert.Same(volumeMembers, diskMembers);
        Assert.NotSame(previousMembers, diskMembers);
        Assert.Equal(2, diskScans);
        Assert.Equal(2, volumeScans);
        Assert.Equal(original.Identity, complete.Identity);
        Assert.Equal("Data", complete.Name);
        Assert.Equal("Linear", complete.TypeAsString);
        Assert.Equal(8192, complete.Capacity);
        Assert.Equal(LogicalDiskStatus.Healthy, complete.Status);
        Assert.Null(complete.Description);
        Assert.Equal(0, opens);

        using (var prior = original.OpenDisk())
        {
            Assert.Equal(4096, prior.Capacity);
        }

        using (var a = complete.OpenDisk())
        {
            Assert.False(a.CanWrite);
            a.Content.Position = 4095;
            using (var b = complete.OpenDisk())
            {
                Assert.NotSame(a, b);
                b.Content.Position = 4095;
                var bytes = new byte[2];
                Assert.Equal(2, await b.Content.ReadAsync(bytes, 0, 2, CancellationToken.None));
                Assert.Equal(new byte[] { 0x31, 0x72 }, bytes);
                Assert.Equal(4095, a.Content.Position);
                Assert.Equal(4097, b.Content.Position);
            }

            Assert.Equal(0x31, a.Content.ReadByte());
            Assert.Equal(0x72, a.Content.ReadByte());
        }

        Assert.Equal(3, opens);
        Assert.True(first.CanRead);
        Assert.True(second.CanRead);
        Assert.True(secondDisk.Content.CanRead);
    }

    [Fact]
    public void FailedScansAreRetriedIndependentlyAndDoNotPublishPartialMappings()
    {
        using var stream = new MemoryStream(new byte[4096]);
        var manager = new VolumeManager(stream);
        var diskCalls = 0;
        using var provider = new Provider
        {
            Volumes = _ => throw new InvalidDataException("Unsupported volume layout"),
            Disks = (_, result) =>
            {
                if (++diskCalls == 1)
                {
                    result.Add("test:partial", Unavailable("test:partial"));
                    throw new IOException("Member read failed");
                }

                result.Add("test:missing", Unavailable("test:missing"));
                result.Add("test:usable", new LogicalDiskInfo("test:usable", null, "Example", 4096,
                    LogicalDiskStatus.Healthy, () => new Disk(stream, Ownership.None)));
            }
        };

        Assert.Throws<InvalidDataException>(() => manager.GetLogicalVolumes());
        Assert.Throws<IOException>(() => manager.GetLogicalDisks());
        var disks = manager.GetLogicalDisks();
        Assert.Equal(2, disks.Length);
        var failed = Assert.Single(disks, d => d.Identity == "test:missing");
        Assert.Equal(LogicalDiskStatus.Failed, failed.Status);
        Assert.Null(failed.Name);
        Assert.Contains("Missing member", Assert.Throws<IOException>(() => failed.OpenDisk()).Message);
        using var usable = Assert.Single(disks, d => d.Identity == "test:usable").OpenDisk();
        Assert.Equal(4096, usable.Capacity);

        provider.Volumes = null;
        Assert.Single(manager.GetPhysicalVolumes());
        Assert.Equal(2, manager.GetLogicalDisks().Length);
        Assert.Equal(2, diskCalls);
    }

    [Fact]
    public void RejectsMismatchedKeysAndDuplicateIdentitiesWithoutLosingVolumeCache()
    {
        using var member = new MemoryStream(new byte[4096]);
        var manager = new VolumeManager(member);
        var physical = Assert.Single(manager.GetPhysicalVolumes());
        using var first = new Provider { Disks = (_, result) => result.Add("wrong", Unavailable("id")) };
        Assert.Throws<InvalidDataException>(() => manager.GetLogicalDisks());
        first.Disks = (_, result) => result["id"] = Unavailable("id");
        using var second = new Provider { Disks = (_, result) => result["id"] = Unavailable("id") };
        Assert.Throws<ArgumentException>(() => manager.GetLogicalDisks());
        second.Disks = (_, result) => result["ID"] = Unavailable("ID");
        Assert.Equal(2, manager.GetLogicalDisks().Length);
        Assert.Same(physical, manager.GetVolume(physical.Identity));
    }

    [Fact]
    public void RevalidatesCapacityAndReleasesARejectedViewBeforeRetry()
    {
        var attempt = 0;
        using var wrong = new MemoryStream(new byte[2048]);
        var info = new LogicalDiskInfo("test:retry", null, "Test", 4096, LogicalDiskStatus.Healthy,
            () => ++attempt switch
            {
                1 => throw new IOException("Transient failure"),
                2 => new Disk(wrong, Ownership.Dispose),
                _ => new Disk(new MemoryStream(new byte[4096]), Ownership.Dispose)
            });

        Assert.Throws<IOException>(() => info.OpenDisk());
        Assert.Throws<InvalidDataException>(() => info.OpenDisk());
        Assert.False(wrong.CanRead);
        using var opened = info.OpenDisk();
        Assert.Equal(4096, opened.Capacity);
    }

    [Fact]
    public void RequiresValidMetadataAndAnOpenerForEveryUsableDisk()
    {
        Assert.Throws<ArgumentException>(() => Unavailable(" "));
        Assert.Throws<ArgumentException>(() => new LogicalDiskInfo("id", null, "", 0, LogicalDiskStatus.Failed, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LogicalDiskInfo("id", null, "Test", -1, LogicalDiskStatus.Failed, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LogicalDiskInfo("id", null, "Test", 0, (LogicalDiskStatus)99, null));
        Assert.Throws<ArgumentNullException>(() => new LogicalDiskInfo("id", null, "Test", 0, LogicalDiskStatus.Healthy, null));
        Assert.Throws<ArgumentNullException>(() => new LogicalDiskInfo("id", null, "Test", 0, LogicalDiskStatus.Degraded, null));
        Assert.Equal(1L << 42, Unavailable("large").Capacity);
    }

    private static LogicalDiskInfo Unavailable(string id)
        => new(id, null, "Example", 1L << 42, LogicalDiskStatus.Failed, null, "Missing member");

    // Registration is process-wide. The assembly runs tests serially and each test detaches
    // its delegates on disposal so no member or behavior escapes into a later test.
    private sealed class Provider : LogicalVolumeFactory, ILogicalDiskProvider, IDisposable
    {
        public Provider()
        {
            VolumeManager.RegisterLogicalVolumeFactory(this);
        }

        internal Action<IEnumerable<VirtualDisk>>? Volumes { get; set; }
        internal Action<IEnumerable<VirtualDisk>, Dictionary<string, LogicalDiskInfo>>? Disks { get; set; }

        public override bool HandlesPhysicalVolume(PhysicalVolumeInfo volume) => false;

        public override void MapDisks(IEnumerable<VirtualDisk> disks, Dictionary<string, LogicalVolumeInfo> result)
            => Volumes?.Invoke(disks);

        public void MapLogicalDisks(IEnumerable<VirtualDisk> disks, Dictionary<string, LogicalDiskInfo> result)
            => Disks?.Invoke(disks, result);

        public void Dispose()
        {
            Disks = null;
            Volumes = null;
        }
    }
}
