namespace LibraryTests.ReFs;

internal sealed class ReFsDataset : Dataset.Dataset
{
    public static readonly ReFsDataset ReFs = new ReFsDataset("REFS", "refs");
    public ReFsDataset(string prefix, string driver) : base(prefix, driver) { }
}