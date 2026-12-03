using System;
using System.Linq;
using static LibraryTests.ReFs.ReFsFixtureTest;

namespace LibraryTests.ReFs;

/// <summary>
///     Stream snapshots (<c>refsutil streamsnapshot</c>) on forefst's sample image win11refs2tsnapshots, an extract in the ReFS dataset (ported
///     from the standalone reader's <c>StreamSnapshotTests</c>). The hashes are those of forefst's own extraction (<c>forefst export file</c> and
///     <c>forefst export snapshots</c>).
/// </summary>
public class ReFsStreamSnapshotTest
{
    private const string Image = "win11refs2tsnapshots";

    [FixtureTheory(Image)]
    // The live streams. arg.txt and the .json were written after their last snapshot; the other three are unchanged since it (an empty live run table).
    [InlineData("arg.txt", null, "50AF63BFC20FFAEFAB80E522F6071A192F990EFFFCAE9E5E3D31F4683D0C52B9")]
    [InlineData("lasttest.txt", null, "F12E572BF28AFE6BFC5E8603EF4A761F844AB81EED89E3426DE5344421033F79")]
    [InlineData("test.txt", null, "552BAB6864C7A7B69A502ED1854B9245C0E1A30F008AAA0B281DA62585FDB025")]
    [InlineData("testads.txt", null, "AFEA994EB2C510C3DEADC969EEAD9C0DC0B064F8647E7820A02DE10C538F772B")]
    [InlineData("xbpt_beta_sierra_570651.json", null, "29136C8D9D40CD0513142F08199841F7AF34678D4E64302D34B79A188551985D")]
    // The snapshots.
    [InlineData("arg.txt", "test2", "E88D9660BEB6A3325A37A49A8BA71FBBBCC72773B7F9981845443C6D6E8E3131")]
    [InlineData("lasttest.txt", "first", "E982A6D97F54D8A1BAECDA9159FBBA2DF7A63803464152B3A0C4A8FA81C64F59")]
    [InlineData("lasttest.txt", "sameaslastversion", "F12E572BF28AFE6BFC5E8603EF4A761F844AB81EED89E3426DE5344421033F79")]
    [InlineData("test.txt", "firstversion", "633F1A2050B65F4FAD72D21F36F144738E32C14B358E25078F2CC367E027BC68")]
    [InlineData("test.txt", "last", "552BAB6864C7A7B69A502ED1854B9245C0E1A30F008AAA0B281DA62585FDB025")]
    [InlineData("test.txt", "v2", "2E8C3D3F1A2463FF9D5A048256A0879DCB1B729B947E33E96F9F97C6F33EEA7F")]
    [InlineData("test.txt", "v3", "831CABD40D200069EA18AF06AF3250959AD3ADE7C05458A90F073E39599784FC")]
    [InlineData("testads.txt", "beforeads", "AFEA994EB2C510C3DEADC969EEAD9C0DC0B064F8647E7820A02DE10C538F772B")]
    [InlineData("xbpt_beta_sierra_570651.json", "copiedversion", "7546D2F7E7DE1DFF057EDE404C7A04E32FF59DB4796ECDB6618A44C57481473B")]
    [InlineData("xbpt_beta_sierra_570651.json", "versionmodified", "8BE77FD5B5849ABF88483FC3C56FBB0E908C5EE87409B94F5022B73B3ECD44D4")]
    public void LiveStreamsAndSnapshotsReadLikeForefstExtractsThem(string file, string? stream, string sha256)
    {
        using var lab = ReFsLabVolume.Open(Image);
        Assert.Equal(sha256, ReFsLabVolume.Sha(lab.Read(@"testsnapshots\" + file, stream)));
    }

    [FixtureFact(Image)]
    public void SnapshotsAreToldApartFromNamedStreams()
    {
        using var lab = ReFsLabVolume.Open(Image);
        var entry = lab.GetEntry(@"testsnapshots\testads.txt");

        var named = Assert.Single(entry.Streams, s => s.Name == "adstest");
        Assert.False(named.IsSnapshot);
        Assert.Null(named.SnapshotTime);

        var snapshot = Assert.Single(entry.Streams, s => s.Name == "beforeads");
        Assert.True(snapshot.IsSnapshot);
        Assert.Equal(12ul, snapshot.Length);
        var time = snapshot.SnapshotTime!.Value;
        Assert.Equal(new DateTimeOffset(2026, 5, 16, 17, 26, 52, TimeSpan.Zero), time.AddTicks(-(time.Ticks % TimeSpan.TicksPerSecond)));

        Assert.False(Assert.Single(entry.Streams, s => s.Name.Length == 0).IsSnapshot);
    }

    [FixtureFact(Image)]
    public void EverySnapshotOfTheImageIsListed()
    {
        using var lab = ReFsLabVolume.Open(Image);

        var snapshots = lab.Enumerate("testsnapshots").Where(e => !e.IsDirectory)
                           .SelectMany(e => e.Streams.Where(s => s.IsSnapshot).Select(s => $"{e.Name}:{s.Name}"))
                           .OrderBy(s => s, StringComparer.Ordinal)
                           .ToArray();

        Assert.Equal(
            new[]
            {
                "arg.txt:test2", "lasttest.txt:first", "lasttest.txt:sameaslastversion", "test.txt:firstversion", "test.txt:last", "test.txt:v2", "test.txt:v3",
                "testads.txt:beforeads", "xbpt_beta_sierra_570651.json:copiedversion", "xbpt_beta_sierra_570651.json:versionmodified"
            },
            snapshots);
    }
}