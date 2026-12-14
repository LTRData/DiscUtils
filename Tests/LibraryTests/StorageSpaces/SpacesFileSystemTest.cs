using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.Partitions;
using DiscUtils.StorageSpaces;
using LibraryTests.Dataset;
using FileSystemInfo = DiscUtils.FileSystemInfo;

namespace LibraryTests.StorageSpaces;

/// <summary>
///     The partition and file system Windows made in a space (a manifest's <c>virtualDisks[].fileSystem</c>): the GPT partition, its volume and every
///     entry Windows listed with its length and SHA-256.
/// </summary>
internal sealed class SpacesFixtureFileSystem
{
    public SpacesFixtureFileSystem(Dictionary<string, object?> entry)
    {
        Name = DatasetManifest.Str(entry, "fileSystem")!;
        PartitionStyle = DatasetManifest.Str(entry, "partitionStyle")!;
        var partition = (Dictionary<string, object?>)entry["partition"]!;
        PartitionGuid = new Guid(DatasetManifest.Str(partition, "Guid")!);
        PartitionOffset = DatasetManifest.Num(partition, "Offset");
        PartitionSize = DatasetManifest.Num(partition, "Size");
        var volume = (Dictionary<string, object?>)entry["volume"]!;
        Label = DatasetManifest.Str(volume, "FileSystemLabel") ?? string.Empty;
        Entries = DatasetManifest.Entries(entry)
                                 .Select(e => new SpacesFixtureEntry(DatasetManifest.Str(e, "path")!, DatasetManifest.Bool(e, "directory"),
                                     DatasetManifest.Bool(e, "directory") ? 0 : DatasetManifest.Num(e, "length"), DatasetManifest.Str(e, "sha256")))
                                 .ToList();
    }

    /// <summary>The file system's name as Windows gives it (<c>NTFS</c>, <c>ReFS</c>), which is also DiscUtils' detector name.</summary>
    public string Name { get; }

    /// <summary><c>MSFT_Disk.PartitionStyle</c> of the space's disk (<c>GPT</c>).</summary>
    public string PartitionStyle { get; }

    /// <summary><c>MSFT_Partition.Guid</c>: the partition's unique GUID, which names its volume.</summary>
    public Guid PartitionGuid { get; }

    /// <summary><c>MSFT_Partition.Offset</c> in bytes from the start of the space.</summary>
    public long PartitionOffset { get; }

    /// <summary><c>MSFT_Partition.Size</c> in bytes.</summary>
    public long PartitionSize { get; }

    /// <summary><c>MSFT_Volume.FileSystemLabel</c>.</summary>
    public string Label { get; }

    public IReadOnlyList<SpacesFixtureEntry> Entries { get; }

    /// <summary>
    ///     Detects the file system with <paramref name="detect" /> (DiscUtils must find exactly the manifest's), opens it with
    ///     <paramref name="open" />, and checks the label and every entry: each directory exists, each file exists with its length and SHA-256.
    /// </summary>
    public void Check(string where, Func<IEnumerable<FileSystemInfo>> detect, Func<FileSystemInfo, DiscFileSystem> open)
    {
        var detected = detect().ToList();
        Assert.True(detected.Count == 1 && detected[0].Name == Name,
            $"{where}: expected {Name}, detected {string.Join(", ", detected.Select(d => d.Name))}.");

        using var fs = open(detected[0]);
        Assert.Equal(Label, fs.VolumeLabel);
        Assert.NotEmpty(Entries);

        foreach (var entry in Entries)
        {
            if (entry.Directory)
            {
                Assert.True(fs.DirectoryExists(entry.Path), $"{where}: directory {entry.Path} is missing.");
                continue;
            }

            Assert.True(fs.FileExists(entry.Path), $"{where}: file {entry.Path} is missing.");
            Assert.Equal(entry.Length, fs.GetFileLength(entry.Path));
            using var stream = fs.OpenFile(entry.Path, FileMode.Open, FileAccess.Read);
            Assert.Equal(entry.Length, stream.Length);
            Assert.True(DatasetManifest.Sha256Matches(stream, entry.Sha256), $"{where}: {entry.Path} does not have SHA-256 {entry.Sha256}.");
        }
    }
}

/// <summary>An entry of a fixture's file system (<c>fileSystem.entries[]</c>); a directory has no length or hash.</summary>
internal sealed record SpacesFixtureEntry(string Path, bool Directory, long Length, string? Sha256);

