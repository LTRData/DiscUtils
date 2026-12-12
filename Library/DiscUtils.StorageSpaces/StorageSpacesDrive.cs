using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Records;

namespace DiscUtils.StorageSpaces;

/// <summary>
///     A drive (physical disk) of a <see cref="StorageSpacesPool" />, as the pool's metadata records it, and the member disk found for it. A value
///     the drive record's version does not store is null.
/// </summary>
public sealed class StorageSpacesDrive
{
    private const int LegacyUnitShift = 28;

    internal StorageSpacesDrive(PoolDrive drive, VirtualDisk? disk)
    {
        var layout = drive.Record.Layout;
        Id = layout.PhysicalDiskId;
        Name = layout.Name;
        Usage = layout.Usage;
        RecordVersion = drive.Record.Version;
        MediaType = layout switch
        {
            DriveLayoutV1 => null,
            IDriveLayoutSinceV2 v => v.MediaType
        };

        (Model, SerialNumber) = layout switch
        {
            IDriveLayoutV1To5 => ((string?)null, (string?)null),
            IDriveLayoutSinceV6 v => (v.Model, v.SerialNumber)
        };

        Size = layout switch
        {
            IDriveLayoutV1To4 => null,
            IDriveLayoutV5To6 v => v.Size << LegacyUnitShift,
            IDriveLayoutSinceV7 v => v.Size
        };

        HoldsMetadataCopy = StoragePool.HoldsStoreCopy(layout);
        Disk = disk;
    }

    /// <summary>Gets the drive's id (its <c>PhysicalDiskId</c>; the drive header on the disk carries it too).</summary>
    public Guid Id { get; }

    /// <summary>Gets the drive's friendly name.</summary>
    public string Name { get; }

    /// <summary>Gets the drive's usage, as stored.</summary>
    public DriveUsage Usage { get; }

    /// <summary>Gets the version of the drive's record.</summary>
    public byte RecordVersion { get; }

    /// <summary>Gets the drive's media type; null for record version 1, which does not store it.</summary>
    public MediaType? MediaType { get; }

    /// <summary>Gets the drive's model; null below record version 6, which does not store it.</summary>
    public string? Model { get; }

    /// <summary>Gets the drive's serial number; null below record version 6, which does not store it.</summary>
    public string? SerialNumber { get; }

    /// <summary>
    ///     Gets the drive's size in bytes as the pool recorded it; null below record version 5, which does not store it (versions 5 and 6 store
    ///     it in 256 MiB units).
    /// </summary>
    public ulong? Size { get; }

    /// <summary>Gets whether the drive holds a copy of the pool's metadata (the copies the pool's quorum counts).</summary>
    public bool HoldsMetadataCopy { get; }

    /// <summary>Gets the member disk found for the drive among the disks given, or null when it was not among them (missing).</summary>
    public VirtualDisk? Disk { get; }

    /// <inheritdoc />
    public override string ToString() => $"{Name} ({Id})";
}