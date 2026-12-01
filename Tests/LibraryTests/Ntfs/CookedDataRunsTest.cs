using System.Collections.Generic;
using DiscUtils.Ntfs;

namespace LibraryTests.Ntfs;

public class CookedDataRunsTest
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void CollapseOnlyAdjacentRunsWithinTheirOwningExtent(bool sparse, bool sameExtent)
    {
        var firstRun = new DataRun(sparse ? 0 : 100, 2, sparse);
        var secondRun = new DataRun(sparse ? 0 : sameExtent ? 2 : 102, 3, sparse);
        var first = new NonResidentAttributeRecord(AttributeType.Data, null, 0, AttributeFlags.Sparse,
            0, new List<DataRun> { firstRun });
        var second = new NonResidentAttributeRecord(AttributeType.Data, null, 1, AttributeFlags.Sparse,
            2, new List<DataRun> { secondRun });
        if (sameExtent)
            first.DataRuns.Add(secondRun);
        var runs = new CookedDataRuns(first.DataRuns, first);
        if (!sameExtent)
            runs.Append(second.DataRuns, second);
        runs.SplitRun(0, 1);
        runs.CollapseRuns();

        Assert.Equal(5, runs.NextVirtualCluster);
        Assert.Single(first.DataRuns);
        Assert.Equal(sameExtent ? 5 : 2, firstRun.RunLength);
        Assert.Equal(sameExtent ? 1 : 2, runs.Count);
        if (!sameExtent)
        {
            Assert.Same(secondRun, Assert.Single(second.DataRuns));
            Assert.Equal(sparse ? 0 : 102, secondRun.RunOffset);
        }
    }

    [Fact]
    public void StoredAndSparseRunsRemainDistinct()
    {
        var extent = new NonResidentAttributeRecord(AttributeType.Data, null, 0, AttributeFlags.Sparse,
            0, new List<DataRun> { new(100, 2, false), new(0, 4, true), new(8, 2, false) });
        var runs = new CookedDataRuns(extent.DataRuns, extent);
        runs.SplitRun(1, 4);
        runs.CollapseRuns();
        Assert.Equal(3, runs.Count);
        Assert.True(runs[1].IsSparse);
        Assert.Equal(4, runs[1].Length);
        Assert.Equal(108, runs[2].StartLcn);
    }
}
