using System.IO;
using System.Linq;
using DiscUtils.Ntfs;
using DiscUtils.Ntfs.Journal;
using Xunit;

namespace LibraryTests.Ntfs.Journal;

/// <summary>
/// How Windows leaves the end of the log. A clean flag is believed only when the log ends with its checkpoint, so
/// that test has to hold for the volumes Windows dismounted and fail for the ones it was cut off from.
/// </summary>
public class NtfsJournalCleanFixtureTest
{
    [Theory]
    [NtfsFixtureData("w2016-kitchen", 1)]
    [NtfsFixtureData("w2019-kitchen", 1)]
    [NtfsFixtureData("w2025-kitchen", 1)]
    [NtfsFixtureData("w2025-kitchen-512", 1)]
    [NtfsFixtureData("w2025-kitchen-64k", 1)]
    [NtfsFixtureData("w2025-kitchen-largefrs", 1)]
    [NtfsFixtureData("w2025-dedup", 1)]
    [NtfsFixtureData("w2028pre-kitchen", 1)]
    [NtfsFixtureData("w2016-dirtydata", 0)]
    [NtfsFixtureData("w2025-dirtydata", 0)]
    [NtfsFixtureData("w2025-dirtymeta", 0)]
    [NtfsFixtureData("w2025-dirtynames", 0)]
    public void OnlyADismountedVolumeEndsItsLogWithTheCheckpoint(string fixture, int endsWithCheckpoint)
    {
        var dismounted = endsWithCheckpoint != 0;
        var path = NtfsDatasetTest.Fixtures.Path(fixture + ".vhdx");
        using var disk = new DiscUtils.Vhdx.Disk(path, FileAccess.Read);
        using var volume = disk.Partitions!.Partitions.Single(p =>
        {
            using var candidate = p.Open();
            return NtfsFileSystem.Detect(candidate);
        }).Open();

        var layout = JournalVolumeLayout.Read(volume);
        var log = LfsLog.Open(LogFileStorage.Open(volume, layout), out var kind);
        Assert.Equal(LfsLog.Kind.Log, kind);
        Assert.NotNull(log.NtfsClient);
        Assert.Equal(dismounted, log.EndsWithCheckpoint());

        // These Windows versions do not set the clean flag on dismount, so the flag never decides it for them.
        Assert.False(log.Restart.IsClean, fixture);
        var info = NtfsJournal.Analyze(volume);
        if (dismounted)
        {
            Assert.True(info.Status == NtfsJournalStatus.NothingToReplay, $"{fixture}: {info.Status}, {info.Detail}");
        }
        else
        {
            Assert.NotEqual(NtfsJournalStatus.Clean, info.Status);
        }
    }
}
