#if !NET8_0_OR_GREATER
using DiscUtils.StorageSpaces.Compat;
#endif
using DiscUtils.StorageSpaces.Disks;
using DiscUtils.StorageSpaces.Records;
using DiscUtils.StorageSpaces.Volumes.Internal;

namespace DiscUtils.StorageSpaces;

/// <summary>
///     A Windows Storage Spaces pool, opened read-only from its member disks. Its top-level data spaces are in <see cref="Spaces" />.
/// </summary>
/// <remarks>
///     <para>
///         The member disks remain the caller's: they must stay open while the pool or any disk opened from it is used, and they are not
///         disposed with it. A member disk is one whose partition table (as DiscUtils parses it) has a Spaces partition (GPT
///         <c>PARTITION_SPACES_GUID</c> or MBR type 0xE7) holding a valid drive header; other disks are ignored.
///     </para>
///     <para>
///         The pool is read-only and does not change the member disks. Reads of all spaces of a pool are serialised on one lock, because they
///         share the member disks' streams.
///     </para>
/// </remarks>
public sealed class StorageSpacesPool
{
    private readonly OpenedPool _pool;

    private StorageSpacesPool(OpenedPool pool, IReadOnlyList<VirtualDisk> disks)
    {
        _pool = pool;
        Spaces = pool.Spaces.Select(s => new StorageSpace(s)).ToArray();
        FailedSpaces = pool.Failures.Select(f => new StorageSpaceFailure(f.Space.Layout.Name, f.Space.Layout.VirtualDiskId, f.Error)).ToArray();
        Drives = pool.Pool.Drives.Select(d => new StorageSpacesDrive(d, DiskOf(pool, d, disks))).ToArray();

        var layout = pool.Pool.Pool.Layout;
        LogicalSectorSize = layout.LogicalSectorSize;
        PhysicalSectorSize = layout.PhysicalSectorSize;
        RecordVersion = pool.Pool.Pool.Version;
        CompatibleVersion = layout switch
        {
            IPoolLayoutV1To3 => null,
            IPoolLayoutSinceV4 v => v.CompatibleVersion
        };
    }

    /// <summary>Gets the pool's logical sector size in bytes, the sector size of its spaces.</summary>
    public uint LogicalSectorSize { get; }

    /// <summary>Gets the pool's physical sector size in bytes.</summary>
    public uint PhysicalSectorSize { get; }

    /// <summary>Gets the version of the pool's record.</summary>
    public byte RecordVersion { get; }

    /// <summary>
    ///     Gets the pool's metadata compatibility version (the Windows release whose features the pool may use); null below pool record version
    ///     4, which does not store it.
    /// </summary>
    public uint? CompatibleVersion { get; }

    /// <summary>Gets the pool's drives, in record order, each with the member disk found for it.</summary>
    public IReadOnlyList<StorageSpacesDrive> Drives { get; }

    /// <summary>Gets the number of drives that hold a copy of the pool's metadata (the copies <see cref="IsQuorate" /> counts).</summary>
    public int MetadataDriveCount => _pool.Pool.QuorumHolders;

    /// <summary>Gets the number of the drives that hold a copy of the pool's metadata whose member disk was among the disks given.</summary>
    public int MetadataDrivesPresent => _pool.Pool.QuorumPresent;

    /// <summary>
    ///     Gets the top-level data spaces that did not open, with the reason. Empty for a pool from <see cref="Open(IEnumerable{VirtualDisk})" />,
    ///     which throws instead.
    /// </summary>
    public IReadOnlyList<StorageSpaceFailure> FailedSpaces { get; }

    /// <summary>Gets the pool's id.</summary>
    public Guid Id => _pool.Id;

    /// <summary>Gets the pool's friendly name.</summary>
    public string Name => _pool.Pool.Pool.Layout.Name;

    /// <summary>Gets the number of drives the pool records.</summary>
    public int DriveCount => _pool.Pool.Drives.Count;

    /// <summary>Gets the number of the pool's drives whose member disk was not among the disks given.</summary>
    public int MissingDriveCount => _pool.Pool.Drives.Count(d => d.Disk is null);

    /// <summary>
    ///     Gets whether enough of the drives that hold a copy of the pool's metadata are present for Windows to bring the pool online without a
    ///     witness. A pool that is not quorate is still read.
    /// </summary>
    public bool IsQuorate => _pool.Pool.IsQuorate;

    /// <summary>Gets the pool's top-level data spaces (its virtual disks).</summary>
    public IReadOnlyList<StorageSpace> Spaces { get; }

    /// <summary>Opens the pool that most of <paramref name="disks" /> belong to.</summary>
    /// <param name="disks">Disks that may be pool members; disks that are not are ignored.</param>
    /// <returns>The pool.</returns>
    /// <exception cref="InvalidDataException">None of the disks is a member, or the pool's metadata cannot be read.</exception>
    /// <exception cref="IOException">A member disk or a space cannot be read.</exception>
    public static StorageSpacesPool Open(IEnumerable<VirtualDisk> disks)
    {
        ArgumentNullException.ThrowIfNull(disks);
        var given = disks.ToList();
        var members = OpenedPool.FindMembers(given);
        var ids = OpenedPool.PoolIds(members);

        if (ids.Count > 0)
        {
            return OpenCore(members, ids[0], given);
        }

        throw new InvalidDataException("None of the disks is a Storage Spaces pool member.");
    }