/// <summary>
///     Spaces holding a GPT disk with an NTFS or ReFS volume (the <c>win2028pre-ntfs</c> and <c>win2028pre-refs</c> fixtures, Windows Server 2028
///     preview): the volume inside the space is found by its partition's GUID, both through a <see cref="VolumeManager" /> and through
///     <see cref="StorageSpace.OpenDisk" />, and every file Windows listed reads back with its length and SHA-256, also with each member left out
///     in turn (both spaces survive one missing member: a two-way mirror and single parity).
/// </summary>
public class SpacesFileSystemTest
{
    public static IEnumerable<object[]> OneMemberMissing()
    {
        foreach (var fixture in new[] { "win2028pre-ntfs", "win2028pre-refs" })
        {
            for (var i = 0; i < 4; i++)
            {
                yield return [fixture, i];
            }
        }
    }

    /// <summary>
    ///     Checks every space of <paramref name="fixture" /> that holds a file system, through the volume manager's volumes and through the
    ///     public API's disk over the space. The volumes the manager shows for the space are those <see cref="StorageSpace.GetVolumeIdentities" />
    ///     names, one per partition; none is the whole space.
    /// </summary>
    internal static void CheckFileSystemSpaces(SpacesFixture fixture, IReadOnlyList<LogicalVolumeInfo> volumes, StorageSpacesPool pool,
        ICollection<string> missingMembers)
    {
        foreach (var space in fixture.Spaces.Where(s => s.FileSystem is not null))
        {
            var fs = space.FileSystem!;
            Assert.Equal("GPT", fs.PartitionStyle);
            var expectedStatus = missingMembers.Count == 0 ? SpacesTestSupport.StatusOf(space.HealthStatus) : space.ExpectedStatus(missingMembers);
            Assert.NotEqual(LogicalVolumeStatus.Failed, expectedStatus);

            // The volume manager: one volume per partition, the file system's named by its partition GUID; no whole-space volume.
            var publicSpace = SpacesTestSupport.Find(pool, space);
            var identities = publicSpace.GetVolumeIdentities();
            var identity = SpacesTestSupport.VolumeIdentity(fs.PartitionGuid);
            Assert.Contains(identity, identities, StringComparer.OrdinalIgnoreCase);
            Assert.All(identities, id => Assert.Single(volumes, v => string.Equals(v.Identity, id, StringComparison.OrdinalIgnoreCase)));
            var whole = SpacesTestSupport.VolumeIdentity(SpacesTestSupport.ExpectedIdentity(fixture.PoolId, space.VirtualDiskId, 0));
            Assert.DoesNotContain(volumes, v => string.Equals(v.Identity, whole, StringComparison.OrdinalIgnoreCase));

            var volume = volumes.Single(v => string.Equals(v.Identity, identity, StringComparison.OrdinalIgnoreCase));
            Assert.Equal(fs.PartitionSize, volume.Length);
            Assert.Equal(expectedStatus, volume.Status);
            Assert.Equal(expectedStatus, publicSpace.Status);
            fs.Check($"{space.Name} (volume manager)", () => FileSystemManager.DetectFileSystems(volume), info => info.Open(volume));

            // The public API: the space as a disk, its GPT, the partition at Windows' offset.
            using var disk = publicSpace.OpenDisk();
            Assert.Equal(space.Size, disk.Capacity);
            var table = Assert.IsType<GuidPartitionTable>(disk.Partitions);
            var partition = Assert.Single(table.Partitions.OfType<GuidPartitionInfo>(), p => p.Identity == fs.PartitionGuid);
            Assert.Equal(fs.PartitionOffset, partition.FirstSector * disk.SectorSize);
            Assert.Equal(fs.PartitionSize, partition.SectorCount * disk.SectorSize);
            using var content = partition.Open();
            fs.Check($"{space.Name} (OpenDisk)", () => FileSystemManager.DetectFileSystems(content), info => info.Open(content));
        }
    }

    [SpacesTheory("win2028pre-ntfs", "win2028pre-refs")]
    [MemberData(nameof(OneMemberMissing))]
    public void OneMemberMissing_EveryFileReadsBack(string fixtureName, int missing)
    {
        using var fixture = SpacesFixture.Open(fixtureName, missing);
        var missingIds = new[] { fixture.MemberUniqueId(missing) };
        var volumes = SpacesTestSupport.Manager(fixture).GetLogicalVolumes();
        var pool = StorageSpacesPool.Open(fixture.Disks);
        Assert.Equal(1, pool.MissingDriveCount);
        CheckFileSystemSpaces(fixture, volumes, pool, missingIds);
    }
}