using System.Diagnostics.CodeAnalysis;
using DiscUtils.StorageSpaces.Disks;
using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Layout;
using DiscUtils.StorageSpaces.Overlays;
using DiscUtils.StorageSpaces.Records;
using DiscUtils.StorageSpaces.Store;
using DiscUtils.StorageSpaces.Store.Internal;
#if !NET8_0_OR_GREATER
using DiscUtils.StorageSpaces.Compat;
#endif

namespace DiscUtils.StorageSpaces;

/// <summary>
///     A Storage Spaces pool opened read-only from its member disks: the pool store (copy selection as Windows does when it loads the store), its records,
///     and the spaces as streams.
/// </summary>
internal sealed class StoragePool
{
    // Config stores by owning space record id (null: the store did not load). A pool is opened read-only from fixed members, so a
    // store loads the same every time; children without a slot share their parent's, which was reloaded per child before.
    private readonly Dictionary<uint, SpaceConfig?> _configs = new Dictionary<uint, SpaceConfig?>();
    private readonly Dictionary<uint, PoolDrive> _drivesById;
    private readonly ILogger _logger;

    private StoragePool(MetadataStore store, PoolRecord pool, List<PoolDrive> drives, List<SpaceRecord> spaces, List<ExtentRecord> extents,
        List<TierRecord> tiers, MetadataRecord? metadata, ILogger logger)
    {
        Store = store;
        Pool = pool;
        Drives = drives;
        SpaceRecords = spaces;
        Extents = extents;
        Tiers = tiers;
        Metadata = metadata;
        _logger = logger;
        _drivesById = drives.ToDictionary(d => d.Record.RecordId);
    }

    /// <summary>The loaded copy of the pool store.</summary>
    public MetadataStore Store { get; }

    /// <summary>The pool record.</summary>
    public PoolRecord Pool { get; }

    /// <summary>The drives of the pool, with their member disk when it was given.</summary>
    public IReadOnlyList<PoolDrive> Drives { get; }

    /// <summary>Every space record: virtual disks, the config space and child spaces.</summary>
    public IReadOnlyList<SpaceRecord> SpaceRecords { get; }

    /// <summary>Every extent record.</summary>
    public IReadOnlyList<ExtentRecord> Extents { get; }

    /// <summary>The tier records.</summary>
    public IReadOnlyList<TierRecord> Tiers { get; }

    /// <summary>The metadata record (config version 11 and later), if any.</summary>
    public MetadataRecord? Metadata { get; }

    /// <summary>The top-level data spaces (the virtual disks).</summary>
    public IEnumerable<SpaceRecord> VirtualDisks => SpaceRecords.Where(s => s.Layout.Usage == SpaceUsage.Data && s.Layout.ParentId == 0);

    /// <summary>Drives whose DRIVE record says they hold a store copy (<see cref="HoldsStoreCopy" />): N of the quorum rule.</summary>
    public int QuorumHolders => Drives.Count(d => HoldsStoreCopy(d.Record.Layout));

    /// <summary>Store-holding drives whose member disk was given.</summary>
    public int QuorumPresent => Drives.Count(d => HoldsStoreCopy(d.Record.Layout) && d.Disk is not null);

    /// <summary>
    ///     Windows' quorum rule for the metadata store: with N holders, the tolerance T is 2 when N &gt; 6 else 1 when
    ///     any space has a nested fault domain (as the pool's allocator sets it), else 0 (a default assumed, not confirmed by a fixture).
    ///     Quorate when N is 0, when present ≥ min(N, N / 2 + T + 1), or when N is 2 and one is present. A pool that is not quorate still
    ///     reads here; Windows would need a witness.
    /// </summary>
    public bool IsQuorate
    {
        get
        {
            var n = QuorumHolders;
            var present = QuorumPresent;
            var t = SpaceRecords.Any(s => SpaceRecord.NestedFaultDomainType(s.Layout) != FaultDomainType.None) ? n > 6 ? 2 : 1 : 0;
            return n == 0 || present >= Math.Min(n, (n / 2) + t + 1) || (n == 2 && present >= 1);
        }
    }

