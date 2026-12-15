using DiscUtils.Partitions;
using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Records;
using DiscUtils.Streams;

namespace DiscUtils.StorageSpaces.Volumes.Internal;

/// <summary>
///     A top-level data space of an opened pool: its shared reader, its status and its allocated ranges, worked out once when the pool is
///     opened. Each <see cref="Open" /> returns an independent view.
/// </summary>
internal sealed class OpenedSpace
{
    private readonly Lock _partitionsSync = new Lock();
    private readonly SpaceStream _stream;
    private List<(PartitionInfo Partition, long Offset, long Length)>? _partitions;
    private bool _partitionsRead;

    private OpenedSpace(OpenedPool pool, SpaceStream stream, LogicalVolumeStatus status, StorageSpaceCopyFaults faults, StorageSpaceCopyFaults overlayFaults, StreamExtent[] extents,
        long allocatedLength)
    {
        Pool = pool;
        _stream = stream;
        Status = status;
        CopyFaults = faults;
        OverlayCopyFaults = overlayFaults;
        Extents = extents;
        AllocatedLength = allocatedLength;
        Length = stream.Length;

        // The children the space reads through or past (see Create): a journal from the CacheLog child, else from the legacy Journal child,
        // which may instead be the dirty-region table; the write-back cache from the CacheLines child.
        var storage = pool.Pool;
        var children = storage.SpaceRecords.Where(s => s.Layout.ParentId == stream.Record.RecordId).ToList();
        var hasCacheLog = children.Any(s => s.Layout.Usage == SpaceUsage.CacheLog);
        var hasLegacyLog = children.Any(s => s.Layout.Usage == SpaceUsage.Journal);
        var hasDirtyRegions = children.Any(s => s.Layout.Usage == SpaceUsage.DirtyRegionTracking);
        var hasCacheChild = children.Any(s => s.Layout.Usage == SpaceUsage.CacheLines);

        JournalState = stream.Journal is { } journal ? journal.IsClean ? StorageSpaceOverlayState.Clean : StorageSpaceOverlayState.Dirty
            : hasCacheLog || (hasLegacyLog && stream.DirtyRegions is null) ? StorageSpaceOverlayState.NotLoaded
            : StorageSpaceOverlayState.None;

        DirtyRegionsState = stream.DirtyRegions is { } table
            ? table.IsEmpty ? StorageSpaceOverlayState.Clean : StorageSpaceOverlayState.Dirty
            : hasDirtyRegions ? StorageSpaceOverlayState.NotLoaded : StorageSpaceOverlayState.None;

        CacheState = stream.Cache is { } cache ? cache.IsClean ? StorageSpaceOverlayState.Clean : StorageSpaceOverlayState.Dirty
            : hasCacheChild ? StorageSpaceOverlayState.NotLoaded
            : StorageSpaceOverlayState.None;

        CachedLines = stream.Cache?.LineCount ?? 0;
        Tiers = storage.Tiers.Where(t => TierRecord.TryGetSpaceId(t.Layout, storage.SpaceRecords, out var spaceId) && spaceId == stream.Record.RecordId)
                       .ToList();
    }

    /// <summary>The pool.</summary>
    public OpenedPool Pool { get; }

    /// <summary>The space record.</summary>
    public SpaceRecord Record => _stream.Record;

    /// <summary>The space's friendly name.</summary>
    public string Name => Record.Layout.Name;

    /// <summary>The space's <c>VirtualDiskId</c>.</summary>
    public Guid Id => Record.Layout.VirtualDiskId;

    /// <summary>The space's resiliency.</summary>
    public ResiliencyType Resiliency => Record.Layout.ResiliencyType;

    /// <summary>Bytes per stripe unit, after applying the default for an unspecified interleave.</summary>
    public uint Interleave => _stream.Layout.Interleave;

    /// <summary>The provisioned size in bytes.</summary>
    public long Length { get; }

    /// <summary>The health, from the extents and drives alone (see <see cref="SpaceHealth" />).</summary>
    public LogicalVolumeStatus Status { get; }

    /// <summary>Why copies of the space's own columns are not read, and whether a journal or cache child did not load (see <see cref="Create" />).</summary>
    public StorageSpaceCopyFaults CopyFaults { get; }

    /// <summary>Why copies of the journal and cache children the space reads through are not read.</summary>
    public StorageSpaceCopyFaults OverlayCopyFaults { get; }

    /// <summary>The allocated ranges, ascending.</summary>
    public IReadOnlyList<StreamExtent> Extents { get; }

    /// <summary>
    ///     The bytes of the space with extents (the slabs allocated), before <see cref="Extents" /> is widened to the whole space for a dirty
    ///     journal or a cache that holds lines.
    /// </summary>
    public long AllocatedLength { get; }

    /// <summary>The state of the space's write journal.</summary>
    public StorageSpaceOverlayState JournalState { get; }

