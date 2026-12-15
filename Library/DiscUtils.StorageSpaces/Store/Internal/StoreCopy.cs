namespace DiscUtils.StorageSpaces.Store.Internal;

/// <summary>A place one copy of a store may be: a stream, the store's offset in it, and a label for logging.</summary>
internal readonly record struct StoreCopy(int Label, Stream Stream, long Offset);