    /// <summary>The pool's config space (usage 1), which holds the space config stores.</summary>
    public SpaceRecord? ConfigSpace => SpaceRecords.FirstOrDefault(s => s.Layout.Usage == SpaceUsage.Configuration);

    /// <summary>
    ///     Opens the pool that most of <paramref name="disks" /> belong to (or <paramref name="poolId" />). Disks that are not members are
    ///     ignored. The disks must stay open while the pool is used.
    /// </summary>
    /// <exception cref="InvalidDataException">No pool can be opened from the disks; the message says why.</exception>
    public static StoragePool Open(IReadOnlyList<VirtualDisk> disks, Guid? poolId = null, ILogger<StoragePool>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(disks);
        var log = logger ?? (ILogger)NullLogger.Instance;

        if (TryOpenCore(FindMembers(disks, log), poolId, log, out var pool, out var error))
        {
            return pool;
        }

        throw new InvalidDataException(error);
    }

    /// <summary>
    ///     Opens a pool as <see cref="Open(IReadOnlyList{VirtualDisk}, Guid?, ILogger{StoragePool}?)" /> does; false (with the reason logged) when no pool can be opened from the
    ///     disks.
    /// </summary>
    public static bool TryOpen(IReadOnlyList<VirtualDisk> disks, [NotNullWhen(true)] out StoragePool? pool, Guid? poolId = null, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(disks);
        logger ??= NullLogger.Instance;

        if (TryOpenCore(FindMembers(disks, logger), poolId, logger, out pool, out var error))
        {
            return true;
        }

        Log.OpenFailed(logger, error);
        return false;
    }

    /// <summary>
    ///     Opens pool <paramref name="poolId" /> from members already found (the volume factory probes each disk once and opens every
    ///     pool). <paramref name="members" /> pairs each member with a label for the log.
    /// </summary>
    /// <exception cref="InvalidDataException">The pool cannot be opened from the members; the message says why.</exception>
    internal static StoragePool Open(IReadOnlyList<(int Index, PoolDisk Disk)> members, Guid poolId, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(members);
        logger ??= NullLogger.Instance;

        if (TryOpenCore([.. members], poolId, logger, out var pool, out var error))
        {
            return pool;
        }

        throw new InvalidDataException(error);
    }

    private static List<(int Index, PoolDisk Disk)> FindMembers(IReadOnlyList<VirtualDisk> disks, ILogger log)
    {
        var members = new List<(int Index, PoolDisk Disk)>();

        for (var i = 0; i < disks.Count; i++)
        {
            if (PoolDisk.TryOpen(disks[i], out var disk))
            {
                Log.Member(log, i, disk.Header.Layout.PoolId, disk.Header.Layout.DriveId, disk.Header.Version, disk.PartitionOffset);
                members.Add((i, disk));
            }
            else
            {
                Log.NotMember(log, i);
            }
        }

        return members;
    }