    /// <summary>The state of the space's dirty-region table.</summary>
    public StorageSpaceOverlayState DirtyRegionsState { get; }

    /// <summary>The state of the space's write-back cache.</summary>
    public StorageSpaceOverlayState CacheState { get; }

    /// <summary>The lines the loaded write-back cache holds (0 when none is loaded).</summary>
    public int CachedLines { get; }

    /// <summary>The space's tiers, in record order.</summary>
    public IReadOnlyList<TierRecord> Tiers { get; }

    /// <summary>
    ///     The partitions inside the space, or null if no table was found. Cache only a completed probe.
    ///     If a member read fails, the next request must be able to retry.
    /// </summary>
    public IReadOnlyList<(PartitionInfo Partition, long Offset, long Length)>? Partitions
    {
        get
        {
            lock (_partitionsSync)
            {
                if (!_partitionsRead)
                {
                    _partitions = SpaceVolumes.Partitions(this);
                    _partitionsRead = true;
                }

                return _partitions;
            }
        }
    }

    /// <summary>
    ///     Opens the space's reader and works out its status and extents. Must be called under the pool's lock: it reads the pool's member
    ///     disks.
    /// </summary>
    internal static OpenedSpace Create(OpenedPool pool, SpaceRecord space)
    {
        var storage = pool.Pool;
        var stream = storage.OpenSpace(space);
        var (status, extents, faults) = SpaceHealth.Analyse(storage, stream);
        var overlayFaults = StorageSpaceCopyFaults.None;

        // The children the space reads through at read time: a failed one can fail reads of the space. One whose overlay did not load
        // is read past (the reader reads the home data), which cannot be told from a healthy space without reading it: FailedRedundancy.
        // The reader takes the journal from the CacheLog child, else the legacy Journal child (usage 3), which may instead be the
        // dirty-region table (StoragePool.LoadJournal, LoadDirtyRegions).
        var hasCacheLog = storage.SpaceRecords.Any(s => s.Layout.ParentId == space.RecordId && s.Layout.Usage == SpaceUsage.CacheLog);

        foreach (var child in storage.SpaceRecords.Where(s => s.Layout.ParentId == space.RecordId))
        {
            var loaded = child.Layout.Usage switch
            {
                SpaceUsage.CacheLog => stream.Journal is not null,
                SpaceUsage.Journal => hasCacheLog || stream.Journal is not null || stream.DirtyRegions is not null,
                SpaceUsage.CacheLines => stream.Cache is not null,
                SpaceUsage.ValidDataTracking => stream.ValidData is not null,
                _ => true
            };

            if (!loaded)
            {
                status = SpaceHealth.Worse(status, LogicalVolumeStatus.FailedRedundancy);
                faults |= StorageSpaceCopyFaults.OverlayNotLoaded;
            }

            // Reads go through the loaded journal and cache, which read their child on every read.
            var readThrough = child.Layout.Usage switch
            {
                SpaceUsage.CacheLog => stream.Journal is not null,
                SpaceUsage.Journal => !hasCacheLog && stream.Journal is not null,
                SpaceUsage.CacheLines => stream.Cache is not null,
                _ => false
            };

            if (readThrough)
            {
                // The stream the overlay reads through, when it is this child's (health reads only its layout), else a new one.
                var source = child.Layout.Usage == SpaceUsage.CacheLines ? stream.CacheSource : stream.JournalSource;
                var childStream = source is { } s && ReferenceEquals(s.Record, child) ? s : storage.OpenSpace(child);
                var shared = ReferenceEquals(childStream, source);

                try
                {
                    var childHealth = SpaceHealth.Analyse(storage, childStream);
                    status = SpaceHealth.Worse(status, childHealth.Status);
                    overlayFaults |= childHealth.Faults;
                }
                finally
                {
                    if (!shared)
                    {
                        childStream.Dispose();
                    }
                }
            }
        }

        var allocated = extents.Aggregate(0L, (sum, extent) => checked(sum + extent.Length));

        // Logged writes and even clean cached lines can supply data outside the home extents.
        // Keep missing fixed slabs visible too, so sparse copies encounter any read error.
        if (stream.Journal is { IsClean: false } || stream.Cache is { LineCount: > 0 }
            || (space.Layout.ProvisioningType != ProvisioningType.Thin && allocated != stream.Length))
        {
            extents = stream.Length == 0 ? [] : [new StreamExtent(0, stream.Length)];
        }

        return new OpenedSpace(pool, stream, status, faults, overlayFaults, extents, allocated);
    }

    /// <summary>Opens an independent read-only view of the space.</summary>
    public SparseStream Open() => new SpaceSparseStream(this);

    /// <summary>Reads at a position of the space under the pool's lock (the reader moves the shared member streams).</summary>
    internal int ReadAt(long position, Span<byte> buffer)
    {
        lock (Pool.Sync)
        {
            return _stream.ReadAt((ulong)position, buffer);
        }
    }
}