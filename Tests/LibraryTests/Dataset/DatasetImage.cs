using System;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.Raw;
using DiscUtils.Streams;

namespace LibraryTests.Dataset;

/// <summary>
///     An image of a lab dataset opened read-only: the disk (<c>.raw</c> as a raw disk, <c>.vhdx</c> as VHDX, anything else through
///     <see cref="VirtualDisk.OpenDisk(string, FileAccess)" />). A provider's opener picks a volume with
///     <see cref="OpenVolume(System.Func{DiscUtils.Streams.SparseStream,bool}(DiscUtils.Streams.SparseStream), string)" /> and builds its file system on it; dispose the file system
///     first, then the image.
/// </summary>
internal sealed class DatasetImage : IDisposable
{
    private DatasetImage(VirtualDisk disk, string path)
    {
        Disk = disk;
        ImagePath = path;
    }

    public VirtualDisk Disk { get; }

    public string ImagePath { get; }

    public void Dispose() => Disk.Dispose();

    public static DatasetImage Open(string imagePath)
    {
        var disk = Path.GetExtension(imagePath).ToLowerInvariant() switch
        {
            ".raw" => new Disk(imagePath, FileAccess.Read),
            ".vhdx" => new DiscUtils.Vhdx.Disk(imagePath, FileAccess.Read),
            _ => VirtualDisk.OpenDisk(imagePath, FileAccess.Read) ?? throw new NotSupportedException($"{imagePath}: unknown disk format.")
        };

        return new DatasetImage(disk, imagePath);
    }

    /// <summary>The first logical volume whose stream <paramref name="detect" /> accepts; throws naming <paramref name="what" /> when there is none.</summary>
    public SparseStream OpenVolume(Func<SparseStream, bool> detect, string what) =>
        new VolumeManager(Disk).GetLogicalVolumes().Select(v => v.Open()).FirstOrDefault(detect)
        ?? throw new InvalidOperationException($"{ImagePath}: no {what} volume found.");

    /// <summary>The first logical volume on which <see cref="FileSystemManager" /> detects the file system named <paramref name="fileSystem" />.</summary>
    public SparseStream OpenVolume(string fileSystem) =>
        (new VolumeManager(Disk).GetLogicalVolumes().FirstOrDefault(v => FileSystemManager.DetectFileSystems(v).Any(i => i.Name == fileSystem))
         ?? throw new InvalidOperationException($"{ImagePath}: no {fileSystem} volume found.")).Open();
}