using System;
using System.Globalization;
using System.Linq;
using DiscUtils.ReFs;
using DiscUtils.ReFs.BTree.Editing;
using DiscUtils.ReFs.Compat;
using DiscUtils.ReFs.Entries.Enums;
using DiscUtils.ReFs.Mount.Enums;
using DiscUtils.ReFs.Replay;
using DiscUtils.ReFs.Replay.Enums;
using Xunit.Abstractions;
using static LibraryTests.ReFs.ReFsFixtureTest;

namespace LibraryTests.ReFs;

/// <summary>
///     Redo-log replay and the Dev Drive image, on the dirty fixtures of the ReFS dataset (ported from the standalone reader's
///     <c>DevDriveImageTests</c>, <c>DirtyDataReplayTests</c>, <c>DirtyExtentReplayTests</c> and <c>DirtyStructureReplayTests</c>). Each dirty
///     fixture has a side file <c>&lt;image&gt;.&lt;scenario&gt;.json</c> with the content of each changed file before and after the logged
///     changes, as Windows wrote it.
/// </summary>
public class ReFsReplayFixtureTest
{
    private readonly ITestOutputHelper _output;

    public ReFsReplayFixtureTest(ITestOutputHelper output)
    {
        _output = output;
    }

    [FixtureFact("fixture4k-devdrive")]
    public void DevDriveImageHasTheDeveloperVolumeBit()
    {
        using var lab = ReFsLabVolume.Open("fixture4k-devdrive");
        var volume = lab.Volume;
        _output.WriteLine($"checkpoint features: 0x{(uint)volume.Info.CheckpointFeatures:X} {volume.Info.CheckpointFeatures}");

        Assert.True(volume.Info.CheckpointFeatures.HasFlag(CheckpointFeatures.DeveloperVolume));
        Assert.True(volume.GetDetails().DeveloperVolume);

        // Windows did not write the clean-shutdown payload when the VHD was detached (the volume reads as "not cleanly dismounted"),
        // but everything had been checkpointed: there is nothing in the log to replay.
        Assert.False(volume.ReadRedoLog()!.HasWorkToReplay);
        Assert.True(volume.Validate().IsValid);
    }

