using DiscUtils.StorageSpaces.Disks;
using DiscUtils.StorageSpaces.Records;
#if !NET8_0_OR_GREATER
using DiscUtils.StorageSpaces.Compat;
#endif

namespace DiscUtils.StorageSpaces.Volumes.Internal;

/// <summary>
///     A pool opened for DiscUtils: the reader's pool, the lock that serialises every read of its member disks, and its top-level data spaces.
///     The member disks stay the caller's and must stay open while the pool is used.
/// </summary>
internal sealed class OpenedPool
{
    private readonly List<(SpaceRecord Space, Exception Error)> _failures = new List<(SpaceRecord Space, Exception Error)>();
    private readonly List<OpenedSpace> _spaces = new List<OpenedSpace>();

    private OpenedPool(StoragePool pool, List<(int Index, PoolDisk Disk)> members)
    {
        Pool = pool;
        Members = members;
    }

    /// <summary>The reader's pool.</summary>
    public StoragePool Pool { get; }

    /// <summary>The pool's member disks, each with its position among the disks the pool was opened from.</summary>
    public IReadOnlyList<(int Index, PoolDisk Disk)> Members { get; }

    /// <summary>The top-level data spaces that did not open (only when failed spaces were skipped), with the error.</summary>
    public IReadOnlyList<(SpaceRecord Space, Exception Error)> Failures => _failures;

    /// <summary>
    ///     Serialises reads: the reader is not thread-safe and moves the positions of the member disks' content streams, which every space of
    ///     the pool shares.
    /// </summary>
    public Lock Sync { get; } = new Lock();

    /// <summary>The pool id.</summary>
    public Guid Id => Pool.Pool.Layout.PoolId;

    /// <summary>The top-level data spaces that opened, in record order.</summary>
    public IReadOnlyList<OpenedSpace> Spaces => _spaces;

    /// <summary>
    ///     Whether an exception is one the reader raises for damaged, truncated or unsupported pool data, or for an unreadable member disk:
    ///     <list type="bullet">
    ///         <item><see cref="InvalidDataException" />: no pool or store copy opens, a record does not decode;</item>
    ///         <item><see cref="IOException" /> (with <see cref="EndOfStreamException" />): a member read fails, a column has no readable copy;</item>
    ///         <item><see cref="ArithmeticException" />: checked arithmetic on stored offsets and sizes overflows, or a stored size of 0 divides;</item>
    ///         <item><see cref="NotSupportedException" />: an extent or tier layout the reader does not know;</item>
    ///         <item>
    ///             <see cref="ArgumentException" /> other than <see cref="ArgumentNullException" />: stored values the reader passes on as
    ///             arguments (a record version without a generated table, a parity geometry or sector size <c>StripeCode</c> rejects, two
    ///             DRIVE records with one id).
    ///         </item>
    ///     </list>
    ///     Anything else (a null argument, an invalid operation, an access violation) is a bug or the caller's, and is not contained.
    /// </summary>
    public static bool IsDataError(Exception exception) => exception is InvalidDataException or IOException or ArithmeticException or NotSupportedException
                                                           || (exception is ArgumentException && exception is not ArgumentNullException);

    /// <summary>
    ///     The pool members among <paramref name="disks" />, each labelled with its position. A disk that cannot be probed (<see cref="IsDataError" />)
    ///     is not a member.
    /// </summary>
    public static List<(int Index, PoolDisk Disk)> FindMembers(IEnumerable<VirtualDisk> disks)
    {
        ArgumentNullException.ThrowIfNull(disks);
        var members = new List<(int Index, PoolDisk Disk)>();
        var index = 0;

        foreach (var disk in disks)
        {
            try
            {
                if (PoolDisk.TryOpen(disk, out var member))
                {
                    members.Add((index, member));
                }
            }
            catch (Exception e) when (IsDataError(e))
            {
                // Not readable as a member; the volume manager shows its partitions as they are.
            }

            index++;
        }

        return members;
    }

    /// <summary>The pool ids of <paramref name="members" />, the one most members belong to first (the reader's choice), then by first member.</summary>
    public static List<Guid> PoolIds(List<(int Index, PoolDisk Disk)> members) =>
        members.GroupBy(m => m.Disk.Header.Layout.PoolId)
               .OrderByDescending(g => g.Count())
               .ThenBy(g => g.First().Index)
               .Select(g => g.Key)
               .ToList();

    /// <summary>
    ///     Opens pool <paramref name="poolId" /> from its members and each of its top-level data spaces. With
    ///     <paramref name="skipFailedSpaces" />, a space that does not open (<see cref="IsDataError" />) is left out; otherwise its exception
    ///     propagates.
    /// </summary>
    /// <exception cref="InvalidDataException">The pool does not open.</exception>
    public static OpenedPool Open(List<(int Index, PoolDisk Disk)> members, Guid poolId, bool skipFailedSpaces)
    {
        var own = members.Where(m => m.Disk.Header.Layout.PoolId == poolId).ToList();
        var pool = new OpenedPool(StoragePool.Open(own, poolId), own);

        lock (pool.Sync)
        {
            foreach (var space in pool.Pool.VirtualDisks)
            {
                try
                {
                    pool._spaces.Add(OpenedSpace.Create(pool, space));
                }
                catch (Exception e) when (skipFailedSpaces && IsDataError(e))
                {
                    // The space's reader or its overlays do not open; the pool's other spaces still map.
                    pool._failures.Add((space, e));
                }
            }
        }

        return pool;
    }

    /// <summary>
    ///     Every pool id among the members in <paramref name="disks" /> (the order of <see cref="PoolIds" />), with the positions of its member
    ///     disks and the pool opened with its failed spaces skipped, or the error (<see cref="IsDataError" />) that kept it from opening.
    /// </summary>
    public static List<(Guid Id, List<int> MemberIndexes, OpenedPool? Pool, Exception? Error)> Discover(IEnumerable<VirtualDisk> disks)
    {
        var members = FindMembers(disks);
        var pools = new List<(Guid, List<int>, OpenedPool?, Exception?)>();

        foreach (var id in PoolIds(members))
        {
            var indexes = members.Where(m => m.Disk.Header.Layout.PoolId == id).Select(m => m.Index).ToList();

            try
            {
                pools.Add((id, indexes, Open(members, id, true), null));
            }
            catch (Exception e) when (IsDataError(e))
            {
                // This pool does not open; the others still do.
                pools.Add((id, indexes, null, e));
            }
        }

        return pools;
    }
}