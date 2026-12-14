#if NET10_0_OR_GREATER
using System.Numerics.Tensors;
#endif

#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Numerics;
using System.Runtime.InteropServices;
#endif


using LTRData.Extensions.Compatibility;
#if NETFRAMEWORK || NETSTANDARD
using DiscUtils.StorageSpaces.Compat;
#endif

namespace DiscUtils.StorageSpaces.Layout.Internal;

/// <summary>
///     The parity code of a parity space: the GF(2^4) coefficient matrix, encode of the parity columns and reconstruction of
///     missing columns. Behaves as Windows' parity code, which it builds once per open space and which holds, in this order:
///     <list type="bullet">
///         <item>
///             <description>The finite field GF(2^4): w = 4, q = 16, log, antilog and bit-matrix tables.</description>
///         </item>
///         <item>
///             <description>D, data columns (slab size / allocation size).</description>
///         </item>
///         <item>
///             <description>P, parity columns (columns − D).</description>
///         </item>
///         <item>
///             <description>G, groups (from the resiliency settings).</description>
///         </item>
///         <item>
///             <description>The logical copies less one; only a fault-tolerance check while planning a reconstruction reads it (not mirrored).</description>
///         </item>
///         <item>
///             <description>S, the sector size the data is sliced by (the pool's logical sector size).</description>
///         </item>
///         <item>
///             <description>The coding matrix: P rows by D columns of coefficients.</description>
///         </item>
///         <item>
///             <description>The encode XOR schedule.</description>
///         </item>
///         <item>
///             <description>Cached decode schedules, keyed by (output mask, input mask).</description>
///         </item>
///     </list>
///     Columns are logical (before rotation): 0..D−1 data, D..D+P−1 parity. Column buffers are any multiple of S long;
///     each S-byte block is 4 packets of S/4 bytes, and the GF(16) element at (byte n, bit t) of a block is
///     Σ_j ((packet_j[n] &gt;&gt; t) &amp; 1) &lt;&lt; j. Only XOR (and copy) is applied to bytes.
/// </summary>
internal sealed class ParityMath
{
    /// <summary>Bits per element of the field (w); also the packets per sector.</summary>
    internal const int FieldWidth = 4;

    /// <summary>Elements in the field (q).</summary>
    internal const int FieldSize = 16;

    /// <summary>The field polynomial x^4 + x + 1, as Windows builds the field.</summary>
    internal const uint Polynomial = 0x13;

    /// <summary>Windows XORs packets in units of 128 bytes, so a packet (S/4) is a multiple of it.</summary>
    private const int XorUnit = 128;

    /// <summary>The bytes of a column worked through at a time; small enough that every column's share stays in L2.</summary>
    private const int ChunkLength = 16 * 1024;

    private readonly byte[] _coefficients;
    private readonly Lock _decodeLock = new Lock();
    private readonly Dictionary<ulong, ScheduleInstruction[]?> _decodeSchedules = [];
    private readonly ScheduleInstruction[] _encodeSchedule;

    /// <summary>
    ///     Builds the code as Windows does when it sets up the parity code: the field, the coefficient matrix
    ///     (<see cref="FillWithCoefficients" />) and the encode schedule (<see cref="GenerateSchedule" />).
    /// </summary>
    /// <param name="dataColumns">D.</param>
    /// <param name="parityColumns">P.</param>
    /// <param name="groups">G, 1..P.</param>
    /// <param name="sectorSize">S, a multiple of 512.</param>
    public ParityMath(int dataColumns, int parityColumns, int groups, int sectorSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(dataColumns, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(parityColumns, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(dataColumns + parityColumns, 32, nameof(parityColumns));
        ArgumentOutOfRangeException.ThrowIfLessThan(groups, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(groups, parityColumns);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sectorSize);

        if (sectorSize % (FieldWidth * XorUnit) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sectorSize), sectorSize, "The sector size must be a multiple of 512.");
        }

        // Every coefficient must be a field element: the 1-based position within a group (G == P - 1) or j + 1 (G < P - 1).
        if (parityColumns > groups)
        {
            var largest = parityColumns == groups + 1 ? (dataColumns + groups - 1) / groups : dataColumns;

            if (largest >= FieldSize)
            {
                throw new ArgumentOutOfRangeException(nameof(dataColumns), dataColumns, "The coefficient row needs elements above 15.");
            }
        }

        DataColumns = dataColumns;
        ParityColumns = parityColumns;
        Groups = groups;
        SectorSize = sectorSize;
        _coefficients = new byte[parityColumns * dataColumns];
        FillWithCoefficients(dataColumns, parityColumns, groups, _coefficients);
        _encodeSchedule = GenerateSchedule(
            _coefficients,
            parityColumns,
            dataColumns,
            ((1u << parityColumns) - 1) << dataColumns,
            (1u << dataColumns) - 1);
    }

