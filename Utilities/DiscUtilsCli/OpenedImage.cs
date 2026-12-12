using DiscUtils;
using DiscUtils.ReFs;
using FileSystemInfo = DiscUtils.FileSystemInfo;

namespace DiscUtilsCli;

/// <summary>
///     A file system on a <see cref="DiskSet" /> (one disk image, or a set of disks). The file system is the one on the volume chosen with
///     <see cref="ImageOptions.Volume" />, or the first volume holding a file system DiscUtils detects; a single disk without a partition table is
///     tried as one volume. ReFS is opened with its own options (checksums, replay).
/// </summary>
internal sealed class OpenedImage : IDisposable
{
    /// <summary>The <see cref="ImageOptions.Volume" /> value that opens the disk's whole content as one file system.</summary>
    public const int WholeDisk = -1;

    private readonly bool _ownsDisks;
    private readonly Stream? _ownedVolume;
    private bool _disposed;

    private OpenedImage(DiskSet disks, bool ownsDisks, DiscFileSystem fileSystem, string fileSystemName, string volume, int volumeIndex, Stream? ownedVolume = null)
    {
        Disks = disks;
        _ownsDisks = ownsDisks;
        _ownedVolume = ownedVolume;
        FileSystem = fileSystem;
        FileSystemName = fileSystemName;
        Volume = volume;
        VolumeIndex = volumeIndex;
    }

    /// <summary>The disks the file system is on.</summary>
    public DiskSet Disks { get; }

    public DiscFileSystem FileSystem { get; }

    /// <summary>The detected file system's name (ReFS, NTFS, FAT...).</summary>
    public string FileSystemName { get; }

    /// <summary>The volume's identity, or "whole disk".</summary>
    public string Volume { get; }

    /// <summary>The index of the volume among the disk set's logical volumes, or -1 for the whole disk.</summary>
    public int VolumeIndex { get; }

    /// <summary>The paths of the disks, in the order given (the image first).</summary>
    public IReadOnlyList<string> DiskPaths => Disks.Paths;

