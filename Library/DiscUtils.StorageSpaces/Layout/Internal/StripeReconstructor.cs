using System.Diagnostics.CodeAnalysis;
using DiscUtils.StorageSpaces.Enums;
using LTRData.Extensions.Buffers;
using LTRData.Extensions.Compatibility;
#if !NET8_0_OR_GREATER
using DiscUtils.StorageSpaces.Compat;
#endif

namespace DiscUtils.StorageSpaces.Layout.Internal;

/// <summary>
///     Degraded reads of a parity space: rebuilds an unreadable column's bytes in one row from the row's other columns, with the
///     <see cref="StripeCode" /> of the slab's geometry (<see cref="SpaceMap.GeometryAt" />: the space's own, or a parity tier's).
///     One instance per space; the codes are built up front, one per parity geometry.
/// </summary>
internal sealed class StripeReconstructor
{
    private readonly Dictionary<SlabGeometry, StripeCode> _codes = [];
    private readonly SpaceMap _layout;

    /// <summary>Builds the codes of every parity geometry of <paramref name="layout" />.</summary>
    /// <param name="layout">The space's layout.</param>
    /// <param name="sectorSize">The pool's logical sector size (from the pool record), which Windows uses as the bit-slice unit of an open space.</param>
    public StripeReconstructor(SpaceMap layout, uint sectorSize)
    {
        ArgumentNullException.ThrowIfNull(layout);
        _layout = layout;

        foreach (var geometry in layout.TierRegions.Select(r => r.Geometry).Prepend(layout.Base))
        {
            if (geometry.Resiliency == ResiliencyType.Parity && !_codes.ContainsKey(geometry))
            {
                _codes.Add(geometry, new StripeCode(geometry, sectorSize));
            }
        }
    }

    /// <summary>The code of the slab at <paramref name="slabStart" />; <see langword="false" /> when the slab's geometry is not parity.</summary>
    public bool TryGetCode(ulong slabStart, [NotNullWhen(true)] out StripeCode? code) => _codes.TryGetValue(_layout.GeometryAt(slabStart), out code);

    /// <summary>
    ///     Rebuilds <paramref name="destination" />.Length bytes of <paramref name="missingColumn" /> at <paramref name="columnOffset" />
    ///     of the slab at <paramref name="slabStart" />; see <see cref="StripeCode.TryReconstruct" />.
    /// </summary>
    /// <returns><see langword="false" /> when the slab is not parity or too many columns of the row are unreadable.</returns>
    public bool TryReconstruct(ulong slabStart, uint missingColumn, ulong columnOffset, ColumnReader read, Span<byte> destination) =>
        TryGetCode(slabStart, out var code) && code.TryReconstruct(slabStart, missingColumn, columnOffset, read, destination);
}