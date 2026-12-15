namespace DiscUtils.StorageSpaces.Layout.Internal;

/// <summary>Reads one column copy of a parity space: the bytes at <paramref name="columnOffset" /> of the column's slab extent.</summary>
/// <param name="slabStart">Virtual offset of the slab (as <see cref="SpaceMap.Map" /> returns it).</param>
/// <param name="physicalColumn">The physical column.</param>
/// <param name="columnOffset">Offset in the column's share of the slab.</param>
/// <param name="destination">Filled on success.</param>
/// <returns><see langword="false" /> when no readable copy exists (drive missing, extent stale, column not Active). A thin hole reads as zeros and returns <see langword="true" />.</returns>
internal delegate bool ColumnReader(ulong slabStart, uint physicalColumn, ulong columnOffset, Span<byte> destination);