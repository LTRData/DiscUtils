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
        IOException? readError = null;
        var candidates = new List<(StoreCopy Copy, StoreHeader Header)>();

        foreach (var copy in copies)
        {
            try
            {
                if (MetadataStore.TryReadHeader(copy.Stream, copy.Offset, out var header) && header.Id == id && header.Status is not StoreStatus.Invalid and not StoreStatus.Resyncing)
                {
                    candidates.Add((copy, header));
                }
            }
            catch (IOException e)
            {
                readError = e;
                Log.StoreCopyFailed(logger, id, copy.Label);
            }
        }

        if (candidates.Count == 0)
        {
            if (readError is not null)
            {
                throw new IOException($"No readable header for store {id}.", readError);
            }

            Log.NoStoreCopy(logger, id);
            return false;
        }

        // Once the latest sequence is known, never fall back to a stale copy.
        var target = candidates.Max(c => c.Header.EffectiveSequence);
        readError = null;

        foreach (var (copy, header) in candidates.Where(c => c.Header.EffectiveSequence == target))
        {
            try
            {
                if (MetadataStore.TryLoad(copy.Stream, copy.Offset, id, out var loaded) && loaded.Header.EffectiveSequence == target)
                {
                    store = loaded;
                    Log.StoreLoaded(logger, id, copy.Label, header.Status, target, store.Records.Count);
                    return true;
                }
            }
            catch (IOException e)
            {
                readError = e;
            }

            Log.StoreCopyFailed(logger, id, copy.Label);
        }

        if (readError is not null)
        {
            throw new IOException($"No readable copy of store {id} at sequence {target}.", readError);
        }

        return false;
    }
}