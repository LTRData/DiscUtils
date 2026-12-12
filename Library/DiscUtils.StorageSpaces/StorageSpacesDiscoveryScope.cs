using System.Runtime.CompilerServices;
#if !NET8_0_OR_GREATER
using DiscUtils.StorageSpaces.Compat;
#endif
using DiscUtils.StorageSpaces.Volumes.Internal;

namespace DiscUtils.StorageSpaces;

/// <summary>
///     Shares one opening of the pools among a fixed set of disks while it is open (<see cref="StorageSpacesPool.ShareDiscovery" />).
/// </summary>
/// <remarks>
///     <para>
///         While the scope is open, <see cref="StorageSpacesPool.Discover" />, <see cref="StorageSpacesPool.OpenAll" /> and the Storage Spaces
///         scan of a <see cref="VolumeManager" /> (<see cref="VolumeManager.GetLogicalVolumes" />), when given exactly the scope's disk objects in
///         the same order, use one opening of the pools: the first of them opens the pools, the others reuse what it found. Any other set of
///         disks opens its pools as without the scope.
///     </para>
///     <para>
///         The pools are read-only views of the member disks, which stay the caller's; sharing them changes no result. Disposing the scope
///         ends the sharing; pools and volumes already handed out stay usable while the member disks are open. The scope is found through its
///         first disk and holds no strong reference from a static: a scope that is never disposed is collected with its disks.
///     </para>
/// </remarks>
public sealed class StorageSpacesDiscoveryScope : IDisposable
{
    private static readonly ConditionalWeakTable<VirtualDisk, StorageSpacesDiscoveryScope> Scopes = new ConditionalWeakTable<VirtualDisk, StorageSpacesDiscoveryScope>();

    private readonly VirtualDisk[] _disks;
    private readonly Lock _sync = new Lock();
    private List<(Guid Id, List<int> MemberIndexes, OpenedPool? Pool, Exception? Error)>? _found;

    internal StorageSpacesDiscoveryScope(VirtualDisk[] disks)
    {
        _disks = disks;

        if (disks.Length == 0)
        {
            return;
        }

        lock (Scopes)
        {
            // A later scope over the same first disk replaces an earlier one.
            Scopes.Remove(disks[0]);
            Scopes.Add(disks[0], this);
        }
    }

    /// <summary>The number of times the scope's disks have been searched for pools (0 or 1; for tests).</summary>
    internal int DiscoveryCount { get; private set; }

    /// <summary>Ends the sharing.</summary>
    public void Dispose()
    {
        if (_disks.Length == 0)
        {
            return;
        }

        lock (Scopes)
        {
            if (Scopes.TryGetValue(_disks[0], out var current) && ReferenceEquals(current, this))
            {
                Scopes.Remove(_disks[0]);
            }
        }
    }

    /// <summary>
    ///     The pools among <paramref name="disks" /> (<see cref="OpenedPool.Discover" />): those of an open scope over exactly these disk
    ///     objects, found once, else found now. The list is shared and must not be changed.
    /// </summary>
    internal static List<(Guid Id, List<int> MemberIndexes, OpenedPool? Pool, Exception? Error)> Discover(IReadOnlyList<VirtualDisk> disks)
    {
        StorageSpacesDiscoveryScope? scope = null;

        if (disks.Count > 0)
        {
            lock (Scopes)
            {
                if (Scopes.TryGetValue(disks[0], out var found) && found.Matches(disks))
                {
                    scope = found;
                }
            }
        }

        if (scope is null)
        {
            return OpenedPool.Discover(disks);
        }

        lock (scope._sync)
        {
            if (scope._found is null)
            {
                scope._found = OpenedPool.Discover(disks);
                scope.DiscoveryCount++;
            }

            return scope._found;
        }
    }

    private bool Matches(IReadOnlyList<VirtualDisk> disks)
    {
        if (disks.Count != _disks.Length)
        {
            return false;
        }

        for (var i = 0; i < _disks.Length; i++)
        {
            if (!ReferenceEquals(disks[i], _disks[i]))
            {
                return false;
            }
        }

        return true;
    }
}