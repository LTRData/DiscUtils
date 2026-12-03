using System;
using DiscUtils.Windows;

namespace LibraryTests.Windows;

public class AlignedNativeBufferTest
{
    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(512)]
    [InlineData(4096)]
    [InlineData(65536)]
    public unsafe void AlignsAddressAndExposesOnlyUsableBytes(int alignment)
    {
        const int length = 137;
        using var buffer = new AlignedNativeBuffer(length, alignment);

        byte* pointer = null;
        try
        {
            buffer.AcquirePointer(ref pointer);
            Assert.Equal((nuint)0, (nuint)pointer % (nuint)alignment);
        }
        finally
        {
            if (pointer != null)
            {
                buffer.ReleasePointer();
            }
        }

        Assert.Equal((ulong)length, buffer.ByteLength);
        buffer.Write<byte>(0, 0x13);
        buffer.Write<byte>(length - 1, 0x57);
        Assert.Equal(0x13, buffer.Read<byte>(0));
        Assert.Equal(0x57, buffer.Read<byte>(length - 1));
        Assert.Throws<ArgumentException>(() => buffer.Read<byte>(length));
        Assert.Throws<ArgumentException>(() => buffer.Write<byte>(length, 0));
    }

    [Theory]
    [InlineData(0L, 1, "byteLength")]
    [InlineData(-1L, 1, "byteLength")]
    [InlineData(1L, 0, "alignment")]
    [InlineData(1L, -2, "alignment")]
    [InlineData(1L, 3, "alignment")]
    public void RejectsInvalidParameters(long byteLength, int alignment, string parameter)
    {
        Assert.Throws<ArgumentOutOfRangeException>(parameter, () => new AlignedNativeBuffer(byteLength, alignment));
    }

    [Fact]
    public void RejectsOverflowBeforeAllocating()
    {
        Assert.Throws<OverflowException>(() => new AlignedNativeBuffer(long.MaxValue, 2));
        if (IntPtr.Size == 4)
        {
            Assert.Throws<OverflowException>(() => new AlignedNativeBuffer(int.MaxValue, 2));
        }
    }

    [Fact]
    public unsafe void DisposeDefersReleaseUntilThePointerIsReleased()
    {
        using var buffer = new AlignedNativeBuffer(1, 4096);
        buffer.Write<byte>(0, 42);

        byte* pointer = null;
        try
        {
            buffer.AcquirePointer(ref pointer);
            buffer.Dispose();
            buffer.Dispose();

            Assert.False(buffer.IsClosed);
            Assert.Equal(42, *pointer);
        }
        finally
        {
            if (pointer != null)
            {
                buffer.ReleasePointer();
            }
        }

        Assert.True(buffer.IsClosed);
        Assert.Throws<ObjectDisposedException>(() => buffer.Read<byte>(0));
        Assert.Throws<ObjectDisposedException>(() => buffer.Write<byte>(0, 0));
    }
}
