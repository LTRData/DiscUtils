using System;
using System.IO;
using DiscUtils.Windows;
using Microsoft.Win32.SafeHandles;

namespace LibraryTests.Windows;

public class DeviceStreamTest
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DisposeDisablesOperationsAndHonorsHandleOwnership(bool ownsHandle)
    {
        using var handle = new SafeFileHandle(IntPtr.Zero, ownsHandle: false);
        using var stream = new DeviceStream(handle, 512, 512, ownsHandle);
        Assert.True(stream.CanRead);
        Assert.True(stream.CanSeek);
        Assert.False(stream.CanWrite);

        stream.Dispose();
        stream.Dispose();

        Assert.False(stream.CanRead);
        Assert.False(stream.CanSeek);
        Assert.Equal(ownsHandle, handle.IsClosed);
        Assert.Throws<ObjectDisposedException>(() => stream.Read(new byte[1], 0, 1));
        Assert.Throws<ObjectDisposedException>(() => stream.Read(Span<byte>.Empty));
        Assert.Throws<ObjectDisposedException>(() => stream.Position);
        Assert.Throws<ObjectDisposedException>(() => stream.Position = 0);
        Assert.Throws<ObjectDisposedException>(() => stream.Seek(0, SeekOrigin.Begin));
    }

    [Fact]
    public void RejectsNegativePositionsAndInvalidSeeks()
    {
        using var handle = new SafeFileHandle(IntPtr.Zero, ownsHandle: false);
        using var stream = new DeviceStream(handle, 4096, 512, ownsHandle: false);

        Assert.Equal(20, stream.Seek(20, SeekOrigin.Begin));
        Assert.Equal(15, stream.Seek(-5, SeekOrigin.Current));
        Assert.Equal(4097, stream.Seek(1, SeekOrigin.End));

        Assert.Throws<ArgumentOutOfRangeException>(() => stream.Position = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => stream.Seek(0, (SeekOrigin)3));
        Assert.Throws<IOException>(() => stream.Seek(-1, SeekOrigin.Begin));
        Assert.Throws<IOException>(() => stream.Seek(-4098, SeekOrigin.Current));
        Assert.Throws<IOException>(() => stream.Seek(-4097, SeekOrigin.End));
        Assert.Throws<OverflowException>(() => stream.Seek(long.MaxValue, SeekOrigin.Current));
        Assert.Throws<OverflowException>(() => stream.Seek(long.MaxValue, SeekOrigin.End));
        Assert.Equal(4097, stream.Position);
    }

    [WindowsOnlyTheory]
    [InlineData(512)]
    [InlineData(4096)]
    public void ReadsUnalignedDataAcrossBufferAndFinalSector(int sectorSize)
    {
        var path = Path.GetTempFileName();
        try
        {
            var data = new byte[(1 << 20) + 2 * sectorSize + 37];
            new Random(42).NextBytes(data);
            File.WriteAllBytes(path, data);

            using var file = File.OpenRead(path);
            var length = data.Length - 1;
            using var stream = new DeviceStream(file.SafeFileHandle, length, sectorSize, ownsHandle: false);

            var start = sectorSize + 1;
            var destination = new byte[data.Length];
            stream.Position = start;
            Assert.Equal(0, stream.Read(Array.Empty<byte>(), 0, 0));
            Assert.Equal(start, stream.Position);

            var read = stream.Read(destination, 1, destination.Length - 1);

            Assert.Equal(length - start, read);
            Assert.True(data.AsSpan(start, read).SequenceEqual(destination.AsSpan(1, read)));
            Assert.Equal(0, destination[read + 1]);
            Assert.Equal(length, stream.Position);
            Assert.Equal(0, stream.Read(destination.AsSpan()));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
