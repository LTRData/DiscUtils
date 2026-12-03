using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using DiscUtils.ReFs;
using DiscUtils.ReFs.Compat;
using DiscUtils.ReFs.Mount;
using DiscUtils.ReFs.Replay;
using DiscUtils.ReFs.Replay.Enums;
using DiscUtils.ReFs.SystemTables;
using DiscUtils.ReFs.SystemTables.Enums;
using Xunit.Abstractions;
using static LibraryTests.ReFs.ReFsFixtureTest;

namespace LibraryTests.ReFs;

/// <summary>
///     The redo log and the system tables (object table, upcase table, volume information, container table) on the images of the ReFS dataset,
///     including forefst's sample extracts (ported from the standalone reader's <c>RedoLogTests</c>, <c>ObjectTableTests</c>,
///     <c>UpcaseTableTests</c>, <c>VolumeInformationTests</c> and <c>ContainerBoundsTests</c>; their tests on synthetic pages and damaged copies
///     are not ported). Several tables are kept twice; Windows reads one copy and fails over to the other.
/// </summary>
public class ReFsSystemTableFixtureTest
{
    private readonly ITestOutputHelper _output;

    public ReFsSystemTableFixtureTest(ITestOutputHelper output)
    {
        _output = output;
    }

    private static string DirectoryKeyName(ReadOnlyMemory<byte> key) =>
        key.Length > 4 && key.Span[0] == 0x30 ? Encoding.Unicode.GetString(key.Span.Slice(4).ToArray()) : string.Empty;

    private static List<string> Rows(ReFsVolume volume, ulong objectId)
    {
        var rows = new List<string>();

        foreach (var row in volume.Tree.Rows(volume.Objects.GetRoot(objectId)))
        {
            rows.Add($"{ReFsLabVolume.Hex(row.Key)}:{ReFsLabVolume.Hex(row.Value)}");
        }

        return rows;
    }

    [FixtureFact("fixture4k-dirty")]
    public void DirtyImageLogContainsTheCreationsThatWereNotCheckpointed()
    {
        using var lab = ReFsLabVolume.Open("fixture4k-dirty");
        var scan = lab.Volume.ReadRedoLog()!;
        _output.WriteLine($"start 0x{scan.StartLsn:X} end 0x{scan.EndLsn:X} entries {scan.Entries} records {scan.Records.Count} transactions {scan.Transactions.Count}");

        foreach (var r in scan.Records)
        {
            var key = r.Values.Count > 0 ? DirectoryKeyName(r.Values[0]) : string.Empty;
            _output.WriteLine(
                $"  lsn 0x{r.EntryLsn:X} blk {r.Block} {r.Operation}({(uint)r.Operation}) flags {r.Flags} path [{string.Join("/", r.Path.Select(p => $"{p.Kind:X}:{p.ObjectId:X}"))}]{(r.PathInherited ? " (inherited)" : string.Empty)} values {r.Values.Count} {key}");
        }

        Assert.True(scan.HasWorkToReplay);
        var created = scan.Records.Where(r => r.Operation == RedoOperation.InsertRow && r.Values.Count > 0)
                          .Select(r => DirectoryKeyName(r.Values[0])).Where(n => n.StartsWith("u", StringComparison.Ordinal)).ToList();

        Assert.Contains("u1.bin", created);
    }

    /// <summary>Windows reads the first of the pair (0xA); on native images the two copies agree, so which one is read does not change the result.</summary>
    // win11refs2tspecials is left out here and below: its extract lacks a page these reads need (cluster 0x12008), and the raw sample is gone.
    [FixtureTheory("fixture4k-none", "fixture64k-none", "fixture4k-devdrive", "fixture4k-dirty", "win11refstestmftecmd", "wininsiderrefs8gtest2",
        "win11refs2tsnapshots")]
    [InlineData("fixture4k-none")]
    [InlineData("fixture64k-none")]
    [InlineData("fixture4k-devdrive")]
    [InlineData("fixture4k-dirty")]
    [InlineData("win11refstestmftecmd")]
    [InlineData("wininsiderrefs8gtest2")]
    [InlineData("win11refs2tsnapshots")]
    public void BothCopiesOfTheLogInformationHoldTheSameRow(string image)
    {
        using var lab = ReFsLabVolume.Open(image);
        var a = Rows(lab.Volume, LogLocation.ObjectId);
        Assert.NotEmpty(a);
        Assert.Equal(a, Rows(lab.Volume, LogLocation.MirrorObjectId));
    }

    [FixtureTheory("fixture64k-none", "fixture4k-none", "fixture4k-lz4", "fixture64k-lz4", "fixture64k-zstd-1m")]
    [InlineData("fixture64k-none")]
    [InlineData("fixture4k-none")]
    [InlineData("fixture4k-lz4")]
    [InlineData("fixture64k-lz4")]
    [InlineData("fixture64k-zstd-1m")]
    public void CleanlyDismountedImagesHaveNothingToReplay(string image)
    {
        using var lab = ReFsLabVolume.Open(image);
        var scan = lab.Volume.ReadRedoLog();
        Assert.NotNull(scan);
        Assert.Equal(0, scan!.Entries);
        Assert.False(scan.HasWorkToReplay);
    }

