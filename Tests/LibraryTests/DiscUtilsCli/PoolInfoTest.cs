#if NET48 || NET10_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using DiscUtils.StorageSpaces;
using DiscUtilsCli;
using LibraryTests.Dataset;
using LibraryTests.StorageSpaces;
using Spectre.Console;

namespace LibraryTests.DiscUtilsCli;

/// <summary>
///     <c>info</c> on Storage Spaces sets: the pool rows, the space of each volume and the volume numbers, plain and as tables, checked against
///     the fixture's manifest. The prompts of the interactive mode are not driven here.
/// </summary>
public class PoolInfoTest
{
    [SpacesFact("win2025-thin")]
    public void Info_Plain_ShowsPoolSpacesAndVolumeNumbers()
    {
        using var fixture = SpacesFixture.Open("win2025-thin");
        var members = SpacesDataset.Spaces.Members("win2025-thin");
        var (exit, output) = Info(members, false);

        Assert.Equal(CliRunner.Ok, exit);
        var lines = output.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        Assert.Contains($"Pool         : win2025-thin ({fixture.PoolId})", lines);
        Assert.Contains($"Drives       : {fixture.MemberCount} recorded, {fixture.MemberCount} present, 0 missing", lines);
        Assert.Contains(lines, l => l.StartsWith("Quorum       : yes (", StringComparison.Ordinal));

        // Ordinary partitions first (one reserved partition per member, the pool partitions are not numbered), then one volume per space.
        var number = fixture.MemberCount;

        foreach (var space in fixture.Spaces.OrderBy(s => s.SpaceIndex))
        {
            var label = $"space '{space.Name}' of pool 'win2025-thin'";
            var volumeLine = Assert.Single(lines, l => l.EndsWith(label, StringComparison.Ordinal));
            Assert.StartsWith($"  {number,-4} ", volumeLine);
            Assert.Contains($"size {space.Size,14}", volumeLine);
            var spaceLine = Assert.Single(lines, l => l.StartsWith($"Space        : {space.Name} ", StringComparison.Ordinal));
            Assert.StartsWith($"Space        : {space.Name} ({space.VirtualDiskId}): {space.Resiliency}, ", spaceLine);
            Assert.EndsWith($"({space.Size.ToString(CultureInfo.InvariantCulture)}), healthy, volume {number}", spaceLine);
            number++;
        }

        // Plain info has no detail rows.
        Assert.DoesNotContain(lines, l => l.StartsWith("Drive        :", StringComparison.Ordinal));
    }

    [SpacesFact("win2025-thin")]
    public void Info_Detail_ShowsDrivesAndLayoutFromTheManifest()
    {
        using var fixture = SpacesFixture.Open("win2025-thin");
        var (exit, output) = Info(SpacesDataset.Spaces.Members("win2025-thin"), true);

        Assert.Equal(CliRunner.Ok, exit);
        var lines = output.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        Assert.Contains("Sector size  : 512 logical, 4096 physical", lines);
        Assert.Equal(fixture.MemberCount, lines.Count(l => l.StartsWith("Drive        :", StringComparison.Ordinal) && l.Contains(", metadata copy, ")));

        foreach (var space in fixture.Spaces)
        {
            var index = lines.FindIndex(l => l.StartsWith($"Space        : {space.Name} ", StringComparison.Ordinal));
            var layout = lines[index + 1];
            Assert.StartsWith($"             : {space.NumberOfColumns} column", layout);
            Assert.Contains(space.ProvisioningType == 1 ? ", thin, " : ", fixed, ", layout);
            Assert.Contains($"allocated {Details.SizeWithBytes(space.AllocatedSize)}", layout);
        }
    }

    [SpacesFact("win2025-mirror2")]
    public void Info_MemberLeftOut_ShowsItMissingAndTheSpaceDegraded()
    {
        var members = SpacesDataset.Spaces.Members("win2025-mirror2");
        var (exit, output) = Info(members.Skip(1).ToList(), true);

        Assert.Equal(CliRunner.Ok, exit);
        var lines = output.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        Assert.Contains($"Drives       : {members.Count} recorded, {members.Count - 1} present, 1 missing", lines);
        Assert.Single(lines, l => l.StartsWith("Drive        :", StringComparison.Ordinal) && l.Contains(": missing, "));
        Assert.Contains(lines, l => l.StartsWith("Space        : win2025-mirror2-s1 ", StringComparison.Ordinal) && l.Contains(", redundancy failed (drive missing), volume "));
    }

