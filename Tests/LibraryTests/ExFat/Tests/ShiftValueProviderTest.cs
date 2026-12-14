using System;
using DiscUtils.ExFat.Internal.Buffers;

namespace LibraryTests.ExFat.Tests;

public class ShiftValueProviderTest
{
    [Fact]
    public void EveryUnsignedPowerOfTwoRoundTripsThroughTheStoredExponent()
    {
        var storage = new byte[1];
        var provider = new ShiftValueProvider(new BufferUInt8(storage));
        for (byte shift = 0; shift < 32; shift++)
        {
            var value = 1u << shift;
            provider.Value = value;
            Assert.Equal(shift, storage[0]);
            Assert.Equal(value, provider.Value);
        }
    }

    [Fact]
    public void InvalidValuesPreserveThePreviousExponent()
    {
        byte[] storage = [17];
        var provider = new ShiftValueProvider(new BufferUInt8(storage));
        foreach (var value in new[] { 0u, 3u, 0x7FFFFFFFu, 0x80000001u, uint.MaxValue })
        {
            Assert.Throws<ArgumentException>(() => provider.Value = value);
            Assert.Equal(17, storage[0]);
        }
    }
}