    private static bool TryOpenCore(List<(int Index, PoolDisk Disk)> members, Guid? poolId, ILogger log, [NotNullWhen(true)] out StoragePool? result, [NotNullWhen(false)] out string? error)
    {
        result = null;
        var chosen = poolId ?? members.GroupBy(m => m.Disk.Header.Layout.PoolId).OrderByDescending(g => g.Count()).Select(g => (Guid?)g.Key).FirstOrDefault();

        if (chosen is not { } selected)
        {
            error = "None of the disks is a Storage Spaces pool member.";
            return false;
        }

        foreach (var (index, disk) in members.Where(m => m.Disk.Header.Layout.PoolId != selected))
        {
            Log.OtherPool(log, index, disk.Header.Layout.PoolId, selected);
        }

        members.RemoveAll(m => m.Disk.Header.Layout.PoolId != selected);
        var copies = members.Where(m => m.Disk.Header.HoldsStoreCopy)
                            .Select(m => new StoreCopy(m.Index, m.Disk.Stream, m.Disk.StorePosition));

        if (!StoreLoader.TryLoad(copies, selected, log, out var store))
        {
            error = $"No copy of pool {selected}'s store loads.";
            return false;
        }

        PoolRecord? pool = null;
        var drives = new List<DriveRecord>();
        var spaces = new List<SpaceRecord>();
        var extents = new List<ExtentRecord>();
        var tiers = new List<TierRecord>();
        MetadataRecord? metadata = null;

        foreach (var record in store.Records)
        {
            var ok = record.Type switch
            {
                RecordType.Pool => PoolRecord.TryCreate(record, out pool),
                RecordType.Drive => Add(DriveRecord.TryCreate(record, out var d), d, drives),
                RecordType.Space => Add(SpaceRecord.TryCreate(record, out var s), s, spaces),
                RecordType.Extent => Add(ExtentRecord.TryCreate(record, out var e), e, extents),
                RecordType.Tier => Add(TierRecord.TryCreate(record, out var t), t, tiers),
                RecordType.Metadata => MetadataRecord.TryCreate(record, out metadata),
                _ => false
            };

            if (!ok)
            {
                error = $"Record {record.BlockRecordId} ({record.Type} version {record.Version}, {record.Body.Length} body bytes) does not decode.";
                return false;
            }
        }

        if (pool is null)
        {
            error = "The pool store has no pool record.";
            return false;
        }

        var poolDrives = drives.Select(d =>
        {
            var disk = members.Select(m => m.Disk).FirstOrDefault(m => m.Header.Layout.DriveId == d.Layout.PhysicalDiskId);

            if (disk is null)
            {
                Log.DriveMissing(log, d.RecordId, d.Layout.PhysicalDiskId);
            }

            return new PoolDrive(d, disk, disk?.DataRegions(d.Layout, store.Header) ?? []);
        }).ToList();

        result = new StoragePool(store, pool, poolDrives, spaces, extents, tiers, metadata, log);

        if (!result.IsQuorate)
        {
            Log.NotQuorate(log, result.QuorumPresent, result.QuorumHolders);
        }

        error = null;
        return true;
    }

    private static bool Add<T>(bool ok, T? item, List<T> list) where T : class
    {
        if (ok)
        {
            list.Add(item!);
        }

        return ok;
    }

    /// <summary>
    ///     Whether a drive holds a copy of the pool store: <see cref="DriveFlags.HoldsStoreCopy" />, which versions 1 and 2 do not store because
    ///     every drive of theirs holds one (Windows' drive record decoder sets the bit for them).
    /// </summary>
    public static bool HoldsStoreCopy(DriveLayout drive) =>
        drive switch
        {
            IDriveLayoutV1To2 => true,
            IDriveLayoutSinceV3 v => v.Flags.HasFlag(DriveFlags.HoldsStoreCopy)
        };

    /// <summary>
    ///     Loads the config store of a space, as Windows loads a space's configuration store: a store at config-space offset
    ///     <c>ConfigSlot &lt;&lt; 22</c>, one copy per copy of the config space, whose header GUID is the space's; its size is its header's
    ///     (the Windows Server 2028 preview, build 29706, makes stores of several 4 MiB slots). A child space without a slot uses its parent's store. Fails when no slot is found,
    ///     the store is split over two slot runs, or no copy loads. Each owning space's store is loaded once and kept, loaded or not.
    /// </summary>
    public bool TryLoadSpaceConfig(SpaceRecord space, [NotNullWhen(true)] out SpaceConfig? config)
    {
        ArgumentNullException.ThrowIfNull(space);
        config = null;
        // A child space with a slot has its own store (WIN2025 fixtures); one without uses its parent's.
        var owner = space;

        while (owner.Layout.ConfigSlot == uint.MaxValue && owner.Layout.ParentId != 0 && TryGetSpace(owner.Layout.ParentId, out var parent))
        {
            owner = parent;
        }

        lock (_configs)
        {
            if (!_configs.TryGetValue(owner.RecordId, out config))
            {
                _configs[owner.RecordId] = config = LoadConfig(owner);
            }
        }

        return config is not null;
    }

