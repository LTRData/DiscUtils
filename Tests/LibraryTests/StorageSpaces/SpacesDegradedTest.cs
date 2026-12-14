using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.StorageSpaces;

namespace LibraryTests.StorageSpaces;

/// <summary>
///     Pools of the Storage Spaces dataset with members left out (a clean degraded read needs no image of its own: Windows shut the pools down
///     cleanly). The expected status comes from Windows' own extent list (<see cref="SpacesFixtureSpace.ExpectedStatus" />); content is
///     sampled against the manifest. Readable spaces must read exactly as Windows wrote them, a lost range must fail with
///     <see cref="IOException" />, and the stream must stay usable for readable ranges afterwards.
/// </summary>
public class SpacesDegradedTest
{
    public static IEnumerable<object[]> OneMemberMissing()
    {
        foreach (var fixture in new[] { "win2025-mirror2", "win2025-parity", "win2025-parity2" })
        {
            var members = fixture == "win2025-parity2" ? 7 : 4;

            for (var i = 0; i < members; i++)
            {
                yield return [fixture, new[] { i }];
            }
        }
    }

    public static IEnumerable<object[]> TwoMembersMissing()
    {
        for (var i = 0; i < 7; i++)
        {
            for (var j = i + 1; j < 7; j++)
            {
                yield return ["win2025-parity2", new[] { i, j }];
            }
        }
    }

    [SpacesTheory("win2025-mirror2", "win2025-parity", "win2025-parity2")]
    [MemberData(nameof(OneMemberMissing))]
    public void OneMemberMissing_SpacesReadWithReducedRedundancy(string fixtureName, int[] missing) => CheckReadable(fixtureName, missing);

    [SpacesTheory("win2025-parity2")]
    [MemberData(nameof(TwoMembersMissing))]
    public void TwoMembersMissing_DualParityStillReads(string fixtureName, int[] missing) => CheckReadable(fixtureName, missing);

    [SpacesFact("win2025-simple")]
    public void SimpleSpaceWithAMemberMissing_FailsOnLostRangesAndStaysUsable()
    {
        using var fixture = SpacesFixture.Open("win2025-simple", 0);
        var missing = new[] { fixture.MemberUniqueId(0) };
        var volumes = SpacesTestSupport.VolumesBySpace(fixture, SpacesTestSupport.Manager(fixture));
        var pool = StorageSpacesPool.Open(fixture.Disks);
        Assert.Equal(1, pool.MissingDriveCount);

        var failedSpaces = 0;

        foreach (var pair in volumes)
        {
            var (space, volume) = (pair.Key, pair.Value);
            var expected = space.ExpectedStatus(missing);
            Assert.Equal(expected, volume.Status);
            Assert.Equal(expected, SpacesTestSupport.Find(pool, space).Status);
            using var stream = volume.Open();

            if (expected != LogicalVolumeStatus.Failed)
            {
                SpacesTestSupport.CheckSamples(stream, space);
                continue;
            }

            failedSpaces++;
            var buffer = new byte[256 << 10];
            int lost = 0, read = 0;
            long? good = null;

            foreach (var (offset, length) in SpacesTestSupport.Samples(space, 96))
            {
                stream.Position = offset;

                try
                {
                    SpacesTestSupport.ReadExactly(stream, buffer, length);
                }
                catch (IOException)
                {
                    lost++;

                    // A read after the failure, of a range read before, still works.
                    if (good is { } at)
                    {
                        stream.Position = at;
                        SpacesTestSupport.ReadExactly(stream, buffer, PositionCoded.UnitSize);
                        Assert.Null(space.FirstMismatch(buffer.AsSpan(0, PositionCoded.UnitSize), at));
                    }

                    continue;
                }

                read++;
                good ??= offset;
                var mismatch = space.FirstMismatch(buffer.AsSpan(0, length), offset);
                Assert.True(mismatch is null, mismatch);
            }

            Assert.True(lost > 0, $"{space.Name}: no sampled range failed although the space is Failed.");
            Assert.True(read > 0, $"{space.Name}: no sampled range was readable.");

            // The last sample may have been a lost one: the stream still reads a readable range after it.
            var readable = good ?? throw new InvalidOperationException("A readable sample was counted but not kept.");
            stream.Position = readable;
            SpacesTestSupport.ReadExactly(stream, buffer, PositionCoded.UnitSize);
            Assert.Null(space.FirstMismatch(buffer.AsSpan(0, PositionCoded.UnitSize), readable));
        }

        Assert.True(failedSpaces > 0, "No space of win2025-simple has data on d0.");
    }

    [SpacesFact("win2025-degraded")]
    public void PoolThatLostAMemberWhileOnline_ReportsReducedRedundancy()
    {
        // All four images are given, d1 included: Windows replaced its drive while the pool was online, so it is not a current member.
        using var fixture = SpacesFixture.Open("win2025-degraded");
        var pool = StorageSpacesPool.Open(fixture.Disks);

        foreach (var space in fixture.Spaces)
        {
            Assert.Equal(1, space.HealthStatus);
            Assert.Equal(LogicalVolumeStatus.FailedRedundancy, SpacesTestSupport.Find(pool, space).Status);
            using var disk = SpacesTestSupport.Find(pool, space).OpenDisk();
            SpacesTestSupport.CheckSamples(disk.Content, space);
        }
    }

    [SpacesFact("win2025-mirror2")]
    public void HealthyPool_ReportsHealthy()
    {
        using var fixture = SpacesFixture.Open("win2025-mirror2");
        var pool = StorageSpacesPool.Open(fixture.Disks);
        Assert.True(pool.IsQuorate);
        Assert.All(pool.Spaces, s => Assert.Equal(LogicalVolumeStatus.Healthy, s.Status));
    }

    private static void CheckReadable(string fixtureName, int[] missing)
    {
        using var fixture = SpacesFixture.Open(fixtureName, missing);
        var missingIds = missing.Select(fixture.MemberUniqueId).ToList();
        var volumes = SpacesTestSupport.VolumesBySpace(fixture, SpacesTestSupport.Manager(fixture));
        var pool = StorageSpacesPool.Open(fixture.Disks);
        Assert.Equal(missing.Length, pool.MissingDriveCount);

        foreach (var pair in volumes)
        {
            var (space, volume) = (pair.Key, pair.Value);
            var expected = space.ExpectedStatus(missingIds);
            Assert.NotEqual(LogicalVolumeStatus.Failed, expected);
            Assert.Equal(expected, volume.Status);
            Assert.Equal(expected, SpacesTestSupport.Find(pool, space).Status);
            using var stream = volume.Open();
            SpacesTestSupport.CheckSamples(stream, space, missing.Length == 1 ? 96 : 24);
        }
    }
}