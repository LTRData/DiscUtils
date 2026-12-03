namespace LibraryTests.Ntfs.Journal;

public class ReplayListingTest
{
    private const string Historical = @"file \a|17|a20|123|456|unreadable|:alt=1/1111111111111111";
    private const string Readable = @"file \a|17|a20|123|456|17/0123456789ABCDEF|:alt=1/1111111111111111";

    [Fact]
    public void CompleteUnnamedStreamMatchesHistoricalMarker()
    {
        Assert.Empty(WindowsReplayDigest.CheckFileListing([Historical], [Readable]));
        Assert.Empty(WindowsReplayDigest.CheckFileListing([Historical], [Historical]));
    }

    [Theory]
    [InlineData("|17|", "|16|")]
    [InlineData("17/", "16/")]
    [InlineData("a20", "820")]
    [InlineData("123", "124")]
    [InlineData("456", "457")]
    [InlineData("alt=", "ads=")]
    [InlineData("1111111111111111", "2222222222222222")]
    public void OnlyTheUnavailableHashCanDiffer(string before, string after) =>
        Assert.Equal(Historical, Assert.Single(WindowsReplayDigest.CheckFileListing([Historical], [Readable.Replace(before, after)])));

    [Fact]
    public void KnownHashesAndFileIdentityRemainMandatory()
    {
        Assert.NotEmpty(WindowsReplayDigest.CheckFileListing([Readable], [Readable.Replace("ABCDEF", "AAAAAA")]));
        Assert.NotEmpty(WindowsReplayDigest.CheckFileListing([Historical], []));
        Assert.NotEmpty(WindowsReplayDigest.CheckFileListing([], [Readable]));
        Assert.NotEmpty(WindowsReplayDigest.CheckFileListing([Historical], [Readable.Replace(@"\a|", @"\b|")]));
        Assert.Contains(Historical, WindowsReplayDigest.CheckFileListing([Historical, Readable], [Readable, Readable]));
    }
}
