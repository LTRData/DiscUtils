using System.Buffers;
using LTRData.Extensions.Compatibility;
#if !NET8_0_OR_GREATER
using DiscUtils.StorageSpaces.Compat;

#else
using System.Numerics;
using System.Runtime.CompilerServices;
#endif

namespace DiscUtils.StorageSpaces.Layout.Internal;

/// <summary>
///     The parity code of one geometry and its row layout, as Windows' parity layout plans a degraded read through its parity code.
/// </summary>
/// <remarks>
///     A row of a slab is one interleave unit in every column. The D data units are logical columns 0..D−1 and the P = N − D
///     parity units logical columns D..N−1 (the XOR rows of the G groups first, then the remaining parity rows). With rotation
///     (a physical-disk maximum fault domain in the provisioning settings) logical column l of row r sits on physical column
///     (l + r·D) mod N, and physical column c holds logical column (c + r·P) mod N (Windows' parity rotation); without rotation they are
///     equal.
/// </remarks>
internal sealed class StripeCode
{
    /// <summary>ParityMath's column masks are 32 bits.</summary>
    private const uint MaxColumns = 32;

    /// <summary>Builds the code of a parity geometry.</summary>
    public StripeCode(SlabGeometry geometry, uint sectorSize) : this(geometry.DataColumns, geometry.Columns, geometry.Groups, geometry.Rotated, geometry.Shift, sectorSize) { }

    /// <summary>Builds the code from the geometry's values.</summary>
    /// <param name="dataColumns">D.</param>
    /// <param name="columns">N = D + P.</param>
    /// <param name="groups">G.</param>
    /// <param name="rotated">Whether parity rotates per row.</param>
    /// <param name="shift">log2 of the interleave.</param>
    /// <param name="sectorSize">The bit-slice unit.</param>
    internal StripeCode(uint dataColumns, uint columns, uint groups, bool rotated, int shift, uint sectorSize)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(dataColumns, columns);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(columns, MaxColumns);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sectorSize, 1u << shift);
        DataColumns = dataColumns;
        Columns = columns;
        Rotated = rotated;
        Shift = shift;
        SectorSize = sectorSize;
        Parity = new ParityMath((int)dataColumns, (int)(columns - dataColumns), (int)groups, (int)sectorSize);
    }

    /// <summary>D.</summary>
    public uint DataColumns { get; }

    /// <summary>N.</summary>
    public uint Columns { get; }

    /// <summary>P = N − D.</summary>
    public uint ParityColumns => Columns - DataColumns;

    /// <summary>Whether parity rotates per row.</summary>
    public bool Rotated { get; }

    /// <summary>log2 of the interleave: a row is 1 &lt;&lt; Shift bytes of each column.</summary>
    public int Shift { get; }

    /// <summary>The bit-slice unit.</summary>
    public uint SectorSize { get; }

    /// <summary>The code.</summary>
    internal ParityMath Parity { get; }

    /// <summary>Parity rotation: the physical column of logical column <paramref name="logical" /> in <paramref name="row" />.</summary>
    public uint PhysicalColumn(ulong row, uint logical) => Rotated ? (uint)((logical + (row % Columns * DataColumns)) % Columns) : logical;

    /// <summary>Parity rotation reversed: the logical column on physical column <paramref name="physical" /> in <paramref name="row" />.</summary>
    public uint LogicalColumn(ulong row, uint physical) => Rotated ? (uint)((physical + (row % Columns * ParityColumns)) % Columns) : physical;

    /// <summary>
    ///     Rebuilds <paramref name="destination" />.Length bytes of <paramref name="missingColumn" /> at <paramref name="columnOffset" />
    ///     from the other columns of the row. The range must stay inside one row (interleave unit); it may be unaligned, the
    ///     columns are read in whole sectors around it.
    /// </summary>
    /// <param name="slabStart">Virtual offset of the slab, passed to <paramref name="read" />.</param>
    /// <param name="missingColumn">The physical column to rebuild (data or parity).</param>
    /// <param name="columnOffset">Offset in the column's share of the slab, as <see cref="SpaceMap.Map" /> returns it.</param>
    /// <param name="read">Reads the other columns; a column it cannot read is treated as missing too, and the plan is redone.</param>
    /// <param name="destination">The rebuilt bytes.</param>
    /// <returns><see langword="false" /> when too many columns of the row are unreadable.</returns>
    public bool TryReconstruct(ulong slabStart, uint missingColumn, ulong columnOffset, ColumnReader read, Span<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(missingColumn, Columns);

        if (destination.IsEmpty)
        {
            return true;
        }

        var row = columnOffset >> Shift;
        var last = columnOffset + (ulong)destination.Length - 1;

        if (last >> Shift != row)
        {
            throw new ArgumentException("The range crosses a row (interleave unit).", nameof(destination));
        }

        // Whole sectors around the range: the bit-slice unit.
        var start = columnOffset - (columnOffset % SectorSize);
        var end = ((last / SectorSize) + 1) * SectorSize;
        var length = checked((int)(end - start));
        var needed = 1u << (int)LogicalColumn(row, missingColumn);
        uint unavailable = 0;
        var rented = ArrayPool<byte>.Shared.Rent(checked(length * (int)Columns));

        try
        {
            // Plan, read the planned inputs, and plan again without any input that could not be read.
            uint inputs;
            uint fetched = 0;

            while (true)
            {
                if (!Parity.TryPlan(needed, unavailable, out inputs, out _))
                {
                    return false;
                }

                var pending = inputs & ~fetched;

                if (pending == 0)
                {
                    break;
                }

                while (pending != 0)
                {
                    var logical = BitOperations.TrailingZeroCount(pending);
                    pending &= pending - 1;

                    if (read(slabStart, PhysicalColumn(row, (uint)logical), start, rented.AsSpan(logical * length, length)))
                    {
                        fetched |= 1u << logical;
                    }
                    else
                    {
                        unavailable |= 1u << logical;
                    }
                }
            }

#if NET8_0_OR_GREATER
            ColumnBuffers buffers = default;
            var columns = ((Span<Memory<byte>>)buffers)[..(int)Columns];
#else
            // Inline arrays need .NET 8; before that the column buffers are an array.
            Span<Memory<byte>> columns = new Memory<byte>[Columns];
#endif
            var present = inputs | needed;

            for (var logical = 0; logical < columns.Length; logical++)
            {
                if ((present & (1u << logical)) != 0)
                {
                    columns[logical] = rented.AsMemory(logical * length, length);
                }
            }

            if (!Parity.TryReconstruct(needed, unavailable, columns))
            {
                return false;
            }

            var output = BitOperations.TrailingZeroCount(needed);
            rented.AsSpan((output * length) + (int)(columnOffset - start), destination.Length).CopyTo(destination);
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

#if NET8_0_OR_GREATER
    /// <summary>One buffer per column on the stack.</summary>
    [InlineArray((int)MaxColumns)]
    private struct ColumnBuffers
    {
        private Memory<byte> _element;
    }
#endif
}