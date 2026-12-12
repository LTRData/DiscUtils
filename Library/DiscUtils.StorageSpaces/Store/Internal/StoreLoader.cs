using System.Diagnostics.CodeAnalysis;
using DiscUtils.StorageSpaces.Enums;

namespace DiscUtils.StorageSpaces.Store.Internal;

/// <summary>
///     Loads a store as Windows picks among its copies: read the header of every copy, keep those with a matching GUID and a valid
///     status, take the highest effective sequence, and load the first copy with it that loads.
/// </summary>
internal static class StoreLoader
{
    public static bool TryLoad(IEnumerable<StoreCopy> copies, Guid id, ILogger logger, [NotNullWhen(true)] out MetadataStore? store)
    {
        store = null;
        var candidates = new List<(StoreCopy Copy, StoreHeader Header)>();

        foreach (var copy in copies)
        {
            if (MetadataStore.TryReadHeader(copy.Stream, copy.Offset, out var header) && header.Id == id && header.Status is not StoreStatus.Invalid and not StoreStatus.Resyncing)
            {
                candidates.Add((copy, header));
            }
        }

        if (candidates.Count == 0)
        {
            Log.NoStoreCopy(logger, id);
            return false;
        }

        var target = candidates.Max(c => c.Header.EffectiveSequence);

        foreach (var (copy, header) in candidates.Where(c => c.Header.EffectiveSequence == target))
        {
            if (MetadataStore.TryLoad(copy.Stream, copy.Offset, id, out store))
            {
                Log.StoreLoaded(logger, id, copy.Label, header.Status, target, store.Records.Count);
                return true;
            }

            Log.StoreCopyFailed(logger, id, copy.Label);
        }

        return false;
    }
}