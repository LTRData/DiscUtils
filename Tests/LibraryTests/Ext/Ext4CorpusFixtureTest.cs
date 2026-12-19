using System.Collections.Generic;
using DiscUtils;
using DiscUtils.Ext;
using LibraryTests.Corpus;

namespace LibraryTests.Ext;

/// <summary>Ext4 fixtures of the conformance corpus, checked against their views (see <see cref="CorpusFixture" />).</summary>
public class Ext4CorpusFixtureTest
{
    /// <summary>A test of the ext4 corpus: skipped when <c>DISCUTILS_CORPUS_EXT4</c> is not set.</summary>
    public sealed class CorpusFactAttribute : FactAttribute
    {
        public CorpusFactAttribute() => Skip = CorpusFixture.SkipReason("ext4");
    }

    /// <summary>A theory over the ext4 corpus: skipped when <c>DISCUTILS_CORPUS_EXT4</c> is not set.</summary>
    public sealed class CorpusTheoryAttribute : TheoryAttribute
    {
        public CorpusTheoryAttribute() => Skip = CorpusFixture.SkipReason("ext4");
    }

    public static IEnumerable<object[]> Fixtures => CorpusFixture.Fixtures("ext4");

    [CorpusFact]
    public void DefaultFixtureMatchesItsView() => FixtureMatchesItsView("ext4-4k-default");

    [CorpusTheory]
    [MemberData(nameof(Fixtures))]
    public void FixtureMatchesItsView(string fixture) =>
        CorpusFixture.AssertMatchesView("ext4", fixture, s => new ExtFileSystem(s, new FileSystemParameters()));
}
