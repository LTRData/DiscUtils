using System;
using System.IO;

namespace LibraryTests.Dataset;

public class DatasetRootTest : IDisposable
{
    private readonly string _checkout = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    private string Datasets => Path.Combine(_checkout, "dataset");
    private string Provider => Path.Combine(Datasets, "ntfs");

    public DatasetRootTest() => Directory.CreateDirectory(_checkout);
    public void Dispose() => Directory.Delete(_checkout, recursive: true);

    [Fact]
    public void BothConfiguredRootsUseTheSameProvider()
    {
        Directory.CreateDirectory(Provider);
        Assert.Equal(Provider, Open(_checkout).Root);
        Assert.Equal(Provider, Open(Datasets).Root);
        Directory.CreateDirectory(Path.Combine(_checkout, "ntfs"));
        Assert.Throws<InvalidDataException>(() => Open(_checkout).Root);
    }

    [Fact]
    public void UnconfiguredDatasetIsOptionalAndMayBeFoundInTheCheckout()
    {
        Assert.NotNull(Open(null).SkipReason());
        File.WriteAllText(Path.Combine(_checkout, "DiscUtils.slnx"), "");
        Directory.CreateDirectory(Provider);
        Assert.Equal(Provider, Open(null).Root);
    }

    [Fact]
    public void InvalidConfigurationRunsTheCaseAndReportsThePath()
    {
        var dataset = Open(_checkout);
        Assert.Null(dataset.SkipReason("listed"));
        var error = Assert.Throws<DirectoryNotFoundException>(() => dataset.Image("listed"));
        Assert.Contains(_checkout, error.Message);
        Directory.CreateDirectory(Provider);
        Assert.Throws<FileNotFoundException>(() => Open(_checkout).Files);
    }

    [Fact]
    public void MissingListedImageFailsWhileUnlistedAndExcludedImagesSkip()
    {
        Directory.CreateDirectory(Provider);
        File.WriteAllText(Path.Combine(Provider, Dataset.ListFileName),
            """{"files":[{"path":"sub\\disk.vhdx","length":1}]}""");
        var dataset = Open(Datasets);
        Assert.Contains("not listed", dataset.SkipReason("other"));
        Assert.Null(dataset.SkipReason("disk"));
        Assert.Throws<FileNotFoundException>(() => dataset.Image("disk"));
        var excluded = Open(Datasets, "DISK.VHDX");
        Assert.Contains(excluded.ExcludeVariable, excluded.SkipReason("disk"));
        Assert.Empty(excluded.Images());
        Directory.CreateDirectory(Path.Combine(Provider, "sub"));
        var image = Path.Combine(Provider, "sub", "disk.vhdx");
        File.WriteAllBytes(image, [1]);
        Assert.Equal(image, dataset.Image("disk"));
    }

    private Dataset Open(string? root, string? exclusions = null) => new("NTFS", "ntfs", root, _checkout, exclusions);
}
