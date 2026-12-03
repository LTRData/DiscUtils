using System.Linq;
using DiscUtils.ReFs.Entries;
using LibraryTests.Dataset;
using static LibraryTests.ReFs.ReFsFixtureTest;

namespace LibraryTests.ReFs;

/// <summary>
///     Extended attributes on the EA fixture of the ReFS dataset beyond the per-file comparison of <see cref="ReFsFeatureFixtureTest.ReadsExtendedAttributes" />
///     (ported from the standalone reader's <c>ExtendedAttributeTests</c>): fragmented lists, NEED_EA, and the size limits Windows enforced,
///     recorded in <c>fixture4k-ea.ea-rejected.json</c> (path to the status Windows refused it with).
/// </summary>
public class ReFsExtendedAttributeFixtureTest
{
    [FixtureFact("fixture4k-ea")]
    public void LargeListIsReassembledFromFragmentsAndNeedEaIsExposed()
    {
        using var lab = ReFsLabVolume.Open("fixture4k-ea");

        var big = lab.GetExtendedAttributes(@"ea\big.bin");
        Assert.Equal(new[] { "BIG1", "BIG2" }, big.Select(e => e.Name));
        Assert.Equal(new[] { 10000, 30000 }, big.Select(e => e.Value.Length));

        Assert.True(Assert.Single(lab.GetExtendedAttributes(@"ea\need.txt")).IsNeedEa);
        Assert.Empty(lab.GetExtendedAttributes(@"ea\plain.txt"));
        Assert.Single(lab.GetExtendedAttributes(@"ea\folder"));
    }

    [FixtureFact("fixture4k-ea")]
    public void SizeLimitCasesMatchWhatWindowsAccepted()
    {
        var rejected = DatasetManifest.Load(FixturePath("fixture4k-ea.ea-rejected.json")).ToDictionary(p => p.Key, p => p.Value as string);
        using var lab = ReFsLabVolume.Open("fixture4k-ea");

        // Packed size 65,531 is the largest Windows allows; 65,532 must have been refused with STATUS_EA_TOO_LARGE (0xC0000050) and must
        // have left no EAs behind. 'limit_many' is 5,957 tiny entries (about 95 KB stored).
        Assert.Equal("0xC0000050", rejected.TryGetValue(@"ea\limit_over.bin", out var status) ? status : null);
        Assert.Empty(lab.GetExtendedAttributes(@"ea\limit_over.bin"));

        if (!rejected.ContainsKey(@"ea\limit_exact.bin"))
        {
            var exact = Assert.Single(lab.GetExtendedAttributes(@"ea\limit_exact.bin"));
            Assert.Equal(65520, exact.Value.Length);
            Assert.Equal(ReFsExtendedAttributeEntry.MaximumListLength, exact.Name.Length + exact.Value.Length + 5);
        }

        if (!rejected.ContainsKey(@"ea\limit_many.bin"))
        {
            Assert.Equal(5957, lab.GetExtendedAttributes(@"ea\limit_many.bin").Count);
        }
    }

    [FixtureFact("fixture4k-none")]
    public void OtherFixturesWithoutEasReturnEmptyLists()
    {
        using var lab = ReFsLabVolume.Open("fixture4k-none");
        Assert.Empty(lab.GetExtendedAttributes(@"testdata\links\target.txt"));
        Assert.Empty(lab.GetExtendedAttributes(string.Empty));
    }
}