    /// <summary>D, data columns.</summary>
    public int DataColumns { get; }

    /// <summary>P, parity columns.</summary>
    public int ParityColumns { get; }

    /// <summary>G, groups.</summary>
    public int Groups { get; }

    /// <summary>S, the sector size the data is sliced by.</summary>
    public int SectorSize { get; }

    /// <summary>The coefficient matrix, P rows by D columns, row-major (Windows holds the elements as u32).</summary>
    public ReadOnlySpan<byte> Coefficients => _coefficients;

    /// <summary>The coefficient of data column <paramref name="column" /> in parity row <paramref name="row" />.</summary>
    public byte Coefficient(int row, int column) => _coefficients[(row * DataColumns) + column];

    /// <summary>
    ///     Computes the parity columns from the data columns, as Windows' parity code does when it runs the encode
    ///     schedule in copy mode: every parity column with a buffer is overwritten.
    /// </summary>
    /// <param name="columns">D + P buffers of one length (a multiple of S); data columns are read, parity columns written. An empty parity buffer is skipped.</param>
    public void Encode(ReadOnlySpan<Memory<byte>> columns)
    {
        var length = CheckColumns(columns, (1u << DataColumns) - 1);
        Execute(_encodeSchedule, columns, length);
    }

    /// <summary>Rebuilds the missing columns (data or parity) from the others; each missing column is also an output.</summary>
    /// <param name="missing">Logical column indices, 0..D+P−1.</param>
    /// <param name="columns">D + P buffers; the missing ones are overwritten (an empty one is skipped), the others are read.</param>
    /// <returns><see langword="false" /> when the missing columns cannot be recovered.</returns>
    public bool TryReconstruct(ReadOnlySpan<int> missing, ReadOnlySpan<Memory<byte>> columns)
    {
        uint mask = 0;

        foreach (var column in missing)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(column, nameof(missing));
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(column, DataColumns + ParityColumns, nameof(missing));
            mask |= 1u << column;
        }

