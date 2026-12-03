using System.Collections.Generic;
using System.Reflection;
using Xunit.Sdk;

namespace LibraryTests.Ntfs;

public class NtfsDatasetTest
{
    internal static readonly Dataset.Dataset Fixtures = new("NTFS", "ntfs");

    private sealed class NtfsDatasetFactAttribute : FactAttribute
    {
        public NtfsDatasetFactAttribute() => Skip = Fixtures.SkipReason();
    }

    [NtfsDatasetFact]
    public void EveryListedFileHasItsLength() => Dataset.DatasetChecks.ListedFilesHaveTheirLength(Fixtures);
}

internal sealed class NtfsFixtureDataAttribute : DataAttribute
{
    private readonly object[] _row;

    public NtfsFixtureDataAttribute(string fixture, int expected, string imagePrefix = "")
    {
        _row = [fixture, expected];
        Skip = NtfsDatasetTest.Fixtures.SkipReason(imagePrefix + fixture);
    }

    public override IEnumerable<object[]> GetData(MethodInfo testMethod)
        => [_row];
}