    public ReFsFileSystem? ReFs => FileSystem as ReFsFileSystem;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DisposeAll([FileSystem, _ownedVolume, _ownsDisks ? Disks : null]);
    }

    internal static void DisposeAll(IEnumerable<IDisposable?> owners, Exception? openingError = null)
    {
        List<Exception>? errors = null;
        foreach (var owner in owners)
        {
            try { owner?.Dispose(); }
            catch (Exception ex) { (errors ??= []).Add(ex); }
        }
        if (errors is not null && openingError is not null) errors.Insert(0, openingError);
        if (errors?.Count == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
        if (errors is not null) throw new AggregateException(errors);
    }

    public static OpenedImage Open(string path, ImageOptions options) => Open([path], options);

    /// <summary>Opens a set of disks (the image first) and a file system on it; the result owns the disks.</summary>
    public static OpenedImage Open(IReadOnlyList<string> paths, ImageOptions options)
    {
        return OpenOwning(DiskSet.Open(paths), options);
    }

    /// <summary>
    ///     Opens a file system on <paramref name="disks" /> and takes them over: the result disposes them, and so does a failure here. Their
    ///     volumes and pools, when already read, are not read again.
    /// </summary>
    public static OpenedImage OpenOwning(DiskSet disks, ImageOptions options)
    {
        try
        {
            return Open(disks, options, ownsDisks: true);
        }
        catch (Exception error)
        {
            DisposeAll([disks], error);
            throw;
        }
    }

    /// <summary>Opens a file system on disks the caller keeps (and disposes).</summary>
    public static OpenedImage Open(DiskSet disks, ImageOptions options) => Open(disks, options, ownsDisks: false);

    /// <summary>
    ///     Opens a file system on disks the caller keeps, or returns null with the reason when no volume holds a file system DiscUtils detects.
    ///     Read errors, and a <see cref="ImageOptions.Volume" /> out of range, still throw.
    /// </summary>
    public static OpenedImage? TryOpen(DiskSet disks, ImageOptions options, out string? reason) => TryOpen(disks, options, ownsDisks: false, out reason);

    /// <summary>The volumes of the disk set this image was opened from (see <see cref="DiskSet.ListVolumes" />).</summary>
    public IReadOnlyList<VolumeChoice> ListVolumes() => Disks.ListVolumes();

    private static OpenedImage Open(DiskSet disks, ImageOptions options, bool ownsDisks) =>
        TryOpen(disks, options, ownsDisks, out var reason) ?? throw new NotSupportedException(reason);

    private static OpenedImage? TryOpen(DiskSet disks, ImageOptions options, bool ownsDisks, out string? reason)
    {
        reason = null;

        if (options.Volume is WholeDisk)
        {
            reason = "The disk's content holds no file system DiscUtils can read.";
            return OpenWholeDisk(disks, options, ownsDisks);
        }

        var volumes = disks.LogicalVolumes;

        if (options.Volume is { } index)
        {
            if (index < 0 || index >= volumes.Length)
            {
                throw new IOException($"The {(disks.Disks.Count == 1 ? "disk has" : "disks have")} {volumes.Length} volume(s); --volume takes 0 to {volumes.Length - 1}.");
            }

            var chosen = volumes[index];

            if (chosen.Status == LogicalVolumeStatus.Failed)
            {
                throw new IOException($"Volume {index} has failed (a disk of its set is missing or damaged).");
            }

            if (FileSystemManager.DetectFileSystems(chosen).FirstOrDefault() is not { } detected)
            {
                reason = $"Volume {index} holds no file system DiscUtils can read.";
                return null;
            }

            return OpenVolume(disks, ownsDisks, chosen, detected, options, index);
        }

        for (var i = 0; i < volumes.Length; i++)
        {
            // A failed volume (a disk of its set missing) cannot be read; another volume may still be.
            if (volumes[i].Status != LogicalVolumeStatus.Failed && FileSystemManager.DetectFileSystems(volumes[i]).FirstOrDefault() is { } detected)
            {
                return OpenVolume(disks, ownsDisks, volumes[i], detected, options, i);
            }
        }

        // A volume image without a partition table.
        reason = disks.Disks.Count == 1 ? "No file system DiscUtils can read was found on the image." : "No file system DiscUtils can read was found on the disks.";
        return OpenWholeDisk(disks, options, ownsDisks);
    }

    private static OpenedImage? OpenWholeDisk(DiskSet disks, ImageOptions options, bool ownsDisks)
    {
        // Only a single disk is read as one file system: with several disks there is no one "whole disk".
        if (disks.Disks.Count != 1)
        {
            return null;
        }

        var content = disks.Disks[0].Content;

        if (FileSystemManager.DetectFileSystems(content).FirstOrDefault() is not { } whole)
        {
            return null;
        }

        var fileSystem = whole.Name == "ReFS" ? new ReFsFileSystem(content, ReFsOptions(options)) : whole.Open(content);
        return new OpenedImage(disks, ownsDisks, fileSystem, whole.Name, "whole disk", WholeDisk);
    }

    internal static OpenedImage OpenVolume(DiskSet disks, bool ownsDisks, VolumeInfo volume, FileSystemInfo detected, ImageOptions options, int index)
    {
        var identity = volume.Identity;
        // Other providers may use the VolumeInfo (for example its geometry). Preserve their existing open contract.
        if (detected.Name != "ReFS")
            return new OpenedImage(disks, ownsDisks, detected.Open(volume), detected.Name, identity, index);

        var stream = volume.Open();
        try
        {
            var fs = new ReFsFileSystem(stream, ReFsOptions(options));
            return new OpenedImage(disks, ownsDisks, fs, detected.Name, identity, index, stream);
        }
        catch (Exception error)
        {
            DisposeAll([stream], error);
            throw;
        }
    }

    private static ReFsFileSystemOptions ReFsOptions(ImageOptions options) =>
        new ReFsFileSystemOptions
        {
            VerifyChecksums = !options.NoVerify,
            VerifyDataChecksums = !options.NoVerify,
            ReplayLog = options.Replay || options.ReplayTransactions is not null,
            ReplayTransactions = options.ReplayTransactions
        };
}
