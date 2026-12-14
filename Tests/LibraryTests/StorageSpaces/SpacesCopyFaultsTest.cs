using System.Collections.Generic;
using System.Linq;
using DiscUtils;
using DiscUtils.StorageSpaces;

namespace LibraryTests.StorageSpaces;

/// <summary>
///     <see cref="StorageSpace.CopyFaults" /> and <see cref="StorageSpace.OverlayCopyFaults" />: no fault on a healthy space and at least one on
///     any other, on every fixture; the cause named when members are left out or were lost while the pool was online.
/// </summary>
public class SpacesCopyFaultsTest
{
    public static IEnumerable<object[]> Fixtures() => SpacesTestSupport.FixtureData();

    [SpacesTheory]
    [MemberData(nameof(Fixtures))]
    public void Faults_PresentExactlyWhenNotHealthy(string fixtureName)
    {
        using var fixture = SpacesFixture.Open(fixtureName);
        var pool = StorageSpacesPool.Open(fixture.Disks);

        foreach (var space in pool.Spaces)
        {
            var faults = space.CopyFaults | space.OverlayCopyFaults;
            Assert.True(space.Status == LogicalVolumeStatus.Healthy == (faults == StorageSpaceCopyFaults.None),
                $"{space.Name}: {space.Status} with {space.CopyFaults} / {space.OverlayCopyFaults}");
        }
    }

    [SpacesFact("win2025-mirror2")]
    public void MemberLeftOut_IsDriveMissing()
    {
        using var fixture = SpacesFixture.Open("win2025-mirror2", 0);
        var space = StorageSpacesPool.Open(fixture.Disks).Spaces.Single();

        Assert.Equal(LogicalVolumeStatus.FailedRedundancy, space.Status);
        Assert.True(space.CopyFaults.HasFlag(StorageSpaceCopyFaults.DriveMissing));
    }

    [SpacesFact("win2025-degraded")]
    public void MemberLostWhileOnline_CopiesWithoutAnExtent()
    {
        // The manifest's extents: the mirror space's column 0 has copies 0 and 2 (copy 1 was on the lost member); the parity space's own
        // columns are whole, but its write-back cache child has the same gap.
        using var fixture = SpacesFixture.Open("win2025-degraded");
        var pool = StorageSpacesPool.Open(fixture.Disks);
        var mirror = pool.Spaces.Single(s => s.Name == "win2025-degraded-s1");
        var parity = pool.Spaces.Single(s => s.Name == "win2025-degraded-s2");

        Assert.Equal(StorageSpaceCopyFaults.CopyWithoutExtent, mirror.CopyFaults);
        Assert.Equal(StorageSpaceCopyFaults.None, parity.CopyFaults);
        Assert.Equal(StorageSpaceCopyFaults.CopyWithoutExtent, parity.OverlayCopyFaults);
    }
}