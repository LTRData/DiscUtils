using System;
using DiscUtils;
using DiscUtils.Streams;

namespace LibraryTests.Streams;

public class ValidationTest
{
    [Fact]
    public void BufferChecksDistinguishInvalidArgumentsFromInsufficientSpace()
    {
        var buffer = new byte[4];
        StreamUtilities.AssertBufferParameters(buffer, 1, 3);
        StreamUtilities.AssertBufferParameters(buffer, buffer.Length, 0);

        // Deliberately pass null to verify the first failing argument.
        Assert.Throws<ArgumentNullException>("buffer", () => StreamUtilities.AssertBufferParameters(null!, -1, -1));
        Assert.Throws<ArgumentOutOfRangeException>("offset", () => StreamUtilities.AssertBufferParameters(buffer, -1, -1));
        Assert.Throws<ArgumentOutOfRangeException>("count", () => StreamUtilities.AssertBufferParameters(buffer, 1, -1));
        Assert.Throws<ArgumentException>("buffer", () => StreamUtilities.AssertBufferParameters(buffer, 1, 4));
        Assert.Throws<ArgumentException>("buffer", () => StreamUtilities.AssertBufferParameters(buffer, int.MaxValue, 2));
    }

    [Fact]
    public void RangeChecksPreserveTheArgumentNameAndValue()
    {
        var heads = Assert.Throws<ArgumentOutOfRangeException>("headsPerCylinder", () => new Geometry(1, 0, 0));
        Assert.Equal(0, heads.ActualValue);
        var unit = Assert.Throws<ArgumentOutOfRangeException>("unit", () => MathUtilities.RoundUp(1L, -2L));
        Assert.Equal(-2L, unit.ActualValue);
        Assert.Throws<ArgumentOutOfRangeException>("denominator", () => MathUtilities.Ceil(1u, 0u));
    }

    [Fact]
    public void DisposedStreamIdentifiesTheWrapperAndLeavesTheBorrowedStreamOpen()
    {
        using var source = new SparseMemoryStream();
        var cache = new BlockCacheStream(source, Ownership.None);
        cache.Dispose();
        var error = Assert.Throws<ObjectDisposedException>(() => cache.Length);
        Assert.Equal(typeof(BlockCacheStream).FullName, error.ObjectName);
        source.WriteByte(42);
        Assert.Equal(1, source.Length);
    }
}