    /// <summary>Loads the config store of <paramref name="owner" />, a space with its own slot (see <see cref="TryLoadSpaceConfig" />).</summary>
    private SpaceConfig? LoadConfig(SpaceRecord owner)
    {
        var o = owner.Layout;

        if (o.ConfigSlot == uint.MaxValue || o.Usage is SpaceUsage.Configuration or SpaceUsage.Simple || ConfigSpace is not { } configSpace)
        {
            return null;
        }

        // Build 29706: a store spans ConfigSlotCount slots and may continue in a second run; how the two runs join is not known yet.
        if (SpaceRecord.SecondConfigRun(o) is { Slot: not uint.MaxValue } second)
        {
            Log.ConfigStoreSplit(_logger, o.Name, o.ConfigSlot, SpaceRecord.ConfigSlotCount(o), second.Slot, second.Count);
            return null;
        }

        var offset = (long)o.ConfigSlot << 22;
        // One candidate per copy of the config space whose extent for the store's slab is on a present drive.
        var copies = new List<StoreCopy>();

        for (var copy = 0; copy < configSpace.Layout.Copies; copy++)
        {
            var stream = new SpaceStream(this, configSpace, _logger, null, copy);
            var (column, _, _, slabStart) = stream.Layout.Map((ulong)offset);

            if (stream.Layout.TryGetExtent(column, (uint)copy, slabStart, out var extent, out _)
                && TryGetDrive(extent.Layout.DriveId, out var drive) && drive.Disk is not null)
            {
                copies.Add(new StoreCopy(copy, stream, offset));
            }
        }

        if (!StoreLoader.TryLoad(copies, o.VirtualDiskId, _logger, out var store))
        {
            return null;
        }

        var columns = new List<ColumnRecord>();
        MetadataRecord? metadata = null;

        foreach (var record in store.Records)
        {
            var ok = record.Type switch
            {
                RecordType.Column => Add(ColumnRecord.TryCreate(record, out var c), c, columns),
                RecordType.Metadata => MetadataRecord.TryCreate(record, out metadata),
                _ => false
            };

            if (!ok)
            {
                return null;
            }
        }

        return new SpaceConfig(owner, store, columns, metadata);
    }

    /// <summary>The drive with a record id, if the pool has it.</summary>
    public bool TryGetDrive(uint recordId, [NotNullWhen(true)] out PoolDrive? drive) => _drivesById.TryGetValue(recordId, out drive);

    /// <summary>The space record with a record id.</summary>
    public bool TryGetSpace(uint recordId, [NotNullWhen(true)] out SpaceRecord? space)
    {
        space = SpaceRecords.FirstOrDefault(s => s.RecordId == recordId);
        return space is not null;
    }

    /// <summary>
    ///     Opens a space for reading. Its config store, when it loads, supplies the column states: copies that are not
    ///     <see cref="ColumnState.Active" /> are not read.
    /// </summary>
    public SpaceStream OpenSpace(SpaceRecord space)
    {
        ArgumentNullException.ThrowIfNull(space);

        if (!TryLoadSpaceConfig(space, out var config) && space.Layout.Usage != SpaceUsage.Configuration)
        {
            Log.NoSpaceConfig(_logger, space.Layout.Name);
        }

        if (space.Layout.ParentId != 0)
        {
            return new SpaceStream(this, space, _logger, config, -1);
        }

        var validData = LoadValidData(space);
        var (cache, cacheSource) = LoadCache(space);

        // The legacy journal child (usage 3) can be both the dirty-region table and the journal: it is opened once for both.
        var dirtyChild = Child(space, SpaceUsage.DirtyRegionTracking) ?? Child(space, SpaceUsage.Journal);
        var journalChild = Child(space, SpaceUsage.CacheLog) ?? Child(space, SpaceUsage.Journal);
        var journalStream = journalChild is null ? null : OpenSpace(journalChild);
        var stream = new SpaceStream(this, space, _logger, config, -1)
        {
            ValidData = validData,
            Cache = cache,
            CacheSource = cacheSource,
            DirtyRegions = LoadDirtyRegions(space, dirtyChild, dirtyChild == journalChild ? journalStream : null)
        };

        if (journalChild is not null && journalStream is not null
                                     && LoadJournal(space, journalChild, journalStream, stream.Layout, validData is not null) is { } journal)
        {
            stream.Journal = journal;
            stream.JournalSource = journalStream;
        }

        return stream;
    }

