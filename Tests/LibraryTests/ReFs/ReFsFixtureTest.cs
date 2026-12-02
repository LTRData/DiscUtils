using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.ReFs;
using DiscUtils.Vhdx;
using LibraryTests.Dataset;

namespace LibraryTests.ReFs;

/// <summary>
/// Runs against externally created Windows ReFS images (not checked in): the ReFS lab dataset (<see cref="ReFsDataset.ReFs"/>), the folder
/// dataset\refs of the Test-Fixtures checkout DISCUTILS_DATASET names (or this repository's dataset\refs) holding <c>fixture4k-none.vhdx</c>, <c>fixture64k-none.vhdx</c>, the compressed
/// fixtures and their <c>*.manifest.json</c> files. Tests are skipped when there is no dataset or the dataset's list does not name the image;
/// a listed image that is missing fails. Every file a fixture's manifest lists is hashed.
/// </summary>
public class ReFsFixtureTest
{
    internal static string? Root => ReFsDataset.ReFs.Root;

    /// <summary>A listed file of the lab dataset, by file name; throws when the list does not name it.</summary>
    internal static string FixturePath(string fileName) => ReFsDataset.ReFs.Path(fileName);

    /// <summary>
    /// A test of the lab dataset: skipped when there is no dataset and, when an image is given (its name without extension), when the
    /// dataset's list does not name it. A listed image that is missing fails the test. Without an image the test walks the list.
    /// </summary>
    public sealed class FixtureFactAttribute : FactAttribute
    {
        public FixtureFactAttribute(string? image = null) => Skip = ReFsDataset.ReFs.SkipReason(image);
    }

    /// <summary>A theory over images of the lab dataset: skipped when there is no dataset or the list does not name one of the given images.</summary>
    public sealed class FixtureTheoryAttribute : TheoryAttribute
    {
        public FixtureTheoryAttribute(params string[] images) =>
            Skip = images.Length == 0 ? ReFsDataset.ReFs.SkipReason() : images.Select(i => ReFsDataset.ReFs.SkipReason(i)).FirstOrDefault(r => r is not null);
    }

    private sealed record ManifestRow(string Path, long Length, string Sha256, FileAttributes Attributes, DateTime Created, DateTime Modified);

    /// <summary>
    /// The files of a fixture's <c>&lt;image&gt;.manifest.json</c> (paths relative to the volume root, as Windows listed them). These manifests
    /// list only the files under <c>testdata</c>, with their length, SHA-256, attributes and FILETIME creation and write times.
    /// </summary>
    private static List<ManifestRow> LoadManifest(string image)
    {
        return DatasetManifest.Entries(DatasetManifest.ForImage(ReFsDataset.ReFs, image))
            .Where(e => !DatasetManifest.Bool(e, "directory"))
            .Select(e => new ManifestRow(
                DatasetManifest.Str(e, "path")!,
                DatasetManifest.Num(e, "length"),
                DatasetManifest.Str(e, "sha256")!,
                (FileAttributes)DatasetManifest.Num(e, "attributes"),
                DateTime.FromFileTimeUtc(DatasetManifest.Num(e, "created")),
                DateTime.FromFileTimeUtc(DatasetManifest.Num(e, "modified"))))
            .ToList();
    }

    /// <summary>Opens the ReFS volume of the listed image <paramref name="image"/> read-only; dispose the file system, then <paramref name="disk"/>.</summary>
    internal static ReFsFileSystem OpenVolume(string image, out DatasetImage disk, ReFsFileSystemOptions? options = null) =>
        Open(ReFsDataset.ReFs.Image(image) ?? throw new FileNotFoundException($"{image} is not listed in the ReFS dataset."), options, out disk);

    /// <summary>Opens the ReFS volume of an image of the dataset read-only (see <see cref="DatasetImage"/> for the disk formats); dispose the file system, then <paramref name="disk"/>.</summary>
    internal static ReFsFileSystem Open(string imagePath, ReFsFileSystemOptions? options, out DatasetImage disk)
    {
        DiscUtils.ReFs.Formats.Register();
        disk = DatasetImage.Open(imagePath);
        try
        {
            var volume = disk.OpenVolume("ReFS");
            return options is null ? new ReFsFileSystem(volume) : new ReFsFileSystem(volume, options);
        }
        catch
        {
            disk.Dispose();
            throw;
        }
    }

    [FixtureFact("fixture4k-none")]
    public void Lists4kVolume() => CheckListing("fixture4k-none");

    [FixtureFact("fixture64k-none")]
    public void Lists64kVolume() => CheckListing("fixture64k-none");