        return TryReconstruct(mask, 0, columns);
    }

    /// <summary>
    ///     Rebuilds columns as Windows' parity code plans a reconstruction (<see cref="TryPlan" />) and runs it.
    /// </summary>
    /// <param name="needed">Columns the caller wants (bit per logical column); they are treated as unavailable.</param>
    /// <param name="unavailable">Further columns that cannot be read.</param>
    /// <param name="columns">D + P buffers. Output columns (see remarks) are overwritten, or skipped when empty; every input column must have a buffer.</param>
    /// <returns><see langword="false" /> when a needed data column cannot be recovered.</returns>
    /// <remarks>
    ///     The plan: the outputs are <paramref name="needed" /> plus the unavailable data columns that a needed parity row
    ///     references; if a group (an XOR row and its columns) touching them has more than one unavailable column, the outputs
    ///     become every unavailable column. Then, for each available parity row in order, a row that references a pending
    ///     output takes its available columns as inputs and resolves the lowest pending output it references. Any pending data
    ///     column left over fails. Windows runs the encode schedule when no parity column is an input; this decodes the
    ///     same outputs through <see cref="GenerateDecodeSchedule" /> instead, which gives the same bytes and writes no other column.
    /// </remarks>
    public bool TryReconstruct(uint needed, uint unavailable, ReadOnlySpan<Memory<byte>> columns)
    {
        if (!TryPlan(needed, unavailable, out var inputs, out var outputs))
        {
            return false;
        }

        var length = CheckColumns(columns, inputs);
        var schedule = GetDecodeSchedule(outputs, inputs);

        if (schedule is null)
        {
            return false;
        }

        Execute(schedule, columns, length);
        return true;
    }

    /// <summary>
    ///     The plan of <see cref="TryReconstruct(uint, uint, ReadOnlySpan{Memory{byte}})" />, as Windows' parity code makes it: the
    ///     columns to read and the columns that will be written.
    /// </summary>
    /// <param name="needed">Columns the caller wants; they are treated as unavailable.</param>
    /// <param name="unavailable">Further columns that cannot be read.</param>
    /// <param name="inputs">The available columns the reconstruction reads.</param>
    /// <param name="outputs">The unavailable columns it writes (at least <paramref name="needed" />).</param>
    /// <returns><see langword="false" /> when a needed data column cannot be recovered.</returns>
    public bool TryPlan(uint needed, uint unavailable, out uint inputs, out uint outputs)
    {
        var d = DataColumns;
        var p = ParityColumns;
        var all = (uint)((1ul << (d + p)) - 1);

        if (((needed | unavailable) & ~all) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(needed), "A column is outside D + P.");
        }

        unavailable |= needed;
        var wanted = needed;
        uint used = 0;

        for (var row = 0; row < p; row++)
        {
            if ((wanted & (1u << (d + row))) != 0)
            {
                var rowMask = GetRowMask(row);
                used |= rowMask;
                wanted |= unavailable & rowMask;
            }
        }

        // The outputs: the wanted columns, or every unavailable one when a group they touch has lost more than one column.
        var pending = wanted;

        for (var group = 0; group < Groups; group++)
        {
            var groupMask = GetRowMask(group) | (1u << (d + group));

            if ((groupMask & wanted) != 0 && BitOperations.PopCount(unavailable & groupMask) > 1)
            {
                pending = unavailable;
                break;
            }
        }

        outputs = pending;

        for (var row = 0; row < p && pending != 0; row++)
        {
            var parityBit = 1u << (d + row);

            if ((unavailable & parityBit) == 0)
            {
                var rowMask = GetRowMask(row) | parityBit;

                if ((rowMask & pending) != 0)
                {
                    used |= rowMask;
                    pending &= ~(1u << BitOperations.TrailingZeroCount(rowMask & pending));
                }
            }
        }

        inputs = ~unavailable & used;
        return (pending & ((1u << d) - 1)) == 0;
    }

    /// <summary>Checks there are D + P columns, that the non-empty ones share a length that is a multiple of S, and that every input has a buffer.</summary>
    private int CheckColumns(ReadOnlySpan<Memory<byte>> columns, uint inputs)
    {
        if (columns.Length != DataColumns + ParityColumns)
        {
            throw new ArgumentException($"Expected {DataColumns + ParityColumns} columns, got {columns.Length}.", nameof(columns));
        }

        var length = -1;

        for (var c = 0; c < columns.Length; c++)
        {
            var columnLength = columns[c].Length;

            if (columnLength == 0)
            {
                if ((inputs & (1u << c)) != 0)
                {
                    throw new ArgumentException($"Input column {c} has no buffer.", nameof(columns));
                }

                continue;
            }

            if (length < 0)
            {
                length = columnLength;
            }
            else if (columnLength != length)
            {
                throw new ArgumentException("The column buffers differ in length.", nameof(columns));
            }
        }

        if (length > 0 && length % SectorSize != 0)
        {
            throw new ArgumentException($"The column length {length} is not a multiple of the sector size {SectorSize}.", nameof(columns));
        }

        return Math.Max(length, 0);
    }

    /// <summary>The <paramref name="n" />-th set bit (0-based) of <paramref name="mask" />: Windows clears the lowest bit n times, then scans forward.</summary>
    private static int NthSetBit(uint mask, int n)
    {
        for (var i = 0; i < n; i++)
        {
            mask &= mask - 1;
        }

        return BitOperations.TrailingZeroCount(mask);
    }

    /// <summary>One XOR schedule instruction (4 bytes in Windows' schedule): destination column, destination packet, source column, source packet.</summary>
    private readonly record struct ScheduleInstruction(byte Destination, byte DestinationPacket, byte Source, byte SourcePacket);

    #region Field (GF(2^4))

    /// <summary>Antilog table, alog[i] = 2^i, as Windows builds it with the field.</summary>
    internal static ReadOnlySpan<byte> Antilog => [1, 2, 4, 8, 3, 6, 12, 11, 5, 10, 7, 14, 15, 13, 9];

    /// <summary>Log table, log[2^i] = i; log[0] is unused.</summary>
    internal static ReadOnlySpan<byte> Logarithm => [0, 0, 1, 4, 2, 8, 5, 10, 3, 14, 9, 7, 6, 13, 11, 12];

    /// <summary>Field multiplication: alog[(log a + log b + q − 1) mod (q − 1)], 0 if either is 0.</summary>
    internal static byte Multiply(byte a, byte b) => a == 0 || b == 0 ? (byte)0 : Antilog[(Logarithm[a] + Logarithm[b] + FieldSize - 1) % (FieldSize - 1)];

    /// <summary>Field division: alog[(q + log a − log b − 1) mod (q − 1)], 0 if a is 0.</summary>
    internal static byte Divide(byte a, byte b) => a == 0 ? (byte)0 : Antilog[(FieldSize + Logarithm[a] - Logarithm[b] - 1) % (FieldSize - 1)];

    /// <summary>
    ///     The weight of an element: the ones in the w×w bit matrix of <paramref name="a" />, whose rows are
    ///     a·2^k for k = 0..w−1 (the field's bit-matrix table, row i = bits of alog[i mod (q − 1)]).
    /// </summary>
    internal static int Weight(byte a)
    {
        if (a == 0)
        {
            return 0;
        }

        var weight = 0;

        for (var k = 0; k < FieldWidth; k++)
        {
            weight += BitOperations.PopCount(Antilog[(Logarithm[a] + k) % (FieldSize - 1)]);
        }

        return weight;
    }

    /// <summary>Bit <paramref name="bit" /> of a·2^<paramref name="power" />: the bit-matrix entry <see cref="GenerateSchedule" /> tests.</summary>
    private static bool BitMatrix(byte a, int power, int bit) => ((Antilog[(Logarithm[a] + power) % (FieldSize - 1)] >> bit) & 1) != 0;

    #endregion

    #region Coding matrix

    /// <summary>
    ///     The coefficients as Windows fills the coding matrix, P rows by D columns:
    ///     rows 0..G−1 are XOR rows over contiguous column groups (the first D mod G groups one column larger);
    ///     if G == P−1 the last row is the 1-based position of each column within its group;
    ///     if G &lt; P−1 row G is j+1 and each later row the square of the one above;
    ///     when G == 1 and P &gt; G, <see cref="Optimize" /> then divides the rows.
    /// </summary>
    internal static void FillWithCoefficients(int dataColumns, int parityColumns, int groups, Span<byte> matrix)
    {
        matrix.Clear();
        var perGroup = dataColumns / groups;
        var extra = dataColumns % groups;
        var column = 0;

        for (var group = 0; group < groups; group++)
        {
            for (var k = 0; k < perGroup; k++)
            {
                matrix[(group * dataColumns) + column++] = 1;
            }

            if (extra > group)
            {
                matrix[(group * dataColumns) + column++] = 1;
            }
        }

        var row = groups;

        if (row == parityColumns)
        {
            return;
        }

        if (row == parityColumns - 1)
        {
            var position = 1;

            for (var c = 0; c < dataColumns; c++)
            {
                matrix[(row * dataColumns) + c] = (byte)position;

                if (position >= perGroup && (position > perGroup || extra <= 0))
                {
                    extra--;
                    position = 0;
                }

                position++;
            }
        }
        else
        {
            for (var c = 0; c < dataColumns; c++)
            {
                matrix[(row * dataColumns) + c] = (byte)(c + 1);
            }

            for (row++; row < parityColumns; row++)
            for (var c = 0; c < dataColumns; c++)
            {
                var above = matrix[((row - 1) * dataColumns) + c];
                matrix[(row * dataColumns) + c] = Multiply(above, above);
            }
        }

        if (groups == 1)
        {
            Optimize(dataColumns, parityColumns, matrix);
        }
    }

    /// <summary>
    ///     Windows' optimisation of a single-group matrix: first scales every column so row 0 holds 1 (a no-op for the XOR row);
    ///     then divides each row from 1 on by the divisor with the smallest bit-matrix weight of the divided row
    ///     (<see cref="GetRowDividedWeight" />). The candidates are 1, then the row's own elements in column order; only
    ///     a strictly smaller weight replaces the current choice.
    /// </summary>
    private static void Optimize(int dataColumns, int parityColumns, Span<byte> matrix)
    {
        for (var c = 0; c < dataColumns; c++)
        {
            var head = matrix[c];

            if (head > 1)
            {
                for (var r = 0; r < parityColumns; r++)
                {
                    matrix[(r * dataColumns) + c] = Divide(matrix[(r * dataColumns) + c], head);
                }
            }
        }

        for (var r = 1; r < parityColumns; r++)
        {
            var row = matrix.Slice(r * dataColumns, dataColumns);
            byte divisor = 1;
            var best = GetRowDividedWeight(row, 1);

            foreach (var candidate in row)
            {
                var weight = GetRowDividedWeight(row, candidate);

                if (weight < best)
                {
                    best = weight;
                    divisor = candidate;
                }
            }

            RowDivide(row, divisor);
        }
    }

    /// <summary>The weight of a row divided by a divisor: Σ Weight(row[c] / divisor).</summary>
    private static int GetRowDividedWeight(ReadOnlySpan<byte> row, byte divisor)
    {
        var weight = 0;

        foreach (var element in row)
        {
            weight += Weight(Divide(element, divisor));
        }

        return weight;
    }

    /// <summary>Divides every element of a row by a divisor.</summary>
    private static void RowDivide(Span<byte> row, byte divisor)
    {
        for (var c = 0; c < row.Length; c++)
        {
            row[c] = Divide(row[c], divisor);
        }
    }

    /// <summary>Subtracts a multiple of one row from another: target ^= source · factor.</summary>
    private static void RowSubtractMultiple(Span<byte> target, ReadOnlySpan<byte> source, byte factor)
    {
        for (var c = 0; c < target.Length; c++)
        {
            target[c] ^= Multiply(source[c], factor);
        }
    }

    /// <summary>Swaps two rows.</summary>
    private static void RowSwap(Span<byte> matrix, int columns, int a, int b)
    {
        var first = matrix.Slice(a * columns, columns);
        var second = matrix.Slice(b * columns, columns);

        for (var c = 0; c < columns; c++)
        {
            (first[c], second[c]) = (second[c], first[c]);
        }
    }

    /// <summary>The row mask: the data columns with a nonzero coefficient in a parity row.</summary>
    private uint GetRowMask(int row)
    {
        uint mask = 0;
        ReadOnlySpan<byte> coefficients = _coefficients.AsSpan(row * DataColumns, DataColumns);

        for (var c = 0; c < coefficients.Length; c++)
        {
            if (coefficients[c] != 0)
            {
                mask |= 1u << c;
            }
        }

        return mask;
    }

    /// <summary>
    ///     Matrix inversion as Windows does it: Gauss-Jordan over GF(16) of an n×n matrix, replaced by its inverse.
    ///     Forward pass with a row swap on a zero pivot, pivot division and elimination below; then back substitution on the
    ///     inverse only.
    /// </summary>
    /// <returns><see langword="false" /> when the matrix is singular (Windows returns STATUS_UNSUCCESSFUL).</returns>
    private static bool Invert(Span<byte> matrix, int n)
    {
        Span<byte> inverse = stackalloc byte[n * n];
        inverse.Clear();

        for (var i = 0; i < n; i++)
        {
            inverse[(i * n) + i] = 1;
        }

        for (var i = 0; i < n; i++)
        {
            var pivot = matrix[(i * n) + i];

            if (pivot == 0)
            {
                var swap = i + 1;

                while (swap < n && matrix[(swap * n) + i] == 0)
                {
                    swap++;
                }

                if (swap >= n)
                {
                    return false;
                }

                pivot = matrix[(swap * n) + i];
                RowSwap(matrix, n, i, swap);
                RowSwap(inverse, n, i, swap);
            }

            RowDivide(matrix.Slice(i * n, n), pivot);
            RowDivide(inverse.Slice(i * n, n), pivot);

            for (var below = i + 1; below < n; below++)
            {
                var factor = matrix[(below * n) + i];

                if (factor != 0)
                {
                    RowSubtractMultiple(matrix.Slice(below * n, n), matrix.Slice(i * n, n), factor);
                    RowSubtractMultiple(inverse.Slice(below * n, n), inverse.Slice(i * n, n), factor);
                }
            }
        }

        for (var j = n - 1; j > 0; j--)
        for (var k = 0; k < j; k++)
        {
            var factor = matrix[(k * n) + j];

            if (factor != 0)
            {
                RowSubtractMultiple(inverse.Slice(k * n, n), inverse.Slice(j * n, n), factor);
            }
        }

        inverse.CopyTo(matrix);
        return true;
    }

    #endregion

    #region XOR schedules

    /// <summary>
    ///     A decode schedule (<see cref="GenerateDecodeSchedule" />), cached per (outputs, inputs) as Windows' parity code caches them.
    /// </summary>
    private ScheduleInstruction[]? GetDecodeSchedule(uint outputs, uint inputs)
    {
        var key = ((ulong)outputs << 32) | inputs;

        lock (_decodeLock)
        {
            if (!_decodeSchedules.TryGetValue(key, out var schedule))
            {
                schedule = GenerateDecodeSchedule(outputs, inputs);
                _decodeSchedules.Add(key, schedule);
            }

            return schedule;
        }
    }

    /// <summary>
    ///     A decode schedule, as Windows generates it. The referenced data columns are those of every parity row
    ///     whose column is an input or output; their count must equal the inputs'. The square system (identity rows for the
    ///     referenced data inputs, coefficient rows for the parity inputs) is inverted; if a parity column is an output, the
    ///     coefficient rows times the inverse are appended; the rows that are outputs are kept and turned into a schedule.
    /// </summary>
    /// <returns><see langword="null" /> when the system is not square or is singular.</returns>
    private ScheduleInstruction[]? GenerateDecodeSchedule(uint outputs, uint inputs)
    {
        var d = DataColumns;
        var p = ParityColumns;
        uint referenced = 0;
        var involved = outputs | inputs;

        for (var row = 0; row < p; row++)
        {
            if ((involved & (1u << (d + row))) != 0)
            {
                referenced |= GetRowMask(row);
            }
        }

        var n = BitOperations.PopCount(inputs);

        if (BitOperations.PopCount(referenced) != n)
        {
            return null;
        }

        // Rows: inputs in column order; columns: referenced data columns in order.
        Span<byte> system = stackalloc byte[n * n];
        system.Clear();
        var outRow = 0;
        var position = 0;

        for (var c = 0; c < d; c++)
        {
            if ((referenced & (1u << c)) != 0)
            {
                if ((inputs & (1u << c)) != 0)
                {
                    system[(outRow++ * n) + position] = 1;
                }

                position++;
            }
        }

        for (var row = 0; row < p; row++)
        {
            if ((inputs & (1u << (d + row))) != 0)
            {
                var at = 0;

                for (var c = 0; c < d; c++)
                {
                    if ((referenced & (1u << c)) != 0)
                    {
                        system[(outRow * n) + at++] = Coefficient(row, c);
                    }
                }

                outRow++;
            }
        }

        if (!Invert(system, n))
        {
            return null;
        }

        // Rows of the inverse are the referenced data columns; with parity outputs, P product rows follow.
        var rowIds = referenced;
        Span<byte> product = stackalloc byte[(n + p) * n];
        system.CopyTo(product);
        var rows = n;

        if (outputs >> d != 0)
        {
            for (var row = 0; row < p; row++)
            {
                var target = product.Slice((n + row) * n, n);

                for (var column = 0; column < n; column++)
                {
                    byte sum = 0;
                    var index = 0;

                    for (var c = 0; c < d; c++)
                    {
                        if ((referenced & (1u << c)) != 0)
                        {
                            sum ^= Multiply(Coefficient(row, c), system[(index++ * n) + column]);
                        }
                    }

                    target[column] = sum;
                }
            }

            rows = n + p;
            rowIds |= ((1u << p) - 1) << d;
        }

        // Truncate: keep the rows whose column is an output, in order.
        Span<byte> kept = stackalloc byte[BitOperations.PopCount(outputs) * n];
        kept.Clear();
        var keptRows = 0;

        for (var row = 0; row < rows; row++)
        {
            if ((outputs & (1u << NthSetBit(rowIds, row))) != 0)
            {
                product.Slice(row * n, n).CopyTo(kept.Slice(keptRows++ * n, n));
            }
        }

        return GenerateSchedule(kept, kept.Length / n, n, outputs, inputs);
    }

    /// <summary>
    ///     An XOR schedule, as Windows generates it from a matrix: for output row r (column = r-th bit of <paramref name="outputs" />),
    ///     input c (c-th bit of <paramref name="inputs" />) and coefficient m ≠ 0, one instruction per set entry of m's bit
    ///     matrix, entry index b = 0..15 in order: destination packet b mod 4 ^= source packet b / 4 when bit (b mod 4) of
    ///     m·2^(b/4) is set.
    ///     The instructions here are grouped by destination packet (Windows' order within each group is kept), so
    ///     <see cref="Execute" /> can build each destination packet in one pass; XOR order does not change the bytes.
    /// </summary>
    private static ScheduleInstruction[] GenerateSchedule(ReadOnlySpan<byte> matrix, int rows, int columns, uint outputs, uint inputs)
    {
        var count = 0;

        foreach (var element in matrix[..(rows * columns)])
        {
            count += Weight(element);
        }

        var schedule = new ScheduleInstruction[count];
        var next = 0;

        for (var r = 0; r < rows; r++)
        {
            var destination = (byte)NthSetBit(outputs, r);

            for (var destinationPacket = 0; destinationPacket < FieldWidth; destinationPacket++)
            for (var c = 0; c < columns; c++)
            {
                var m = matrix[(r * columns) + c];

                if (m == 0)
                {
                    continue;
                }

                var source = (byte)NthSetBit(inputs, c);

                for (var sourcePacket = 0; sourcePacket < FieldWidth; sourcePacket++)
                {
                    if (BitMatrix(m, sourcePacket, destinationPacket))
                    {
                        schedule[next++] = new ScheduleInstruction(destination, (byte)destinationPacket, source, (byte)sourcePacket);
                    }
                }
            }
        }

        return schedule;
    }

    /// <summary>
    ///     Runs a schedule as Windows' parity code does in copy mode: for each S-byte
    ///     block, each instruction copies (on the first touch of its destination packet within a run of one destination
    ///     column) or XORs a source packet of S/4 bytes into a destination packet.
    ///     Instructions whose source or destination has no buffer are skipped.
    ///     Here the column is worked through in chunks of about <see cref="ChunkLength" /> bytes so the sources stay in cache;
    ///     within a chunk each destination packet is built from its run of instructions, up to four sources per pass
    ///     (<see cref="Combine" />): the first pass writes it, later ones XOR onto it. The bytes are Windows', as no block
    ///     depends on another and XOR order does not matter.
    /// </summary>
    private void Execute(ReadOnlySpan<ScheduleInstruction> schedule, ReadOnlySpan<Memory<byte>> columns, int length)
    {
        var sectorSize = SectorSize;
        var packet = sectorSize / FieldWidth;
        var chunk = Math.Max(1, ChunkLength / sectorSize) * sectorSize;

        for (var start = 0; start < length; start += chunk)
        {
            var count = Math.Min(chunk, length - start);
            var next = 0;

            while (next < schedule.Length)
            {
                var head = schedule[next];
                var end = next + 1;

                while (end < schedule.Length
                       && schedule[end].Destination == head.Destination
                       && schedule[end].DestinationPacket == head.DestinationPacket)
                {
                    end++;
                }

                var run = schedule[next..end];
                next = end;
                var destination = columns[head.Destination].Span;

                if (destination.IsEmpty)
                {
                    continue;
                }

                var span = count - sectorSize + packet;
                destination = destination.Slice(start + (head.DestinationPacket * packet), span);
                ReadOnlySpan<byte> s0 = default, s1 = default, s2 = default, s3 = default;
                var held = 0;
                var written = false;

                foreach (var instruction in run)
                {
                    ReadOnlySpan<byte> source = columns[instruction.Source].Span;

                    if (source.IsEmpty)
                    {
                        continue;
                    }

                    source = source.Slice(start + (instruction.SourcePacket * packet), span);

                    switch (held++)
                    {
                        case 0: s0 = source; break;
                        case 1: s1 = source; break;
                        case 2: s2 = source; break;
                        default: s3 = source; break;
                    }

                    // Four loads per store: four sources, or three and the destination once it holds a value.
                    if (held == (written ? 3 : 4))
                    {
                        Combine(destination, written, held, s0, s1, s2, s3, sectorSize, packet);
                        written = true;
                        held = 0;
                    }
                }

                if (held > 0)
                {
                    Combine(destination, written, held, s0, s1, s2, s3, sectorSize, packet);
                }
            }
        }
    }

    /// <summary>
    ///     Windows' packet XOR, fused over up to four sources and every block: destination =
    ///     (destination if <paramref name="accumulate" />) ^ s0 ^ … ^ s(count−1), packet by packet, where each span starts at its
    ///     packet and the packets repeat every <paramref name="stride" /> bytes. One source alone is a copy; two are a
    ///     <c>TensorPrimitives.Xor</c>; more have no TensorPrimitives
    ///     operation and run as one Vector512 (or <c>Vector&lt;T&gt;</c>) pass that loads each source once per store.
    ///     The library references <c>TensorPrimitives</c> from .NET 10 on only (its package has no .NET 8 or 9 build): before that,
    ///     two operands go through <c>Xor</c>. Before .NET 8 (no <c>Vector512</c> or <c>Vector.LoadUnsafe</c>) the XOR runs byte by byte
    ///     (<c>CombineScalar</c>); only the kernel differs, so the bytes are the same.
    /// </summary>
    private static void Combine(Span<byte> destination, bool accumulate, int count, ReadOnlySpan<byte> s0, ReadOnlySpan<byte> s1, ReadOnlySpan<byte> s2, ReadOnlySpan<byte> s3, int stride, int packet)
    {
        var operands = count + (accumulate ? 1 : 0);

        if (operands <= 2)
        {
            var x = accumulate ? destination : s0;
            var y = accumulate ? s0 : s1;

            for (var block = 0; block < destination.Length; block += stride)
            {
                if (operands == 1)
                {
                    s0.Slice(block, packet).CopyTo(destination.Slice(block, packet));
                }
                else
#if NET10_0_OR_GREATER
                {
                    TensorPrimitives.Xor(x.Slice(block, packet), y.Slice(block, packet), destination.Slice(block, packet));
                }
#else
                {
                    Xor(x.Slice(block, packet), y.Slice(block, packet), destination.Slice(block, packet));
                }
#endif
            }

            return;
        }

#if !NET8_0_OR_GREATER
        CombineScalar(destination, accumulate, count, s0, s1, s2, s3, stride, packet);
#else
        // Every span is destination.Length long (sliced by the caller), and a packet is a multiple of 128 bytes, so each
        // vector load and store below stays inside its span.
        ref var d = ref MemoryMarshal.GetReference(destination);
        ref var a = ref MemoryMarshal.GetReference(s0);
        ref var b = ref MemoryMarshal.GetReference(s1);
        ref var c = ref MemoryMarshal.GetReference(s2);
        ref var e = ref MemoryMarshal.GetReference(s3);
        var length = (nuint)destination.Length;
        var size = (nuint)packet;

        if (Vector512.IsHardwareAccelerated)
        {
            for (nuint block = 0; block < length; block += (nuint)stride)
            for (var i = block; i < block + size; i += (nuint)Vector512<byte>.Count)
            {
                var v = Vector512.LoadUnsafe(ref a, i) ^ Vector512.LoadUnsafe(ref b, i);

                if (count > 2)
                {
                    v ^= Vector512.LoadUnsafe(ref c, i);
                }

                if (count > 3)
                {
                    v ^= Vector512.LoadUnsafe(ref e, i);
                }

                if (accumulate)
                {
                    v ^= Vector512.LoadUnsafe(ref d, i);
                }

                v.StoreUnsafe(ref d, i);
            }
        }
        else
        {
            for (nuint block = 0; block < length; block += (nuint)stride)
            for (var i = block; i < block + size; i += (nuint)Vector<byte>.Count)
            {
                var v = Vector.LoadUnsafe(ref a, i) ^ Vector.LoadUnsafe(ref b, i);

                if (count > 2)
                {
                    v ^= Vector.LoadUnsafe(ref c, i);
                }

                if (count > 3)
                {
                    v ^= Vector.LoadUnsafe(ref e, i);
                }

                if (accumulate)
                {
                    v ^= Vector.LoadUnsafe(ref d, i);
                }

                v.StoreUnsafe(ref d, i);
            }
        }
#endif
    }

