// This is ExFat, an exFAT accessor written in pure C#
// Released under MIT license
// https://github.com/picrap/ExFat

using System;
using DiscUtils.Streams;

namespace DiscUtils.ExFat.Internal.Buffers;
/// <summary>
/// Converts a log2 value to its integer representation
/// </summary>
/// <seealso cref="uint" />
public class ShiftValueProvider : IValueProvider<uint>
{
    private readonly IValueProvider<byte> shift;

    /// <summary>
    /// Gets or sets the value.
    /// </summary>
    /// <value>
    /// The value.
    /// </value>
    /// <exception cref="ArgumentException">value must be a power of 2</exception>
    public uint Value
    {
        get => 1u << shift.Value;
        set
        {
            if (!MathUtilities.IsPowerOfTwo(value))
            {
                throw new ArgumentException("value must be a power of 2");
            }

            shift.Value = (byte)MathUtilities.Log2(value);
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ShiftValueProvider"/> class.
    /// </summary>
    /// <param name="shift">The shift.</param>
    public ShiftValueProvider(IValueProvider<byte> shift)
    {
        this.shift = shift;
    }
}