    private static void CheckListing(string image)
    {
        using var fs = OpenVolume(image, out var disk);
        using (disk)
        {
            Assert.False(fs.CanWrite);
            Assert.NotEmpty(fs.Root.GetDirectories());

            const FileAttributes Compared = ~(FileAttributes.Normal | FileAttributes.IntegrityStream);

            foreach (var row in LoadManifest(image))
            {
                var path = row.Path;
                Assert.True(fs.FileExists(path), $"{path} not found");
                Assert.Equal(row.Length, fs.GetFileLength(path));
                Assert.Equal(row.Attributes & Compared, fs.GetAttributes(path) & Compared);
                Assert.Equal(row.Created, fs.GetCreationTimeUtc(path));
                Assert.Equal(row.Modified, fs.GetLastWriteTimeUtc(path));
            }
        }
    }

    [FixtureFact("fixture4k-none")]
    public void ReadsContent4k() => CheckContent("fixture4k-none");

    [FixtureFact("fixture64k-none")]
    public void ReadsContent64k() => CheckContent("fixture64k-none");

    private static void CheckContent(string image)
    {
        using var fs = OpenVolume(image, out var disk);
        using (disk)
        {
            // The manifest hashes the target of reparse points (symbolic links), which this reader does not follow.
            var rows = LoadManifest(image).Where(r => (r.Attributes & FileAttributes.ReparsePoint) == 0).ToList();

            var hashed = 0;

            foreach (var row in rows)
            {
                var path = row.Path;

                using var stream = fs.OpenFile(path, FileMode.Open, FileAccess.Read);
                var hash = DatasetManifest.Sha256Hex(stream);
                hashed++;

                Assert.True(
                    string.Equals(row.Sha256, hash, StringComparison.OrdinalIgnoreCase),
                    $"{path}: length {row.Length}, expected {row.Sha256}, actual {hash}");
            }

            Assert.True(hashed > 0, $"{image}: the manifest lists no files to hash");
        }
    }

    [FixtureFact("fixture4k-none")]
    public void AlternateStreamsAreListedAndReadable()
    {
        using var fs = OpenVolume("fixture4k-none", out var disk);
        using (disk)
        {
            var streams = fs.GetAlternateDataStreams(@"testdata\ads\a.txt").ToList();
            Assert.Contains("large", streams);
            Assert.Contains("small", streams);

            // The 100000-byte stream is stored in runs, the 9-byte one inline.
            var source = LoadManifest("fixture4k-none").Single(r => r.Path == @"testdata\ads\big_ads_source.bin");
            using (var large = fs.OpenFile(@"testdata\ads\a.txt:large", FileMode.Open, FileAccess.Read))
            {
                Assert.Equal(100000, large.Length);
                Assert.Equal(source.Sha256, DatasetManifest.Sha256Hex(large), ignoreCase: true);
            }

            using var small = fs.OpenFile(@"testdata\ads\a.txt:small", FileMode.Open, FileAccess.Read);
            Assert.Equal(9, small.Length);
            var buffer = new byte[9];
            Assert.Equal(9, small.Read(buffer, 0, 9));

            Assert.Throws<FileNotFoundException>(() => fs.OpenFile(@"testdata\ads\a.txt:missing", FileMode.Open, FileAccess.Read));
        }
    }

    [FixtureFact("fixture4k-none")]
    public void OpensReadOnlyAndDetectedThroughGenericApis()
    {
        DiscUtils.ReFs.Formats.Register();

        using var disk = new Disk(ReFsDataset.ReFs.Image("fixture4k-none")!, FileAccess.Read);
        var volume = new VolumeManager(disk).GetLogicalVolumes()
            .First(v => FileSystemManager.DetectFileSystems(v).Any(i => i.Name == "ReFS"));

        var info = FileSystemManager.DetectFileSystems(volume).First(i => i.Name == "ReFS");
        using var fs = info.Open(volume);

        Assert.IsType<ReFsFileSystem>(fs);
        Assert.False(fs.CanWrite);
        Assert.True(fs.SupportsUsedAvailableSpace);
        Assert.True(fs.Size > 0);
        Assert.True(fs.UsedSpace > 0 && fs.AvailableSpace > 0 && fs.UsedSpace + fs.AvailableSpace <= fs.Size);
        Assert.Throws<NotSupportedException>(() => fs.DeleteFile(@"testdata\ads\a.txt"));
        Assert.True(fs.FileExists(@"testdata\ads\a.txt"));
    }

    [FixtureFact("fixture4k-lz4")]
    public void ReadsLz4Compressed4k() => CheckContent("fixture4k-lz4");

    [FixtureFact("fixture64k-lz4")]
    public void ReadsLz4Compressed64k() => CheckContent("fixture64k-lz4");

    [FixtureFact("fixture64k-zstd-1m")]
    public void ReadsZstd1mCompressed64k()
    {
#if NET7_0_OR_GREATER
        CheckContent("fixture64k-zstd-1m");
#else
        Assert.Throws<NotSupportedException>(() => CheckContent("fixture64k-zstd-1m"));
#endif
    }
}