    [FixtureFact("fixture4k-dirtydata")]
    public void ReplayReadsEachChangedFileAsTheOldDataTheNewDataOrUnwrittenZeros()
    {
        var (old, @new) = ReFsLabVolume.LoadContents("fixture4k-dirtydata.dirtydata.json");
        using var plain = ReFsLabVolume.Open("fixture4k-dirtydata");
        using var replayed = ReFsLabVolume.Open("fixture4k-dirtydata", true);
        Assert.True(plain.Volume.Info.LastShutdownWasDirty);

        foreach (var path in @new.Keys.Union(old.Keys).OrderBy(p => p, StringComparer.Ordinal))
        {
            old.TryGetValue(path, out var oldContent);
            @new.TryGetValue(path, out var newContent);
            var inPlain = plain.TryGetEntry(path, out var stored);
            var inReplay = replayed.TryGetEntry(path, out var entry);
            string verdict;

            if (!inReplay)
            {
                verdict = "absent";
            }
            else if (entry!.Replay == ReFsReplayState.Partial)
            {
                verdict = $"partial (size {entry.Length}; data refused)";
                Assert.Throws<NotSupportedException>(() => replayed.Volume.OpenRead(entry));
            }
            else
            {
                var bytes = replayed.Read(path);
                var sha = ReFsLabVolume.Sha(bytes);
                verdict = newContent is not null && sha == newContent.Sha256 ? "NEW content"
                    : oldContent is not null && sha == oldContent.Sha256 ? "OLD content"
                    : $"other content, length {bytes.Length}, zeros {bytes.Count(b => b == 0)}";

                if (newContent is not null && newContent.Length != bytes.Length)
                {
                    verdict += $" (expected length {newContent.Length})";
                }
            }

            _output.WriteLine(
                $"{path}: stored={(inPlain ? stored!.Length.ToString(CultureInfo.InvariantCulture) : "absent")} replay={verdict} replayState={(inReplay ? entry!.Replay.ToString() : "-")}");
        }

        // Fixed expectations from what the log can and cannot say:
        Assert.Equal(300000UL, plain.GetEntry(@"data\big_a.bin").Length);
        Assert.Equal(400000UL, replayed.GetEntry(@"data\big_a.bin").Length); // the append was logged
        Assert.False(replayed.TryGetEntry(@"data\del.bin", out _)); // the delete was logged
        Assert.Equal(100000UL, replayed.GetEntry(@"data\big_c.bin").Length); // the truncate was logged

        // The rename (ReparentTable) moves the record intact: new name, old data, old name gone.
        Assert.False(replayed.TryGetEntry(@"data\rn.bin", out _));
        Assert.Equal(ReFsReplayState.Replayed, replayed.GetEntry(@"data\rn2.bin").Replay);
        Assert.Equal(old[@"data\rn.bin"]!.Sha256, ReFsLabVolume.Sha(replayed.Read(@"data\rn2.bin")));

        // Unchanged data must read back exactly.
        Assert.Equal(old[@"data\same.bin"]!.Sha256, ReFsLabVolume.Sha(replayed.Read(@"data\same.bin")));
        Assert.Equal(ReFsReplayState.None, replayed.GetEntry(@"data\same.bin").Replay);

        // A truncated file's remaining bytes are the old prefix: the replayed run table must still map them to the old clusters.
        Assert.Equal(@new[@"data\big_c.bin"]!.Sha256, ReFsLabVolume.Sha(replayed.Read(@"data\big_c.bin")));

        // The appended range was allocated but never written to disk: the old bytes survive, the new tail reads as zeros.
        var a = replayed.Read(@"data\big_a.bin");
        Assert.Equal(old[@"data\big_a.bin"]!.Sha256, ReFsLabVolume.Sha(a.Take(300000).ToArray()));
        Assert.All(a.Skip(300000), b => Assert.Equal(0, b));
    }

    /// <summary>
    ///     Replay of a log with fragmented-file overwrites and appends, writes to integrity-stream files (ModifyStreamExtent with checksums) and
    ///     a directory move: the plain image, and one whose log was wrapped around by 150,000 create/delete operations first (its tail is on lap 2).
    /// </summary>
    [FixtureTheory("fixture4k-dirtyextent", "fixture4k-dirtywrap")]
    [InlineData("fixture4k-dirtyextent", 1u)]
    [InlineData("fixture4k-dirtywrap", 2u)]
    public void ReplayAppliesIntegrityStreamChecksumsAndDirectoryMoves(string image, uint lap)
    {
        var (old, @new) = ReFsLabVolume.LoadContents(image + ".dirtyextent.json");
        using var plain = ReFsLabVolume.Open(image);
        using var replayed = ReFsLabVolume.Open(image, true);
        Assert.True(plain.Volume.Info.LastShutdownWasDirty);

        // The log of the wrapped image is past its first lap: the LSNs the reader follows carry the lap in their high half.
        var scan = plain.Volume.ReadRedoLog()!;
        Assert.True(scan.StartLsn >> 32 >= lap, $"log start LSN 0x{scan.StartLsn:X} is not on lap {lap} or later");
        Assert.True(scan.HasWorkToReplay);

        // The directory move happened in the log only.
        Assert.True(plain.TryGetEntry(@"src\mvdir", out _));
        Assert.False(replayed.TryGetEntry(@"src\mvdir", out _));
        Assert.True(replayed.GetEntry(@"dst\mvdir").IsDirectory);

        foreach (var path in @new.Keys.Union(old.Keys).OrderBy(p => p, StringComparer.Ordinal))
        {
            @new.TryGetValue(path, out var newContent);

            if (newContent is null)
            {
                Assert.False(replayed.TryGetEntry(path, out _), $"{path} should be gone");
                continue;
            }

            Assert.NotEqual(ReFsReplayState.Partial, replayed.GetEntry(path).Replay);
            var bytes = replayed.Read(path); // integrity files verify their checksums on the way: replayed digests must match the data
            _output.WriteLine($"{path}: {(ReFsLabVolume.Sha(bytes) == newContent.Sha256 ? "NEW content" : $"differs, length {bytes.Length} (expected {newContent.Length})")}");
            Assert.Equal(newContent.Length, bytes.Length);
        }

        // The integrity-stream files hold the written data (the checksums the log carries are the ones the driver wrote).
        foreach (var path in new[] { @"integ\i1.bin", @"integ\i2.bin" })
        {
            Assert.True(replayed.GetEntry(path).Attributes.HasFlag(ReFsAttributes.IntegrityStream));
            Assert.Equal(@new[path]!.Sha256, ReFsLabVolume.Sha(replayed.Read(path)));
        }
    }

