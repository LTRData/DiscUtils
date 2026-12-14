using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DiscUtils;
using LibraryTests.Dataset;

namespace LibraryTests.StorageSpaces;

/// <summary>
///     A fixture of the Storage Spaces dataset opened read-only: its member disks (all, or all but the indexes left out) and what its manifest
///     says about each space. Dispose it to close the disks.
/// </summary>
internal sealed class SpacesFixture : IDisposable
{
    private readonly List<DatasetImage> _images;

    private SpacesFixture(string name, Dictionary<string, object?> manifest, List<DatasetImage> images, int memberCount)
    {
        Name = name;
        Manifest = manifest;
        _images = images;
        MemberCount = memberCount;
        var seed = (uint)DatasetManifest.Num((Dictionary<string, object?>)manifest["content"]!, "seed");
        var writesAfter = DatasetManifest.Entries(manifest, "writesAfter");
        Spaces = DatasetManifest.Entries(manifest, "virtualDisks").Select(v => new SpacesFixtureSpace(v, seed, writesAfter)).ToList();
        PoolId = new Guid(DatasetManifest.Str((Dictionary<string, object?>)manifest["pool"]!, "UniqueId")!);
    }

    public string Name { get; }

    public Dictionary<string, object?> Manifest { get; }

    /// <summary>The number of members the fixture has (opened or not).</summary>
    public int MemberCount { get; }

    /// <summary>The opened member disks, in index order.</summary>
    public IReadOnlyList<VirtualDisk> Disks => _images.Select(i => i.Disk).ToList();

    /// <summary>The pool's id, from the manifest (<c>pool.UniqueId</c>).</summary>
    public Guid PoolId { get; }

    /// <summary>The spaces (<c>virtualDisks</c>) as Windows listed them.</summary>
    public IReadOnlyList<SpacesFixtureSpace> Spaces { get; }

    public void Dispose()
    {
        foreach (var image in _images)
        {
            image.Dispose();
        }
    }

    public SpacesFixtureSpace Space(string friendlyName) => Spaces.Single(s => s.Name == friendlyName);

    /// <summary>The <c>UniqueId</c> Windows gave the physical disk of member <paramref name="index" /> (<c>physicalDisks[].memberFile</c>).</summary>
    public string MemberUniqueId(int index)
    {
        var file = $"{Name}.d{index}.";
        var disk = DatasetManifest.Entries(Manifest, "physicalDisks")
                                  .Single(d => DatasetManifest.Str(d, "memberFile")?.StartsWith(file, StringComparison.OrdinalIgnoreCase) == true);

        return DatasetManifest.Str(disk, "UniqueId")!;
    }

    /// <summary>Opens <paramref name="name" /> read-only, leaving out the members at <paramref name="without" />.</summary>
    public static SpacesFixture Open(string name, params int[] without)
    {
        var dataset = SpacesDataset.Spaces;
        var manifest = DatasetManifest.ForImage(dataset, name);
        var members = dataset.Members(name);
        Assert.True(members.Count > 0, $"{name}: no members listed.");
        var images = new List<DatasetImage>();

        try
        {
            for (var i = 0; i < members.Count; i++)
            {
                if (Array.IndexOf(without, i) < 0)
                {
                    images.Add(DatasetImage.Open(members[i]));
                }
            }

            return new SpacesFixture(name, manifest, images, members.Count);
        }
        catch
        {
            foreach (var image in images)
            {
                image.Dispose();
            }

            throw;
        }
    }
}

/// <summary>A space (<c>virtualDisks[]</c> entry) of a fixture manifest and the content Windows left in it.</summary>
internal sealed class SpacesFixtureSpace
{
    private readonly List<(long Offset, long Length)>? _contentRanges;
    private readonly List<(long Offset, long Length, uint Seed)> _rewritten;