#if !NET10_0_OR_GREATER
    /// <summary>
    ///     destination = x ^ y over spans of one length (x may be destination), in place of <c>TensorPrimitives.Xor</c> before .NET 10:
    ///     whole Vector512 (or <c>Vector&lt;T&gt;</c>) vectors on .NET 8 and 9, then the rest byte by byte.
    /// </summary>
    private static void Xor(ReadOnlySpan<byte> x, ReadOnlySpan<byte> y, Span<byte> destination)
    {
        var i = 0;
#if NET8_0_OR_GREATER
        ref byte a = ref MemoryMarshal.GetReference(x);
        ref byte b = ref MemoryMarshal.GetReference(y);
        ref byte d = ref MemoryMarshal.GetReference(destination);
        if (Vector512.IsHardwareAccelerated)
            for (; i <= destination.Length - Vector512<byte>.Count; i += Vector512<byte>.Count)
                (Vector512.LoadUnsafe(ref a, (nuint)i) ^ Vector512.LoadUnsafe(ref b, (nuint)i)).StoreUnsafe(ref d, (nuint)i);
        else
            for (; i <= destination.Length - Vector<byte>.Count; i += Vector<byte>.Count)
                (Vector.LoadUnsafe(ref a, (nuint)i) ^ Vector.LoadUnsafe(ref b, (nuint)i)).StoreUnsafe(ref d, (nuint)i);
#endif
        for (; i < destination.Length; i++)
        {
            destination[i] = (byte)(x[i] ^ y[i]);
        }
    }
#endif

#if !NET8_0_OR_GREATER
    /// <summary>The three- to five-operand pass of <see cref="Combine" />, byte by byte (the targets without the vector APIs).</summary>
    private static void CombineScalar(Span<byte> destination, bool accumulate, int count, ReadOnlySpan<byte> s0, ReadOnlySpan<byte> s1, ReadOnlySpan<byte> s2, ReadOnlySpan<byte> s3, int stride,
        int packet)
    {
        for (var block = 0; block < destination.Length; block += stride)
        for (var i = block; i < block + packet; i++)
        {
            var v = s0[i] ^ s1[i];

            if (count > 2)
            {
                v ^= s2[i];
            }

            if (count > 3)
            {
                v ^= s3[i];
            }

            if (accumulate)
            {
                v ^= destination[i];
            }

            destination[i] = (byte)v;
        }
    }
#endif

    #endregion
}