    [FixtureTheory("fixture4k-dirtyextent", "fixture4k-dirtywrap")]
    [InlineData("fixture4k-dirtyextent")]
    [InlineData("fixture4k-dirtywrap")]
    public void ValidateWithReplayFindsNoProblem(string image)
    {
        using var replayed = ReFsLabVolume.Open(image, true);
        var report = replayed.Volume.Validate();
        Assert.True(report.IsValid, string.Join(Environment.NewLine, report.Issues.Select(i => $"{i.Location}: {i.Message}")));
    }

    [FixtureFact("fixture4k-dirtystructure")]
    public void InsertAfterTheCreateReparentInheritsItsPathAndTargetsTheMovedTable()
    {
        using var plain = ReFsLabVolume.Open("fixture4k-dirtystructure");
        var records = plain.Volume.ReadRedoLog()!.Records.ToList();
        var reparent = records.FindIndex(row => row.Operation == RedoOperation.ReparentTable);
        Assert.True(reparent >= 0 && reparent + 1 < records.Count);

        // R3 ReparentTable has an explicit path; R4 InsertRow logs no path (count 0), which Windows answers by reusing the previous
        // record's open table: the table R3 moved.
        var r3 = records[reparent];
        var r4 = records[reparent + 1];
        Assert.False(r3.PathInherited);
        Assert.Equal(RedoFlags.None, r3.Flags);
        Assert.Equal(RedoOperation.InsertRow, r4.Operation);
        Assert.True(r4.PathInherited);
        Assert.Equal(RedoFlags.None, r4.Flags);

        // The next transaction deletes R4's row from the moved table's link-key path: the log itself puts R4's row there.
        var linkKey = r3.Values[1].ToArray();
        var moveDelete = Assert.Single(records, row => row.Operation == RedoOperation.DeleteRow && row.Path.Count == 2
                                                                                                && row.Path[1].Key.Span.SequenceEqual(linkKey));

        Assert.True(moveDelete.Values[0].Span.SequenceEqual(r4.Values[0].Span));
    }

    [FixtureFact("fixture4k-dirtystructure")]
    public void ReplayEndingAfterTheReparentAppliesTheInheritedInsertToTheMovedTable()
    {
        using var plain = ReFsLabVolume.Open("fixture4k-dirtystructure");
        var volume = plain.Volume;
        var scan = volume.ReadRedoLog()!;
        var last = scan.Transactions.ToList().FindIndex(t => t.Records.Any(row => row.Operation == RedoOperation.ReparentTable));
        Assert.True(last >= 0);
        var cut = scan with { Transactions = scan.Transactions.Take(last + 1).ToList() };

        var transaction = cut.Transactions[last].Records.ToArray();
        var reparent = Array.FindIndex(transaction, row => row.Operation == RedoOperation.ReparentTable);
        var r3 = transaction[reparent];
        var r4 = transaction[reparent + 1];
        var holder = r3.Path[0].ObjectId;
        var linkKey = r3.Values[1].ToArray();

        var overlay = RedoOverlay.Build(NullLogger.Instance, cut, volume.Objects, (objectId, key) => ReadStoredRow(volume, objectId, key));

        Assert.True(overlay.TryGetTable(holder, out var table));
        Assert.True(table!.TryGet(linkKey, out var moved));
        Assert.Null(moved!.Incomplete);
        var record = EmbeddedTableEditor.Parse(Assert.IsType<byte[]>(moved.Value));
        Assert.True(record.TryFind(r4.Values[0].ToArray(), out var inserted));
        Assert.True(inserted!.Value.AsSpan().SequenceEqual(r4.Values[1].Span));
        Assert.Same(r4, transaction[reparent + 1]); // the scan's records are not rewritten
        Assert.True(r4.PathInherited);
    }

