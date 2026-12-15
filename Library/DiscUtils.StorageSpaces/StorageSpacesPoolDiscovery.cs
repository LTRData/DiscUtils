using System.Diagnostics.CodeAnalysis;

namespace DiscUtils.StorageSpaces;

/// <summary>
///     A pool found among the disks given to <see cref="StorageSpacesPool.Discover" />: its id, the disks that are its members, and the opened
///     pool or the reason it did not open.
/// </summary>
public sealed class StorageSpacesPoolDiscovery
{
    private readonly StorageSpacesPool? _pool;

    internal StorageSpacesPoolDiscovery(Guid poolId, IReadOnlyList<int> memberIndexes, StorageSpacesPool? pool, Exception? error)
    {
        PoolId = poolId;
        MemberIndexes = memberIndexes;
        _pool = pool;
        Error = error;
    }

    /// <summary>Gets the pool's id, as its members' drive headers carry it.</summary>
    public Guid PoolId { get; }

    /// <summary>Gets the positions, among the disks given, of the disks that are members of this pool, ascending.</summary>
    public IReadOnlyList<int> MemberIndexes { get; }

    /// <summary>Gets why the pool did not open; null when it opened.</summary>
    public Exception? Error { get; }

    /// <summary>Gets the opened pool.</summary>
    /// <param name="pool">The pool; null when it did not open (see <see cref="Error" />).</param>
    /// <returns>Whether the pool opened.</returns>
    public bool TryGetPool([NotNullWhen(true)] out StorageSpacesPool? pool)
    {
        pool = _pool;
        return pool is not null;
    }

    /// <inheritdoc />
    public override string ToString() => _pool is not null ? _pool.ToString() : $"{PoolId}: {Error?.Message}";
}