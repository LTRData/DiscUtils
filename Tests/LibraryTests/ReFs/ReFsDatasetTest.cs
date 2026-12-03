using LibraryTests.Dataset;

namespace LibraryTests.ReFs;

/// <summary>The ReFS dataset against its list, <c>manifest.json</c> in the dataset folder (see <see cref="DatasetChecks"/>).</summary>
public class ReFsDatasetTest
{
    [ReFsFixtureTest.FixtureFact]
    public void EveryListedFileHasItsLength() => DatasetChecks.ListedFilesHaveTheirLength(ReFsDataset.ReFs);
}