    /// <summary>
    ///     The dirty-region table of a top-level space (usage 6, or the legacy journal child 3); informational for a reader. <paramref name="shared" />
    ///     is the child's stream when the journal also reads it (left open), else the child is opened here.
    /// </summary>
    private DirtyRegionTable? LoadDirtyRegions(SpaceRecord space, SpaceRecord? child, SpaceStream? shared)
    {
        if (child is null)
        {
            return null;
        }

        var stream = shared ?? OpenSpace(child);

        try
        {
            if (!DirtyRegionTable.TryLoad(stream, Pool, _logger, out var table))
            {
                Log.OverlayNotLoaded(_logger, space.Layout.Name, child.Layout.Usage);
                return null;
            }

            return table;
        }
        finally
        {
            if (shared is null)
            {
                stream.Dispose();
            }
        }
    }

    /// <summary>
    ///     The journal of a top-level space (usage 5, or the legacy journal child 3), replayed over its home data from <paramref name="stream" />, the
    ///     child's stream; one that does not load is logged, its stream disposed, and the space reads its home data.
    /// </summary>
    private JournalOverlay? LoadJournal(SpaceRecord space, SpaceRecord child, SpaceStream stream, SpaceMap layout, bool hasValidDataTable)
    {
        // The overlay reads logged writes from the child on every Apply, so the child stream stays open with the parent's.
        if (!JournalOverlay.TryLoad(stream, layout, Pool.Layout.LogicalSectorSize, hasValidDataTable, _logger, out var journal))
        {
            Log.OverlayNotLoaded(_logger, space.Layout.Name, child.Layout.Usage);
            stream.Dispose();
            return null;
        }

        if (!journal.IsClean)
        {
            Log.JournalReplayed(_logger, space.Layout.Name, journal.Segments);
        }

        return journal;
    }

    private SpaceRecord? Child(SpaceRecord parent, SpaceUsage usage) => SpaceRecords.FirstOrDefault(s => s.Layout.ParentId == parent.RecordId && s.Layout.Usage == usage);

    /// <summary>
    ///     The VDT of a top-level space, with the tier regions that are not parity forced valid (as Windows applies the tiers when it opens the VDT). A VDT child that
    ///     does not load is logged and the space reads without it.
    /// </summary>
    private ValidDataTable? LoadValidData(SpaceRecord space)
    {
        if (Child(space, SpaceUsage.ValidDataTracking) is not { } child)
        {
            return null;
        }

        using var stream = OpenSpace(child);

        if (!ValidDataTable.TryLoad(stream, Pool, space, _logger, out var table))
        {
            Log.OverlayNotLoaded(_logger, space.Layout.Name, child.Layout.Usage);
            return null;
        }

        foreach (var tier in Tiers)
        {
            // A version 1 tier takes the space's resiliency (as when Windows attaches a space's tiers).
            var resiliency = tier.Layout switch
            {
                TierLayoutV1 => space.Layout.ResiliencyType,
                ITierLayoutSinceV2 t => t.ResiliencyType
            };

            if (!TierRecord.TryGetSpaceId(tier.Layout, SpaceRecords, out var spaceId) || spaceId != space.RecordId || resiliency == ResiliencyType.Parity)
            {
                continue;
            }

            foreach (var region in tier.Layout.Regions)
            {
                table.ForceValid(region.Start, region.Length);
            }
        }

        return table;
    }

    /// <summary>
    ///     The write-back cache of a top-level space and the child stream it reads its lines from; one that does not load is logged and the space
    ///     reads without it.
    /// </summary>
    private (WriteBackCache? Cache, SpaceStream? Source) LoadCache(SpaceRecord space)
    {
        if (Child(space, SpaceUsage.CacheLines) is not { } child)
        {
            return (null, null);
        }

        // The cache reads its lines from the child on every Apply, so the child stream stays open with the parent's.
        var stream = OpenSpace(child);

        if (!WriteBackCache.TryLoad(stream, Pool, space, _logger, out var cache))
        {
            Log.OverlayNotLoaded(_logger, space.Layout.Name, child.Layout.Usage);
            stream.Dispose();
            return (null, null);
        }

        if (!cache.IsClean)
        {
            Log.CacheDirty(_logger, space.Layout.Name, cache.LineCount);
        }

        return (cache, stream);
    }
}