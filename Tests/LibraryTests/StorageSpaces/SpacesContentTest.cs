using System.Collections.Generic;
using System.Linq;
using DiscUtils;
using DiscUtils.StorageSpaces;
using LibraryTests.Dataset;

namespace LibraryTests.StorageSpaces;

/// <summary>
///     Content of the Windows-made pools of the Storage Spaces dataset (<see cref="SpacesDataset" />), end to end through the generic API and the
///     public one. Every fixture's spaces are found by their documented identity among the volumes of one <see cref="VolumeManager" /> holding
///     all members (registered through <c>SetupComplete</c>), and sampled; <see cref="FullyRead" /> lists the spaces read unit by unit. Each unit
///     is checked against the manifest's position-coded content at its own offset (zeros where Windows never wrote). A space holding a file
///     system (<see cref="SpacesFixtureSpace.FileSystem" />) is checked file by file instead (<see cref="SpacesFileSystemTest.CheckFileSystemSpaces" />).
/// </summary>
public class SpacesContentTest
{
    /// <summary>
    ///     The spaces read in full, one per kind of layout: (fixture, space, what it covers). The other spaces of every fixture are sampled by
    ///     <see cref="EverySpaceOfEveryFixture_MatchesWindowsContent" />.
    /// </summary>
    public static IEnumerable<object[]> FullyRead() =>
    [
        ["win2012-simple", "win2012-simple-s1", "simple, oldest release (Windows Server 2012)"],
        ["win2028pre-simple", "win2028pre-simple-s1", "simple, newest release (Windows Server 2028 preview)"],
        ["win2025-mirror3", "win2025-mirror3-s1", "three-way mirror"],
        ["win2025-thin", "win2025-thin-s2", "thin two-way mirror (holes read as zeros)"],
        ["win2016-parity", "win2016-parity-s1", "single parity with an unclean journal (replay)"],
        ["win2025-dirtycache", "win2025-dirtycache-s1", "single parity with an undestaged write-back cache"],
        ["win2025-tiered", "win2025-tiered-s1", "tiered (mirror tiers on two media)"],
        ["win2025-sector4k", "win2025-sector4k-s3", "single parity on 4096-byte sectors"],
        ["win2025-parity2", "win2025-parity2-s2", "dual parity at a 64 KiB interleave"]
    ];

    public static IEnumerable<object[]> Fixtures() => SpacesTestSupport.FixtureData();

    [SpacesTheory]
    [MemberData(nameof(Fixtures))]
    public void EverySpaceOfEveryFixture_MatchesWindowsContent(string fixtureName)
    {
        using var fixture = SpacesFixture.Open(fixtureName);

        foreach (var disk in fixture.Disks)
        {
            Assert.False(disk.Content.CanWrite, $"{fixtureName}: a member is open for writing.");
        }

        var manager = SpacesTestSupport.Manager(fixture);
        var volumes = SpacesTestSupport.VolumesBySpace(fixture, manager);

        // Generic API: the volume of each space, its length, status and content.
        foreach (var pair in volumes)
        {
            var (space, volume) = (pair.Key, pair.Value);
            Assert.Equal(space.Size, volume.Length);
            Assert.Equal(SpacesTestSupport.StatusOf(space.HealthStatus), volume.Status);
            using var stream = volume.Open();
            SpacesTestSupport.CheckSamples(stream, space);
        }

        // Public API: the same pool, its spaces by name, as disks.
        var pool = StorageSpacesPool.Open(fixture.Disks);
        Assert.Equal(fixture.PoolId, pool.Id);
        Assert.Equal(fixture.Spaces.Count, pool.Spaces.Count);
        Assert.Equal(0, pool.MissingDriveCount);

        foreach (var space in fixture.Spaces.Where(s => s.FileSystem is null))
        {
            var publicSpace = SpacesTestSupport.Find(pool, space);
            Assert.Equal(space.VirtualDiskId, publicSpace.Id);
            Assert.Equal(space.Size, publicSpace.Length);
            Assert.Equal(SpacesTestSupport.StatusOf(space.HealthStatus), publicSpace.Status);
            using var disk = publicSpace.OpenDisk();
            Assert.Equal(space.Size, disk.Capacity);
            SpacesTestSupport.CheckSamples(disk.Content, space, 8);
        }

        // Spaces holding a file system: its volume through both APIs, every listed file with its length and hash.
        SpacesFileSystemTest.CheckFileSystemSpaces(fixture, manager.GetLogicalVolumes(), pool, []);
    }

    [SpacesTheory]
    [MemberData(nameof(FullyRead))]
    public void FullyReadSpace_EveryUnitMatchesWindowsContent(string fixtureName, string spaceName, string covers)
    {
        Assert.NotNull(covers);
        using var fixture = SpacesFixture.Open(fixtureName);
        var space = fixture.Space(spaceName);
        var volume = SpacesTestSupport.VolumesBySpace(fixture, SpacesTestSupport.Manager(fixture))[space];
        using var stream = volume.Open();
        SpacesTestSupport.CheckEveryUnit(stream, space);
    }

    [SpacesFact]
    public void EveryListedFileHasItsLength() => DatasetChecks.ListedFilesHaveTheirLength(SpacesDataset.Spaces);

    [SpacesFact]
    public void EveryFixtureHasMembersAndSpaces()
    {
        var fixtures = SpacesDataset.Spaces.Fixtures;
        Assert.NotEmpty(fixtures);

        foreach (var name in fixtures)
        {
            Assert.NotEmpty(SpacesDataset.Spaces.Members(name));
            Assert.NotEmpty(DatasetManifest.Entries(DatasetManifest.ForImage(SpacesDataset.Spaces, name), "virtualDisks"));
        }
    }
}