    [FixtureTheory("fixture4k-none", "fixture64k-none", "fixture4k-devdrive")]
    [InlineData("fixture4k-none")]
    [InlineData("fixture64k-none")]
    [InlineData("fixture4k-devdrive")]
    public void KeyedLookupFindsEveryObjectTheFullTableHas(string image)
    {
        using var lab = ReFsLabVolume.Open(image);
        var volume = lab.Volume;

        var full = new ObjectTable(volume.Tree, volume.Checkpoint.Roots[Checkpoint.ObjectTableRoot]);
        var ids = full.Ids.ToArray();
        Assert.True(ids.Length > 10);

        // A second table that is never loaded completely answers every id from the tree.
        var keyed = new ObjectTable(volume.Tree, volume.Checkpoint.Roots[Checkpoint.ObjectTableRoot]);

        foreach (var id in Enumerable.Reverse(ids))
        {
            Assert.True(keyed.TryGetRoot(id, out var pointer), $"object 0x{id:X}");
            Assert.True(full.TryGetRoot(id, out var expected));
            Assert.Equal(expected, pointer);
            Assert.True(keyed.TryGetLsn(id, out var lsn));
            Assert.True(full.TryGetLsn(id, out var expectedLsn));
            Assert.Equal(expectedLsn, lsn);
        }

        Assert.False(keyed.IsFullyLoaded, "every id was found by key, the table must not have been read completely");
        Assert.False(keyed.TryGetRoot(0x7FFF_FFFF, out _));
        Assert.False(keyed.IsFullyLoaded, "an authoritative miss must not materialize the object table");
    }

    [FixtureFact("fixture4k-none")]
    public void OpeningAFileDoesNotReadTheWholeObjectTable()
    {
        using var lab = ReFsLabVolume.Open("fixture4k-none");
        using var stream = lab.OpenRead(@"testdata\links\target.txt");
        Assert.Equal(8, stream.Length);
        Assert.False(lab.Volume.Objects.IsFullyLoaded);
    }

    /// <summary>Windows opens objects 0x8 and 0x7 as one failover pair and reads 0x8; on native images the two copies are identical.</summary>
    [FixtureTheory("fixture4k-none", "fixture64k-none", "fixture4k-devdrive", "win11refstestmftecmd", "wininsiderrefs8gtest2", "win11refs2tsnapshots")]
    [InlineData("fixture4k-none")]
    [InlineData("fixture64k-none")]
    [InlineData("fixture4k-devdrive")]
    [InlineData("win11refstestmftecmd")]
    [InlineData("wininsiderrefs8gtest2")]
    [InlineData("win11refs2tsnapshots")]
    public void BothStoredCopiesOfTheUpcaseTableHoldTheSameRows(string image)
    {
        using var lab = ReFsLabVolume.Open(image);
        var a = Rows(lab.Volume, UpcaseTable.ObjectId);
        Assert.True(a.Count > 2);
        Assert.Equal(a, Rows(lab.Volume, UpcaseTable.MirrorObjectId));
    }

    [FixtureTheory("fixture4k-none", "fixture64k-none", "fixture4k-devdrive", "fixture4k-ea")]
    [InlineData("fixture4k-none")]
    [InlineData("fixture64k-none")]
    [InlineData("fixture4k-devdrive")]
    [InlineData("fixture4k-ea")]
    public void TheVolumeInformationAgreesWithTheMountedVolume(string image)
    {
        using var lab = ReFsLabVolume.Open(image);
        var volume = lab.Volume;
        var information = VolumeInformation.Load(volume.Tree, volume.Objects, NullLogger.Instance);

        Assert.Equal(volume.Info.BootSectorVersion, information.VolumeVersion);
        Assert.True(information.DriverVersion >= information.VolumeVersion);
        Assert.True(information.Created > new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.True(information.Mounted >= information.Created);
        Assert.Equal(VolumeFlags.None, information.Flags); // native 3.14 volumes
        Assert.Equal(35UL, information.VerifyBlockSector);
        Assert.Equal(1UL, information.VerifyBlockSectors);
    }

    [FixtureTheory("fixture4k-none", "fixture64k-none", "fixture4k-devdrive", "fixture4k-ea")]
    [InlineData("fixture4k-none")]
    [InlineData("fixture64k-none")]
    [InlineData("fixture4k-devdrive")]
    [InlineData("fixture4k-ea")]
    public void TheVolumeInformationMirrorIsIdentical(string image)
    {
        using var lab = ReFsLabVolume.Open(image);
        Assert.Equal(Rows(lab.Volume, VolumeInformation.ObjectId), Rows(lab.Volume, VolumeInformation.MirrorObjectId));
    }

    [FixtureFact("wininsiderrefs8gtest2")]
    public void ValidationReadsTheNative64kPhysicalAllocatorRootWithoutContainerTranslation()
    {
        using var lab = ReFsLabVolume.Open("wininsiderrefs8gtest2");
        var volume = lab.Volume;
        var root = volume.Checkpoint.Roots[Checkpoint.PhysicalAllocatorRoot];
        Assert.Equal(65536u, volume.Info.ClusterSize);
        Assert.Equal(0x803UL, root.Lcn0);
        Assert.Throws<ReFsFormatException>(() => volume.Containers.Translate(root.Lcn0));

        var report = volume.Validate(false);

        Assert.DoesNotContain(report.Issues, issue => issue.Location == "checkpoint root 12");
    }
}