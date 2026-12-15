using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.StorageSpaces;

namespace LibraryTests.StorageSpaces;

/// <summary>The checks of the Storage Spaces tests that read the dataset's fixtures.</summary>
internal static partial class SpacesTestSupport
{
    /// <summary>A volume manager holding every opened member of <paramref name="fixture" />.</summary>
    public static VolumeManager Manager(SpacesFixture fixture)
    {
        Register();
        var manager = new VolumeManager();

        foreach (var disk in fixture.Disks)
        {
            manager.AddDisk(disk);
        }

        return manager;
    }

    /// <summary>
    ///     The logical volume of each position-coded space of <paramref name="fixture" /> (one without a partition table, which maps whole), found by
    ///     its documented identity; fails when one is missing. A space holding a file system maps per partition and is checked by
    ///     <see cref="SpacesFileSystemTest.CheckFileSystemSpaces" />.
    /// </summary>
    public static Dictionary<SpacesFixtureSpace, LogicalVolumeInfo> VolumesBySpace(SpacesFixture fixture, VolumeManager manager)
    {
        var volumes = manager.GetLogicalVolumes();
        var result = new Dictionary<SpacesFixtureSpace, LogicalVolumeInfo>();

        foreach (var space in fixture.Spaces.Where(s => s.FileSystem is null))
        {
            var identity = VolumeIdentity(ExpectedIdentity(fixture.PoolId, space.VirtualDiskId, 0));
            var matches = volumes.Where(v => string.Equals(v.Identity, identity, StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.True(matches.Count == 1, $"{fixture.Name}: {matches.Count} volumes with identity {identity} of {space.Name}; volumes: {string.Join(", ", volumes.Select(v => v.Identity))}");
            result.Add(space, matches[0]);
        }

        return result;
    }

    /// <summary>Reads all of <paramref name="space" /> through <paramref name="stream" /> in 1 MiB pieces and checks every unit.</summary>
    public static void CheckEveryUnit(Stream stream, SpacesFixtureSpace space)
    {
        Assert.Equal(space.Size, stream.Length);
        var buffer = new byte[1 << 20];
        stream.Position = 0;

        for (long offset = 0; offset < space.Size; offset += buffer.Length)
        {
            var count = (int)Math.Min(buffer.Length, space.Size - offset);
            ReadExactly(stream, buffer, count);
            var mismatch = space.FirstMismatch(buffer.AsSpan(0, count), offset);
            Assert.True(mismatch is null, mismatch);
        }

        Assert.Equal(0, stream.Read(buffer, 0, buffer.Length));
    }

    /// <summary>
    ///     Reads samples of <paramref name="space" />: its first and last 256 KiB, both edges of every written range, and
    ///     <paramref name="randomReads" /> reads of 64 KiB at offsets drawn from a fixed seed (whole units). Each read seeks first.
    /// </summary>
    public static void CheckSamples(Stream stream, SpacesFixtureSpace space, int randomReads = 48)
    {
        Assert.Equal(space.Size, stream.Length);

        foreach (var (offset, length) in Samples(space, randomReads))
        {
            var buffer = new byte[length];
            stream.Position = offset;
            ReadExactly(stream, buffer, length);
            var mismatch = space.FirstMismatch(buffer, offset);
            Assert.True(mismatch is null, mismatch);
        }
    }

    /// <summary>The sample reads of <see cref="CheckSamples" />, inside the space and unit-aligned.</summary>
    public static IEnumerable<(long Offset, int Length)> Samples(SpacesFixtureSpace space, int randomReads)
    {
        const int edge = 256 << 10;
        const int sample = 64 << 10;
        var units = space.Size / PositionCoded.UnitSize;
        var random = new Random(unchecked(((int)space.SpaceIndex * 7919) + (int)(space.Size >> 20)));
        var reads = new List<(long, int)> { (0, edge), (space.Size - edge, edge) };

        foreach (var (offset, length) in space.WrittenRanges)
        {
            reads.Add((Math.Max(0, offset - (sample / 2)), sample));
            reads.Add((Math.Max(0, offset + length - (sample / 2)), sample));
        }

        for (var i = 0; i < randomReads; i++)
        {
            reads.Add(((long)(random.NextDouble() * (units - (sample / PositionCoded.UnitSize))) * PositionCoded.UnitSize, sample));
        }

        return reads.Select(r => (Math.Min(r.Item1, space.Size - r.Item2), r.Item2));
    }

    /// <summary>The public API's space of <paramref name="space" />, by name.</summary>
    public static StorageSpace Find(StorageSpacesPool pool, SpacesFixtureSpace space) => pool.Spaces.Single(s => s.Name == space.Name);

    /// <summary>The fixtures as theory data; a placeholder when there is no dataset (the theory is skipped then).</summary>
    public static IEnumerable<object[]> FixtureData()
    {
        if (SpacesDataset.Spaces.FixtureSkipReason(null) is not null)
        {
            return [["(no dataset)"]];
        }

        return SpacesDataset.Spaces.Fixtures.Select(f => new object[] { f });
    }
}
