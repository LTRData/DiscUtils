using System.Globalization;
using DiscUtils;
using DiscUtils.Raw;
using DiscUtils.StorageSpaces;
using DiscUtils.Windows;
using DiscUtilsCli.Commands;
using FileSystemInfo = DiscUtils.FileSystemInfo;

namespace DiscUtilsCli;

/// <summary>
///     The disks of an image opened read-only, in the order given (the image first), and one <see cref="VolumeManager" /> over all of them, so
///     volumes that span disks (dynamic disks, LVM) are found when every disk is given; volumes are numbered across the whole set. Any disk format
///     DiscUtils knows (VHDX, VHD, VMDK, VDI, raw images with a known extension) is opened through
///     <see cref="VirtualDisk.OpenDisk(string, FileAccess)" />; a Windows device through <see cref="DeviceDisk" />; another existing file as a raw disk.
/// </summary>
internal sealed class DiskSet : IDisposable
{
    private readonly VolumeManager _manager = new();
    private readonly List<string> _diskIds = [];
    private LogicalVolumeInfo[]? _logicalVolumes;
    private IReadOnlyList<StorageSpacesPoolDiscovery>? _pools;
    private StorageSpacesDiscoveryScope? _poolSharing;

    private DiskSet(IReadOnlyList<string> paths) => Paths = paths;

    /// <summary>The paths of the disks, in the order given.</summary>
    public IReadOnlyList<string> Paths { get; }

    public List<VirtualDisk> Disks { get; } = [];

    /// <summary>The logical volumes of all disks; volumes that span disks appear once every disk they use is in the set.</summary>
    public LogicalVolumeInfo[] LogicalVolumes
    {
        get
        {
            if (_logicalVolumes is null)
            {
                try
                {
                    _logicalVolumes = _manager.GetLogicalVolumes();
                }
                catch (ArgumentException ex) when (Disks.Count > 1)
                {
                    // The volume manager keys volumes by identity; two disks with the same disk GUID or signature collide.
                    throw new IOException(
                        "Two of the disks have the same identity (disk GUID or signature): the same disk given twice, or a copy of it.", ex);
                }
            }

            return _logicalVolumes;
        }
    }

    /// <summary>The physical volumes (partitions, or a whole unpartitioned disk) of all disks.</summary>
    public PhysicalVolumeInfo[] PhysicalVolumes
    {
        get
        {
            // The same scan as the logical volumes (and the same identity collision).
            _ = LogicalVolumes;
            return _manager.GetPhysicalVolumes();
        }
    }

    /// <summary>
    ///     The Storage Spaces pools the disks belong to, each opened or with the reason it did not open (empty when no disk is a pool member).
    ///     The set's discovery scope (<see cref="StorageSpacesPool.ShareDiscovery" />) makes these the pools the volume manager's scan opened:
    ///     the pools are opened once per set.
    /// </summary>
    public IReadOnlyList<StorageSpacesPoolDiscovery> Pools => _pools ??= StorageSpacesPool.Discover(Disks);

    /// <summary>The set's discovery scope, open until the set is disposed (for tests: it counts how often the pools were opened).</summary>
    internal StorageSpacesDiscoveryScope? PoolSharing => _poolSharing;

    public static DiskSet Open(IReadOnlyList<string> paths)
    {
        var set = new DiskSet(paths);

        try
        {
            foreach (var path in paths)
            {
                var disk = OpenDisk(path);
                set.Disks.Add(disk);
                set._diskIds.Add(set._manager.AddDisk(disk));
            }

            // The volume manager is given the disks in this order, so its scan and Pools share one opening of the pools.
            set._poolSharing = StorageSpacesPool.ShareDiscovery(set.Disks);
            return set;
        }
        catch (Exception error)
        {
            OpenedImage.DisposeAll([set], error);
            throw;
        }
    }