    /// <summary>Opens the pool with id <paramref name="poolId" /> from those of <paramref name="disks" /> that belong to it.</summary>
    /// <param name="disks">Disks that may be pool members; disks that are not, or belong to another pool, are ignored.</param>
    /// <param name="poolId">The pool's id.</param>
    /// <returns>The pool.</returns>
    /// <exception cref="InvalidDataException">None of the disks is a member of the pool, or the pool's metadata cannot be read.</exception>
    /// <exception cref="IOException">A member disk or a space cannot be read.</exception>
    public static StorageSpacesPool Open(IEnumerable<VirtualDisk> disks, Guid poolId)
    {
        ArgumentNullException.ThrowIfNull(disks);
        var given = disks.ToList();
        return OpenCore(OpenedPool.FindMembers(given), poolId, given);
    }

    /// <summary>Opens a pool; damaged metadata the reader rejects with another exception type is reported as <see cref="InvalidDataException" />.</summary>
    private static StorageSpacesPool OpenCore(List<(int Index, PoolDisk Disk)> members, Guid poolId, IReadOnlyList<VirtualDisk> disks)
    {
        try
        {
            return new StorageSpacesPool(OpenedPool.Open(members, poolId, false), disks);
        }
        catch (Exception e) when (OpenedPool.IsDataError(e) && e is not InvalidDataException and not IOException)
        {
            throw new InvalidDataException($"Pool {poolId} cannot be read: {e.Message}", e);
        }
    }

    /// <summary>
    ///     Opens every pool that <paramref name="disks" /> belong to. A pool that cannot be read is left out, and so is a space of an opened
    ///     pool that cannot be read; <see cref="Open(IEnumerable{VirtualDisk}, Guid)" /> reports why.
    /// </summary>
    /// <param name="disks">Disks that may be pool members; disks that are not are ignored.</param>
    /// <returns>The pools, the one most disks belong to first.</returns>
    public static IReadOnlyList<StorageSpacesPool> OpenAll(IEnumerable<VirtualDisk> disks)
    {
        ArgumentNullException.ThrowIfNull(disks);
        var given = disks.ToList();
        return StorageSpacesDiscoveryScope.Discover(given).Where(p => p.Pool is not null).Select(p => new StorageSpacesPool(p.Pool!, given)).ToArray();
    }

    /// <summary>
    ///     Opens a scope in which <see cref="Discover" />, <see cref="OpenAll" /> and a <see cref="VolumeManager" />'s Storage Spaces scan of
    ///     exactly <paramref name="disks" /> (the same objects, in the same order) open the pools once and share them, instead of each opening
    ///     them again. Dispose it to end the sharing.
    /// </summary>
    /// <param name="disks">The disks, in the order they are given to the volume manager and to <see cref="Discover" />.</param>
    /// <returns>The scope.</returns>
    public static StorageSpacesDiscoveryScope ShareDiscovery(IEnumerable<VirtualDisk> disks)
    {
        ArgumentNullException.ThrowIfNull(disks);
        return new StorageSpacesDiscoveryScope([.. disks]);
    }

    /// <summary>
    ///     Finds every pool that <paramref name="disks" /> belong to and opens each, reporting a pool that does not open with the reason instead
    ///     of leaving it out. A space of an opened pool that does not open is in that pool's <see cref="FailedSpaces" />.
    /// </summary>
    /// <param name="disks">Disks that may be pool members; disks that are not, or that cannot be read as members, are ignored.</param>
    /// <returns>One entry per pool id found, the pool most disks belong to first.</returns>
    public static IReadOnlyList<StorageSpacesPoolDiscovery> Discover(IEnumerable<VirtualDisk> disks)
    {
        ArgumentNullException.ThrowIfNull(disks);
        var given = disks.ToList();
        return StorageSpacesDiscoveryScope.Discover(given)
                                          .Select(p => new StorageSpacesPoolDiscovery(p.Id, p.MemberIndexes, p.Pool is null ? null : new StorageSpacesPool(p.Pool, given),
                                              p.Error))
                                          .ToArray();
    }

    /// <summary>The disk given for a drive, found through the member disk the reader matched to it.</summary>
    private static VirtualDisk? DiskOf(OpenedPool pool, PoolDrive drive, IReadOnlyList<VirtualDisk> disks)
    {
        foreach (var (index, disk) in pool.Members)
        {
            if (ReferenceEquals(disk, drive.Disk))
            {
                return disks[index];
            }
        }

        return null;
    }

    /// <inheritdoc />
    public override string ToString() => $"{Name} ({Id})";
}