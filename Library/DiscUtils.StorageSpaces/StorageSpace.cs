using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Records;
using DiscUtils.StorageSpaces.Volumes.Internal;

namespace DiscUtils.StorageSpaces;

/// <summary>A top-level data space (virtual disk) of a <see cref="StorageSpacesPool" />, read-only.</summary>
public sealed class StorageSpace
{
    private readonly OpenedSpace _space;

    internal StorageSpace(OpenedSpace space)
    {
        _space = space;
        var layout = space.Record.Layout;
        Resiliency = layout.ResiliencyType;
        Copies = layout.Copies;
        Columns = SpaceRecord.Columns(layout);
        Interleave = space.Interleave;
        Provisioning = layout.ProvisioningType;
        RecordVersion = space.Record.Version;
        Tiers = space.Tiers.Select(t => new StorageSpaceTier(t)).ToArray();
    }

    /// <summary>Gets the space's resiliency.</summary>
    public ResiliencyType Resiliency { get; }

    /// <summary>Gets the number of data copies, as stored.</summary>
    public uint Copies { get; }

    /// <summary>Gets the number of columns (the drives a stripe spans per copy).</summary>
    public uint Columns { get; }

    /// <summary>Gets the interleave: the bytes of a stripe on one column.</summary>
    public uint Interleave { get; }

    /// <summary>Gets whether the space is thinly or fully provisioned.</summary>
    public ProvisioningType Provisioning { get; }

    /// <summary>Gets the version of the space's record.</summary>
    public byte RecordVersion { get; }

    /// <summary>
    ///     Gets the bytes of the space that have storage allocated (its slabs with extents). For a fixed space this is normally
    ///     <see cref="Length" />.
    /// </summary>
    public long AllocatedLength => _space.AllocatedLength;

    /// <summary>Gets the space's storage tiers; empty for a space without tiers.</summary>
    public IReadOnlyList<StorageSpaceTier> Tiers { get; }

    /// <summary>Gets the state of the space's write journal (parity and some mirror spaces have one).</summary>
    public StorageSpaceOverlayState Journal => _space.JournalState;

    /// <summary>Gets the state of the space's dirty-region table (older mirror spaces keep one in place of a journal).</summary>
    public StorageSpaceOverlayState DirtyRegions => _space.DirtyRegionsState;

    /// <summary>Gets the state of the space's write-back cache.</summary>
    public StorageSpaceOverlayState WriteBackCache => _space.CacheState;

    /// <summary>Gets the number of lines the write-back cache holds; 0 when the space has no write-back cache or it did not load.</summary>
    public int WriteBackCacheLines => _space.CachedLines;

    /// <summary>Gets the space's friendly name.</summary>
    public string Name => _space.Name;

    /// <summary>Gets the space's id (its <c>VirtualDiskId</c>).</summary>
    public Guid Id => _space.Id;

    /// <summary>Gets the space's provisioned size in bytes.</summary>
    public long Length => _space.Length;

    /// <summary>
    ///     Gets the space's health, worked out from its extents and the drives present, without reading its data:
    ///     <see cref="LogicalVolumeStatus.Healthy" /> when every copy of every allocated column is on a present drive and current;
    ///     <see cref="LogicalVolumeStatus.FailedRedundancy" /> when some copy is not but every column can still be read from another copy or
    ///     rebuilt from parity (or when an overlay of the space did not load and is read past);
    ///     <see cref="LogicalVolumeStatus.Failed" /> when some part of the space has no readable copy and cannot be rebuilt.
    /// </summary>
    public LogicalVolumeStatus Status => _space.Status;

    /// <summary>
    ///     Why copies of the space's own columns are not read, across its allocated slabs, and <see cref="StorageSpaceCopyFaults.OverlayNotLoaded" />
    ///     when a journal or cache child did not load. With <see cref="OverlayCopyFaults" />, the reasons behind a <see cref="Status" /> other than
    ///     healthy; both are <see cref="StorageSpaceCopyFaults.None" /> for a healthy space.
    /// </summary>
    public StorageSpaceCopyFaults CopyFaults => _space.CopyFaults;

    /// <summary>
    ///     Why copies of the journal and write-back cache children the space reads through are not read (their status counts towards
    ///     <see cref="Status" />).
    /// </summary>
    public StorageSpaceCopyFaults OverlayCopyFaults => _space.OverlayCopyFaults;

    /// <summary>
    ///     Opens the space's content as a read-only disk with its own position. Dispose it when done; the pool and other disks opened from it
    ///     stay usable. Its geometry uses the pool's logical sector size, so a partition table inside the space is found.
    /// </summary>
    /// <remarks>
    ///     <see cref="VirtualDisk.Content" /> reports allocated logical slabs through <see cref="Streams.SparseStream.Extents" />.
    ///     Unallocated thin slabs read as zeros. Pending journal writes or cached lines can supply data in those gaps,
    ///     in which case the stream reports the whole disk. <see cref="AllocatedLength" /> still counts only home allocations.
    ///     A missing fixed allocation or unreadable column is never a sparse hole.
    /// </remarks>
    /// <returns>The space as a disk.</returns>
    public VirtualDisk OpenDisk() => SpaceVolumes.OpenDisk(_space);

    /// <summary>
    ///     Gets the identities of the logical volumes a <see cref="VolumeManager" /> shows for this space.
    ///     A successful partition probe is cached. An unreadable table gives a failed whole-space volume for this
    ///     request and is probed again on the next call.
    /// </summary>
    /// <returns>The identities, in partition table order.</returns>
    public IReadOnlyList<string> GetVolumeIdentities() => SpaceVolumes.Map(_space).Select(v => v.Identity).ToArray();

    /// <inheritdoc />
    public override string ToString() => $"{Name} ({Id})";
}