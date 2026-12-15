using System.Diagnostics.CodeAnalysis;
using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Records;

namespace DiscUtils.StorageSpaces.Store;

/// <summary>
///     The loaded config store of a top-level space (the space's configuration store): COLUMN records for the column copies that are not healthy,
///     and the METADATA record listing the drives that hold store copies.
/// </summary>
internal sealed class SpaceConfig
{
    private readonly Dictionary<(ulong SlabOffset, uint Column, uint Copy), ColumnRecord> _columns;

    internal SpaceConfig(SpaceRecord space, MetadataStore store, List<ColumnRecord> columns, MetadataRecord? metadata)
    {
        Space = space;
        Store = store;
        Columns = columns;
        Metadata = metadata;
        _columns = [];

        foreach (var column in columns)
        {
            _columns[(ColumnRecord.SlabOffset(column.Layout), column.Layout.Column, ColumnRecord.Copy(column.Layout))] = column;
        }
    }

    /// <summary>The space that owns the store (a child space shares its parent's).</summary>
    public SpaceRecord Space { get; }

    /// <summary>The loaded store copy.</summary>
    public MetadataStore Store { get; }

    /// <summary>The COLUMN records: one per unhealthy column copy of a slab.</summary>
    public IReadOnlyList<ColumnRecord> Columns { get; }

    /// <summary>The METADATA record (config version 11 and later).</summary>
    public MetadataRecord? Metadata { get; }

    /// <summary>The COLUMN record of a column copy of the slab at <paramref name="slabOffset" />, when it has one (it is unhealthy).</summary>
    public bool TryGetColumn(ulong slabOffset, uint column, uint copy, [NotNullWhen(true)] out ColumnRecord? record) => _columns.TryGetValue((slabOffset, column, copy), out record);

    /// <summary>
    ///     The persisted state of a column copy: <see cref="ColumnState.Active" /> without a record; a stored 0 reads as
    ///     <see cref="ColumnState.StaleMetadata" />, as Windows reads it.
    /// </summary>
    public ColumnState StateOf(ulong slabOffset, uint column, uint copy) =>
        !_columns.TryGetValue((slabOffset, column, copy), out var record) ? ColumnState.Active
        : record.Layout.State == ColumnState.Unknown ? ColumnState.StaleMetadata
        : record.Layout.State;
}