    public SpacesFixtureSpace(Dictionary<string, object?> entry, uint fixtureSeed, List<Dictionary<string, object?>> writesAfter)
    {
        Entry = entry;
        Name = DatasetManifest.Str(entry, "FriendlyName")!;
        Size = DatasetManifest.Num(entry, "Size");
        SpaceIndex = (uint)DatasetManifest.Num(entry, "spaceIndex");
        ContentSeed = entry.ContainsKey("contentSeed") ? (uint)DatasetManifest.Num(entry, "contentSeed") : fixtureSeed;
        HealthStatus = (int)DatasetManifest.Num(entry, "HealthStatus");
        Resiliency = DatasetManifest.Str(entry, "ResiliencySettingName") ?? string.Empty;
        NumberOfColumns = DatasetManifest.Num(entry, "NumberOfColumns");
        PhysicalDiskRedundancy = DatasetManifest.Num(entry, "PhysicalDiskRedundancy");
        ProvisioningType = DatasetManifest.Num(entry, "ProvisioningType");
        AllocatedSize = DatasetManifest.Num(entry, "AllocatedSize");
        AllocationUnitSize = DatasetManifest.Num(entry, "AllocationUnitSize");
        _contentRanges = entry.ContainsKey("contentRanges")
            ? DatasetManifest.Entries(entry, "contentRanges").Select(r => (DatasetManifest.Num(r, "offset"), DatasetManifest.Num(r, "length"))).ToList()
            : null;

        _rewritten = writesAfter.Where(w => (uint)DatasetManifest.Num(w, "spaceIndex") == SpaceIndex)
                                .Select(w => (DatasetManifest.Num(w, "offset"), DatasetManifest.Num(w, "length"), (uint)DatasetManifest.Num(w, "seed")))
                                .ToList();

        FileSystem = entry.TryGetValue("fileSystem", out var fileSystem) && fileSystem is Dictionary<string, object?> fs
            ? new SpacesFixtureFileSystem(fs)
            : null;

        // MSFT_VirtualDisk.UniqueId is the space's VirtualDiskId as the 16 bytes of System.Guid's layout, in hex, on every release.
        var uniqueId = DatasetManifest.Str(entry, "UniqueId")!;
        Assert.True(uniqueId.Length == 32, $"{Name}: UniqueId '{uniqueId}' is not 16 bytes of hex.");
        var bytes = new byte[16];

        for (var i = 0; i < 16; i++)
        {
            bytes[i] = byte.Parse(uniqueId.Substring(2 * i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }

        VirtualDiskId = new Guid(bytes);
    }

    public Dictionary<string, object?> Entry { get; }

    public string Name { get; }

    public long Size { get; }

    public uint SpaceIndex { get; }

    public uint ContentSeed { get; }

    /// <summary>MSFT_VirtualDisk.HealthStatus: 0 healthy, 1 warning, 2 unhealthy.</summary>
    public int HealthStatus { get; }

    public string Resiliency { get; }

    public long NumberOfColumns { get; }

    public long PhysicalDiskRedundancy { get; }

    /// <summary>MSFT_VirtualDisk.ProvisioningType: 1 thin, 2 fixed.</summary>
    public long ProvisioningType { get; }

    public long AllocatedSize { get; }

    public long AllocationUnitSize { get; }

    public Guid VirtualDiskId { get; }

    /// <summary>
    ///     The partition table and file system Windows made in the space (<c>fileSystem</c>, the <c>ntfs</c> and <c>refs</c> fixtures), or null for a
    ///     space filled with position-coded content. A space with a file system holds no position-coded content.
    /// </summary>
    public SpacesFixtureFileSystem? FileSystem { get; }

    /// <summary>The ranges Windows wrote (the whole space unless the manifest lists <c>contentRanges</c>), ascending.</summary>
    public IReadOnlyList<(long Offset, long Length)> WrittenRanges =>
        (_contentRanges ?? [(0L, Size)]).Concat(_rewritten.Select(r => (r.Offset, r.Length))).OrderBy(r => r.Item1).ToList();

    /// <summary>
    ///     The physical extents Windows listed for the space (<c>extents</c>: virtual offset, column, copy, physical disk), empty on releases
    ///     without the extent API (Windows 8.1, Server 2012 and 2012 R2). They include the extents of the space's child spaces.
    /// </summary>
    public IReadOnlyList<(long VirtualOffset, long Size, long Column, long Copy, string Disk)> Extents =>
        DatasetManifest.Entries(Entry, "extents")
                       .Select(e => (DatasetManifest.Num(e, "VirtualDiskOffset"), DatasetManifest.Num(e, "Size"), DatasetManifest.Num(e, "ColumnNumber"),
                           DatasetManifest.Num(e, "CopyNumber"), DatasetManifest.Str(e, "PhysicalDiskUniqueId")!))
                       .ToList();

    /// <summary>
    ///     What the unit at <paramref name="offset" /> holds once Windows has replayed the pool: a position-coded unit of the returned seed, or
    ///     zeros (null) where the space was never written.
    /// </summary>
    public uint? ExpectedSeed(long offset)
    {
        RequirePositionCoded();

        foreach (var (start, length, seed) in _rewritten)
        {
            if (offset >= start && offset - start < length)
            {
                return seed;
            }
        }

        if (_contentRanges is null)
        {
            return ContentSeed;
        }

        foreach (var (start, length) in _contentRanges)
        {
            if (offset >= start && offset - start < length)
            {
                return ContentSeed;
            }
        }

        return null;
    }

    /// <summary>
    ///     Checks content read at <paramref name="offset" /> (a multiple of <see cref="PositionCoded.UnitSize" />) unit by unit against
    ///     <see cref="ExpectedSeed" />; returns a description of the first unit that differs, or null.
    /// </summary>
    public string? FirstMismatch(ReadOnlySpan<byte> buffer, long offset)
    {
        for (var at = 0; at + PositionCoded.UnitSize <= buffer.Length; at += PositionCoded.UnitSize)
        {
            var unitOffset = offset + at;
            var unit = buffer.Slice(at, PositionCoded.UnitSize);
            var expected = ExpectedSeed(unitOffset);

            if (expected is { } seed)
            {
                if (!PositionCoded.Matches(unit, seed, SpaceIndex, (ulong)unitOffset))
                {
                    return $"{Name} at 0x{unitOffset:X}: expected seed {seed}, read {PositionCoded.Describe(unit)}";
                }
            }
            else if (!IsZero(unit))
            {
                return $"{Name} at 0x{unitOffset:X}: expected zeros, read {PositionCoded.Describe(unit)}";
            }
        }

        return null;
    }

    /// <summary>
    ///     The status the space should have with the physical disks <paramref name="missing" /> absent, from Windows' extent list alone:
    ///     <c>Healthy</c> when none of its extents is on them; otherwise, per slab (extents of one virtual offset), a column is lost when every
    ///     copy of it is missing, and the space is <c>Failed</c> when a slab lost more columns than its redundancy covers (none for simple
    ///     and mirror, <c>PhysicalDiskRedundancy</c> for parity), else <c>FailedRedundancy</c>.
    /// </summary>
    public LogicalVolumeStatus ExpectedStatus(ICollection<string> missing)
    {
        var extents = Extents;
        Assert.True(extents.Count > 0, $"{Name}: the manifest lists no extents.");

        if (!extents.Any(e => missing.Contains(e.Disk)))
        {
            return LogicalVolumeStatus.Healthy;
        }

        // Slabs of the space itself: the extents Windows attributes to its own id (a child's extents count only as "a copy is missing").
        var uniqueId = DatasetManifest.Str(Entry, "UniqueId");
        var own = DatasetManifest.Entries(Entry, "extents")
                                 .Where(e => DatasetManifest.Str(e, "VirtualDiskUniqueId") == uniqueId)
                                 .Select(e => (VirtualOffset: DatasetManifest.Num(e, "VirtualDiskOffset"), Column: DatasetManifest.Num(e, "ColumnNumber"),
                                     Disk: DatasetManifest.Str(e, "PhysicalDiskUniqueId")!));

        var tolerated = Resiliency == "Parity" ? PhysicalDiskRedundancy : 0;

        foreach (var slab in own.GroupBy(e => e.VirtualOffset))
        {
            var lost = slab.GroupBy(e => e.Column).Count(column => column.All(copy => missing.Contains(copy.Disk)));

            if (lost > tolerated)
            {
                return LogicalVolumeStatus.Failed;
            }
        }

        return LogicalVolumeStatus.FailedRedundancy;
    }

    public override string ToString() => Name;

    /// <summary>The space's position-coded content is not described: it holds a file system (<see cref="FileSystem" />).</summary>
    private void RequirePositionCoded() => Assert.True(FileSystem is null, $"{Name} holds a {FileSystem?.Name} volume, not position-coded content.");

    private static bool IsZero(ReadOnlySpan<byte> unit)
    {
        foreach (var b in unit)
        {
            if (b != 0)
            {
                return false;
            }
        }

        return true;
    }
}