    [SpacesFact("win2025-thin")]
    public void Info_Table_AddsSpaceColumnAndPoolTable()
    {
        using var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(writer)
        });

        console.Profile.Width = 400;
        SpacesTestSupport.Register();
        var members = SpacesDataset.Spaces.Members("win2025-thin");
        using var binary = new MemoryStream();
        var exit = CliRunner.Run(Args(members, false), writer, writer, binary, console);

        Assert.Equal(CliRunner.Ok, exit);
        var text = writer.ToString();
        Assert.Matches(@"Identity\W+Space\W", text);
        Assert.Contains("space 'win2025-thin-s1' of pool 'win2025-thin'", text);
        Assert.Contains("Storage Spaces pool win2025-thin", text);
    }

    [SpacesFact("win2025-degraded")]
    public void Info_DegradedPool_SaysWhyTheSpacesLostRedundancy()
    {
        var (exit, output) = Info(SpacesDataset.Spaces.Members("win2025-degraded"), false);

        Assert.Equal(CliRunner.Ok, exit);
        var spaces = output.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.StartsWith("Space        : ", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, spaces.Count);
        // The copies on the member Windows lost have no extent under the space's copy numbers (SpacesCopyFaultsTest); the stale image of that
        // member is still given. The parity space's own columns are whole; its write-back cache has the gap.
        Assert.Matches(@"win2025-degraded-s1 .*, redundancy failed \(copies without an extent\), volume \d+$", spaces[0]);
        Assert.Matches(@"win2025-degraded-s2 .*, redundancy failed \(journal or cache: copies without an extent\), volume \d+$", spaces[1]);
    }

    [SpacesFact("win2025-parity")]
    public void PoolRows_PoolThatDoesNotOpen_ShowsItsMembersAndError()
    {
        using var fixture = SpacesFixture.Open("win2025-parity");

        // Every copy of the pool store damaged in memory (SpacesDamagedMemberTest): the drive headers still name the pool, which does not open.
        var disks = SpacesDamagedMemberTest.Damaged(fixture, _ => [(0x1000L, 64 << 10)]);

        try
        {
            var found = Assert.Single(StorageSpacesPool.Discover(disks));
            Assert.False(found.TryGetPool(out _));
            using var set = DiskSet.Open([]);
            var rows = PoolDetails.Rows(set, found, [], true);

            Assert.Equal(("Pool", $"{fixture.PoolId} (not opened)"), rows[0]);
            Assert.Equal(("Members", "disks " + string.Join(", ", Enumerable.Range(0, fixture.MemberCount))), rows[1]);
            Assert.Equal("Error", rows[2].Label);
            Assert.Equal(found.Error!.Message, rows[2].Value);
        }
        finally
        {
            SpacesDamagedMemberTest.Dispose(disks);
        }
    }

    [Fact]
    public void WholeDisk_SingleDiskWithoutPartitionTable_IsOneChoice()
    {
        SpacesTestSupport.Register();
        var path = Path.Combine(Path.GetTempPath(), "discutils-blank-" + Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllBytes(path, new byte[1 << 20]);

        try
        {
            using var set = DiskSet.Open([path]);
            // The volume manager gives the unpartitioned disk as volume 0, typed as the whole disk.
            var volume = Assert.Single(set.ListVolumes());
            Assert.Equal(0, volume.Index);
            Assert.StartsWith("whole disk (no partition table)", volume.Type);
            Assert.Null(volume.Space);
            Assert.Empty(set.Pools);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Browse_WithoutTerminal_IsRefused()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var binary = new MemoryStream();

        Assert.Equal(CliRunner.Usage, CliRunner.Run(["browse", "image.vhdx", "--disk", "other.vhdx"], output, error, binary));
        Assert.Contains("browse needs an interactive console", error.ToString());
        Assert.Equal(CliRunner.Usage, CliRunner.Run(["browse", "pool.d*.vhdx"], output, error, binary));
    }

    [Fact]
    public void NumberedDisks_OffersSiblingsInNumberOrder()
    {
        var directory = Path.Combine(Path.GetTempPath(), "discutils-numbered-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            foreach (var name in new[] { "pool.d0.vhdx", "pool.d1.vhdx", "pool.d10.vhdx", "pool.d2.vhdx", "pool.d1.raw", "poolx.d3.vhdx", "pool.dx.vhdx", "other.vhdx" })
            {
                File.WriteAllBytes(Path.Combine(directory, name), []);
            }

            var first = Path.Combine(directory, "pool.d0.vhdx");
            Assert.Equal(new[] { "pool.d1.vhdx", "pool.d2.vhdx", "pool.d10.vhdx" }, NumberedDisks.Siblings(first, [first]).Select(Path.GetFileName));
            Assert.Equal(new[] { "pool.d2.vhdx", "pool.d10.vhdx" },
                NumberedDisks.Siblings(first, [first, Path.Combine(directory, "pool.d1.vhdx")]).Select(Path.GetFileName));

            Assert.Empty(NumberedDisks.Siblings(Path.Combine(directory, "other.vhdx"), []));
            Assert.Empty(NumberedDisks.Siblings(@"\\.\PhysicalDrive1", []));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    ///     What <c>info</c> and the interactive volume list read of a set (its volumes, its pools, the space of each volume, the pool rows), and an
    ///     image opened over the same set afterwards, open the pools once.
    /// </summary>
    [SpacesFact("win2028pre-ntfs")]
    public void DiskSet_OpensItsPoolsOnce()
    {
        SpacesTestSupport.Register();
        // Disposed by the image below; disposing it again (when an assertion fails first) does nothing more.
        using var set = DiskSet.Open(SpacesDataset.Spaces.Members("win2028pre-ntfs"));
        var scope = set.PoolSharing;
        Assert.NotNull(scope);

        // The volume manager's scan opens the pools, through the set's scope; listing and the pool rows reuse them.
        Assert.NotEmpty(set.LogicalVolumes);
        Assert.Equal(1, scope.DiscoveryCount);
        var volumes = set.ListVolumes();
        Assert.Contains(volumes, v => v.FileSystem == "NTFS");
        var found = Assert.Single(set.Pools);
        Assert.True(found.TryGetPool(out _));
        Assert.NotEmpty(PoolDetails.Rows(set, found, volumes, true));
        Assert.Equal(1, scope.DiscoveryCount);

        var ntfs = volumes.First(v => v.FileSystem == "NTFS");

        using (var image = OpenedImage.OpenOwning(set, new ImageOptions(ntfs.Index)))
        {
            Assert.Equal("NTFS", image.FileSystemName);
            Assert.Equal(volumes.Count, image.ListVolumes().Count);
        }

        Assert.Equal(1, scope.DiscoveryCount);
    }

    /// <summary>
    ///     A second image on the same set (as the tree browser opens for a ReFS replay step) reads alongside the first, and disposing it leaves
    ///     the first and the set usable.
    /// </summary>
    [SpacesTheory("win2028pre-ntfs", "win2028pre-refs")]
    [InlineData("win2028pre-ntfs", "NTFS")]
    [InlineData("win2028pre-refs", "ReFS")]
    public void SecondImageOnTheSameSet_ReadsAlongsideAndLeavesTheFirstUsable(string fixtureName, string fileSystem)
    {
        SpacesTestSupport.Register();
        using var fixture = SpacesFixture.Open(fixtureName);
        var space = fixture.Spaces.First(s => s.FileSystem is not null);
        var file = space.FileSystem!.Entries.First(e => !e.Directory && e.Length > 4096);

        var set = DiskSet.Open(SpacesDataset.Spaces.Members(fixtureName));
        var index = set.ListVolumes().First(v => v.FileSystem == fileSystem).Index;
        using var first = OpenedImage.OpenOwning(set, new ImageOptions(index));
        Assert.True(ReadMatches(first, file));

        using (var second = OpenedImage.Open(first.Disks, new ImageOptions(index)))
        {
            using var a = first.FileSystem.OpenFile(file.Path, FileMode.Open, FileAccess.Read);
            using var b = second.FileSystem.OpenFile(file.Path, FileMode.Open, FileAccess.Read);
            var bufferA = new byte[4096];
            var bufferB = new byte[4096];

            // Interleaved reads at different positions of the two images.
            for (long offset = 0; offset + bufferA.Length <= file.Length; offset += (file.Length / 7 / 4096 * 4096) + 4096)
            {
                b.Position = file.Length - offset - bufferB.Length;
                a.Position = offset;
                SpacesTestSupport.ReadExactly(a, bufferA, bufferA.Length);
                SpacesTestSupport.ReadExactly(b, bufferB, bufferB.Length);
                a.Position = file.Length - offset - bufferA.Length;
                SpacesTestSupport.ReadExactly(a, bufferA, bufferA.Length);
                Assert.Equal(bufferA, bufferB);
            }
        }

        Assert.True(ReadMatches(first, file));
        Assert.Equal(1, first.Disks.PoolSharing!.DiscoveryCount);
    }

    private static bool ReadMatches(OpenedImage image, SpacesFixtureEntry file)
    {
        using var stream = image.FileSystem.OpenFile(file.Path, FileMode.Open, FileAccess.Read);
        return DatasetManifest.Sha256Matches(stream, file.Sha256);
    }

    private static string[] Args(IReadOnlyList<string> members, bool detail)
    {
        var args = new List<string> { "info", members[0] };

        foreach (var member in members.Skip(1))
        {
            args.AddRange(["--disk", member]);
        }

        if (detail)
        {
            args.Add("--detail");
        }

        return [.. args];
    }

    private static (int Exit, string Output) Info(IReadOnlyList<string> members, bool detail)
    {
        SpacesTestSupport.Register();
        using var output = new StringWriter();
        using var binary = new MemoryStream();
        var exit = CliRunner.Run(Args(members, detail), output, output, binary);
        return (exit, output.ToString());
    }
}
#endif