    /// <summary>
    ///     The volumes of the set, as <see cref="ImageOptions.Volume" /> numbers them: every logical volume with its place on its disk, its type
    ///     (and status when not healthy) and the file systems DiscUtils detects on it (null when none). A single disk without any volume is listed as
    ///     one entry for the whole disk (index -1). With several disks each volume names its disk.
    /// </summary>
    public IReadOnlyList<VolumeChoice> ListVolumes()
    {
        var volumes = LogicalVolumes;
        var choices = new List<VolumeChoice>();
        var spaces = PoolDetails.SpaceLabels(this);

        for (var i = 0; i < volumes.Length; i++)
        {
            var volume = volumes[i];
            var disk = DiskOf(volume);

            // A volume that is not on one disk has no place on a disk (its start sector is 0).
            var sectorSize = Disks[disk ?? 0].SectorSize;
            var type = volume.TypeAsString ?? (volume.BiosType == 0 ? "whole disk (no partition table)" : $"0x{volume.BiosType:X2}");
            type = volume.Status switch
            {
                LogicalVolumeStatus.Failed => $"{type} (failed)",
                LogicalVolumeStatus.FailedRedundancy => $"{type} (redundancy failed)",
                _ => type
            };

            // A failed volume (a disk of its set missing) cannot be read to detect a file system.
            var fileSystem = volume.Status == LogicalVolumeStatus.Failed ? null : Detect(() => FileSystemManager.DetectFileSystems(volume));
            choices.Add(new VolumeChoice(i, volume.Identity, volume.PhysicalStartSector * sectorSize, volume.Length, type, fileSystem,
                Disks.Count == 1 ? null : disk?.ToString(CultureInfo.InvariantCulture) ?? "-", spaces.TryGetValue(volume.Identity, out var space) ? space : null));
        }

        if (choices.Count == 0 && Disks.Count == 1)
        {
            var disk = Disks[0];
            choices.Add(new VolumeChoice(OpenedImage.WholeDisk, "whole disk", 0, disk.Capacity, "no partition table",
                Detect(() => FileSystemManager.DetectFileSystems(disk.Content))));
        }

        return choices;
    }

    /// <summary>
    ///     The index of the disk holding a volume, or null for a volume that is not one partition of one disk (spanned, striped, LVM).
    /// </summary>
    public int? DiskOf(LogicalVolumeInfo volume) => volume.PhysicalVolume is { } physical ? DiskOf(physical) : null;

    /// <summary>The index of the disk holding a physical volume, or null when it cannot be told.</summary>
    public int? DiskOf(PhysicalVolumeInfo physical)
    {
        for (var i = 0; i < Disks.Count; i++)
        {
            // GPT partitions are named by their own GUID; the others carry the volume manager's disk id ("VPD:<disk id>:...").
            if (physical.VolumeType == PhysicalVolumeType.GptPartition
                    ? Disks[i].Partitions?.DiskGuid == physical.DiskIdentity
                    : physical.Identity.StartsWith($"VPD:{_diskIds[i]}:", StringComparison.Ordinal))
            {
                return i;
            }
        }

        return null;
    }

    public void Dispose()
    {
        _poolSharing?.Dispose();
        _poolSharing = null;

        try
        {
            OpenedImage.DisposeAll(Disks);
        }
        finally
        {
            Disks.Clear();
        }
    }

    /// <summary>The names of the file systems detected, comma separated (usually one), or null when none.</summary>
    private static string? Detect(Func<IEnumerable<FileSystemInfo>> detect)
    {
        try
        {
            var names = detect().Select(info => info.Name).ToList();
            return names.Count == 0 ? null : string.Join(", ", names);
        }
        catch (Exception ex) when (ImageCommand<ImageSettings>.IsReadFailure(ex))
        {
            return null;
        }
    }

    private static VirtualDisk OpenDisk(string path)
    {
        // A Windows device (\\.\PhysicalDriveN, \\.\X:, \\?\Volume{...}); a path or URI DiscUtils knows (disk formats by extension,
        // transports); any other existing file is opened as a raw disk.
        if (DeviceDisk.IsDevicePath(path))
        {
            return new DeviceDisk(path);
        }

        return VirtualDisk.OpenDisk(path, FileAccess.Read)
               ?? (File.Exists(path) ? new Disk(path, FileAccess.Read) : throw new FileNotFoundException($"No such file: {path}", path));
    }
}
