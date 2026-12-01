using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DiscUtils.ReFs;
using DiscUtils.ReFs.Entries;
using LibraryTests.Dataset;

namespace LibraryTests.ReFs;

/// <summary>
///     An image of the ReFS dataset opened as the port's internal <see cref="ReFsVolume" /> (what the standalone reader's tests open with
///     <c>ReFsImage.Open</c>), with the helpers those tests use; disposes the file system and the image together.
/// </summary>
internal sealed class ReFsLabVolume : IDisposable
{
    private readonly DatasetImage _disk;
    private readonly ReFsFileSystem _fs;

    private ReFsLabVolume(ReFsFileSystem fs, DatasetImage disk)
    {
        _fs = fs;
        _disk = disk;
    }

    public ReFsVolume Volume => _fs.Volume;

    public void Dispose()
    {
        _fs.Dispose();
        _disk.Dispose();
    }

    /// <summary>Opens the listed image <paramref name="image" /> (its name without extension), with the redo log replayed when asked.</summary>
    public static ReFsLabVolume Open(string image, bool replayLog = false)
    {
        var fs = ReFsFixtureTest.OpenVolume(image, out var disk, replayLog ? new ReFsFileSystemOptions { ReplayLog = true } : null);
        return new ReFsLabVolume(fs, disk);
    }

    public bool TryGetEntry(string path, out ReFsEntry? entry) => Volume.TryGetEntry(path, out entry);

    public ReFsEntry GetEntry(string path) =>
        path.Length == 0 ? Volume.Root : Volume.TryGetEntry(path, out var entry) ? entry : throw new FileNotFoundException(path);

    public Stream OpenRead(string path, string? stream = null) => Volume.OpenRead(GetEntry(path), stream);

    public byte[] Read(string path, string? stream = null)
    {
        using var data = OpenRead(path, stream);
        using var copy = new MemoryStream();
        data.CopyTo(copy);
        return copy.ToArray();
    }

    public IEnumerable<ReFsEntry> Enumerate(string path) => Volume.Enumerate(GetEntry(path));

    public IReadOnlyList<ReFsExtendedAttributeEntry> GetExtendedAttributes(string path) => Volume.GetExtendedAttributes(GetEntry(path));

    public static string Sha(byte[] bytes) => DatasetManifest.Sha256Hex(new MemoryStream(bytes));

    public static string Hex(ReadOnlySpan<byte> bytes) => BitConverter.ToString(bytes.ToArray()).Replace("-", string.Empty);

    /// <summary>
    ///     The side file of a dirty fixture (<c>&lt;image&gt;.&lt;scenario&gt;.json</c>): <c>old</c> and <c>new</c>, each mapping a path to its
    ///     length and SHA-256, or to null where the file did not exist.
    /// </summary>
    public static (Dictionary<string, Content?> Old, Dictionary<string, Content?> New) LoadContents(string fileName)
    {
        var json = DatasetManifest.Load(ReFsDataset.ReFs.Path(fileName));

        Dictionary<string, Content?> Side(string key)
        {
            var side = json.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value as Dictionary<string, object?>
                       ?? throw new InvalidDataException($"{fileName} has no '{key}'.");

            return side.ToDictionary(
                p => p.Key,
                p => p.Value is Dictionary<string, object?> c ? new Content(DatasetManifest.Num(c, "length"), DatasetManifest.Str(c, "sha256")!) : null);
        }

        return (Side("old"), Side("new"));
    }

    public sealed record Content(long Length, string Sha256);
}