    private static byte[]? ReadStoredRow(ReFsVolume volume, ulong objectId, byte[] key)
    {
        if (!volume.Objects.TryGetRoot(objectId, out var root))
        {
            return null;
        }

        foreach (var entry in volume.Tree.Rows(root))
        {
            if (entry.Key.SequenceEqual(key))
            {
                return entry.Value.ToArray();
            }
        }

        return null;
    }

    [FixtureFact("fixture4k-dirtystructure")]
    public void ReplayAppliesDirectoryCreationDeletionMovesAndRenames()
    {
        var (old, @new) = ReFsLabVolume.LoadContents("fixture4k-dirtystructure.dirtystructure.json");
        using var plain = ReFsLabVolume.Open("fixture4k-dirtystructure");
        using var replayed = ReFsLabVolume.Open("fixture4k-dirtystructure", true);
        Assert.True(plain.Volume.Info.LastShutdownWasDirty);

        foreach (var path in @new.Keys.Union(old.Keys).OrderBy(p => p, StringComparer.Ordinal))
        {
            old.TryGetValue(path, out var oldContent);
            @new.TryGetValue(path, out var newContent);
            var inPlain = plain.TryGetEntry(path, out var stored);
            string verdict;

            if (!replayed.TryGetEntry(path, out var entry))
            {
                verdict = "absent";
            }
            else if (entry!.Replay == ReFsReplayState.Partial)
            {
                verdict = $"partial (size {entry.Length})";
            }
            else
            {
                var bytes = replayed.Read(path);
                var sha = ReFsLabVolume.Sha(bytes);
                verdict = (newContent is not null && sha == newContent.Sha256 ? "NEW content"
                        : oldContent is not null && sha == oldContent.Sha256 ? "OLD content"
                        : $"other content, length {bytes.Length}, zeros {bytes.Count(b => b == 0)}") + $" ({entry.Replay})";
            }

            _output.WriteLine($"{path}: stored={(inPlain ? stored!.Length.ToString(CultureInfo.InvariantCulture) : "absent")} replay={verdict}");
        }

        // Structure changes.
        Assert.False(plain.TryGetEntry(@"a\newdir", out _));
        Assert.True(replayed.GetEntry(@"a\newdir").IsDirectory); // created directory
        Assert.False(replayed.TryGetEntry(@"a\empty", out _)); // deleted directory
        Assert.True(plain.TryGetEntry(@"a\empty", out _));
        Assert.True(replayed.GetEntry(@"b\dnew").IsDirectory); // renamed directory
        Assert.False(replayed.TryGetEntry(@"b\dold", out _));
        Assert.False(replayed.TryGetEntry(@"a\mv.bin", out _)); // moved file
        Assert.Equal(60000UL, replayed.GetEntry(@"b\mv.bin").Length);

        // Content that is unchanged by the log must read as the original data.
        Assert.Equal(old[@"a\same.bin"]!.Sha256, ReFsLabVolume.Sha(replayed.Read(@"a\same.bin")));
        Assert.Equal(old[@"a\mv.bin"]!.Sha256, ReFsLabVolume.Sha(replayed.Read(@"b\mv.bin")));
        Assert.Equal(old[@"b\dold\d.bin"]!.Sha256, ReFsLabVolume.Sha(replayed.Read(@"b\dnew\d.bin")));
    }
}