using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using DiscUtils.Streams;
using Microsoft.Win32.SafeHandles;

namespace DiscUtils.Windows;

/// <summary>
/// A read-only stream over a synchronous Windows raw device handle. Reads are widened to whole logical sectors and use an aligned native buffer.
/// </summary>
public class DeviceStream : SparseStream.ReadOnlySparseStream
{
    private const int DefaultBufferSize = 1 << 20;
    private const int MinimumBufferAlignment = 4096;

    private readonly SafeFileHandle _handle;
    private readonly bool _ownsHandle;
    private readonly int _sectorSize;
    private readonly AlignedNativeBuffer _buffer;
    private volatile bool _disposed;
    private long _position;

    /// <param name="handle">An open synchronous device handle.</param>
    /// <param name="length">The device's length in bytes.</param>
    /// <param name="sectorSize">The sector size: reads are aligned to it (a power of two, at least 512).</param>
    /// <param name="ownsHandle">Whether disposing the stream closes the handle.</param>
    public DeviceStream(SafeFileHandle handle, long length, int sectorSize, bool ownsHandle)
    {
        _handle = handle ?? throw new ArgumentNullException(nameof(handle));
#if NET8_0_OR_GREATER
        ArgumentOutOfRangeException.ThrowIfNegative(length);
#else
        if (length < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }
#endif

        if (sectorSize < 512 || (sectorSize & (sectorSize - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sectorSize), sectorSize, "The sector size must be a power of two of at least 512.");
        }

        _ownsHandle = ownsHandle;
        _sectorSize = sectorSize;
        Length = length;
        _buffer = new AlignedNativeBuffer(Math.Max(DefaultBufferSize, sectorSize), Math.Max(MinimumBufferAlignment, sectorSize));
    }

    public override bool CanRead => !_disposed;

    public override bool CanSeek => !_disposed;

    public override long Length { get; }

    public override long Position
    {
        get
        {
            CheckDisposed();
            return _position;
        }
        set
        {
            CheckDisposed();
#if NET8_0_OR_GREATER
            ArgumentOutOfRangeException.ThrowIfNegative(value);
#else
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }
#endif

            _position = value;
        }
    }

    public override IEnumerable<StreamExtent> Extents => [new StreamExtent(0, Length)];

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override unsafe int Read(Span<byte> buffer)
    {
        CheckDisposed();
        var position = _position;
        if (buffer.IsEmpty || position >= Length)
        {
            return 0;
        }

        var total = 0;
        byte* source = null;
#if NETFRAMEWORK
        System.Runtime.CompilerServices.RuntimeHelpers.PrepareConstrainedRegions();
#endif
        try
        {
            // Hold a reference across both the native calls and the managed copies.
            _buffer.AcquirePointer(ref source);
            while (total < buffer.Length && position < Length)
            {
                var alignedStart = position / _sectorSize * _sectorSize;
                var skip = (int)(position - alignedStart);
                // Capacity is a whole number of sectors. Cap the length before rounding to avoid overflow.
                var remaining = Math.Min(Length - alignedStart, (long)_buffer.ByteLength);
                var wanted = (int)((remaining + _sectorSize - 1) / _sectorSize * _sectorSize);

                if (!NativeMethods.SetFilePointerEx(_handle, alignedStart, out _, 0))
                {
                    throw new IOException($"Seek to {alignedStart} failed.", new Win32Exception());
                }

                if (!NativeMethods.ReadFile(_handle, _buffer, wanted, out var read, IntPtr.Zero))
                {
                    throw new IOException($"Read of {wanted} bytes at {alignedStart} failed.", new Win32Exception());
                }

                if ((uint)read > (uint)wanted)
                {
                    throw new IOException($"Read at {alignedStart} returned an invalid byte count of {read}.");
                }

                var useful = (int)Math.Min(read - skip, Length - position);
                if (useful <= 0)
                {
                    break;
                }

                var count = Math.Min(buffer.Length - total, useful);
                new ReadOnlySpan<byte>(source + skip, count).CopyTo(buffer.Slice(total));
                total += count;
                position += count;
                _position = position;
            }
        }
        finally
        {
            if (source != null)
            {
                _buffer.ReleasePointer();
            }
        }

        return total;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        CheckDisposed();
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(_position + offset),
            SeekOrigin.End => checked(Length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };

        if (target < 0)
        {
            throw new IOException("Attempt to move before the beginning of the device.");
        }

        _position = target;
        return _position;
    }

    protected override void Dispose(bool disposing)
    {
        _disposed = true;
        if (disposing)
        {
            _buffer.Dispose();
            if (_ownsHandle)
            {
                _handle.Dispose();
            }
        }

        base.Dispose(disposing);
    }

    private void CheckDisposed()
    {
#if NET7_0_OR_GREATER
        ObjectDisposedException.ThrowIf(_disposed, this);
#else
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(DeviceStream));
        }
#endif
    }
}
