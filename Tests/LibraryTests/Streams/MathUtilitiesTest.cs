using System;
using DiscUtils.Streams;

namespace LibraryTests.Streams;

public class MathUtilitiesTest
{
    [Fact]
    public void Log2UsesTheFullWidthOfEachOverload()
    {
        for (var bit = 0; bit < 64; ++bit)
        {
            Assert.Equal(bit, MathUtilities.Log2(1UL << bit));
            if (bit < 63)
            {
                Assert.Equal(bit, MathUtilities.Log2(1L << bit));
            }

            if (bit < 32)
            {
                Assert.Equal(bit, MathUtilities.Log2(1u << bit));
            }

            if (bit < 31)
            {
                Assert.Equal(bit, MathUtilities.Log2(1 << bit));
            }
        }
    }

    [Fact]
    public void Log2RejectsValuesThatAreNotPositivePowersOfTwo()
    {
        Assert.False(MathUtilities.IsPowerOfTwo(0UL));
        Assert.Throws<ArgumentOutOfRangeException>("val", () => MathUtilities.Log2(0UL));
        Assert.Throws<ArgumentOutOfRangeException>("val", () => MathUtilities.Log2(0u));
        Assert.Throws<ArgumentOutOfRangeException>("val", () => MathUtilities.Log2(int.MinValue));
        Assert.Throws<ArgumentOutOfRangeException>("val", () => MathUtilities.Log2(long.MinValue));
        Assert.Throws<ArgumentOutOfRangeException>("val", () => MathUtilities.Log2((1L << 40) + 1));
    }
}
