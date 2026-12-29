using DiscUtils.Streams;
using DiscUtils.Streams.Compatibility;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace DiscUtils.Ntfs;

// Used on both sides of the volume cache. The outer check covers cache hits,
// the inner check covers new device calls made by an existing cache operation.
internal sealed class NtfsStorageStream(NtfsMountState state, Stream stream, Ownership ownership,
    NtfsStorageStream cachedDevice = null) : MappedStream, IFlushGuard
{
    private Stream _stream = stream;
    private NtfsStorageStream _cachedDevice = cachedDevice;

    private Stream Storage
    {
        get
        {
            var storage = _stream ?? throw new ObjectDisposedException(nameof(NtfsStorageStream));
            state.ThrowIfFaulted();
            return storage;
        }
    }

    public override bool CanRead => !state.IsUnavailable && _stream is { CanRead: true };
    public override bool CanSeek => !state.IsUnavailable && _stream is { CanSeek: true };
    public override bool CanWrite => !state.IsUnavailable && _stream is { CanWrite: true };
    public override long Length => Storage.Length;
    public override long Position { get => Storage.Position; set => Storage.Position = value; }
    public override long Seek(long offset, SeekOrigin origin) => Storage.Seek(offset, origin);
    public override void SetLength(long value) => Storage.SetLength(value);

    public override IEnumerable<StreamExtent> Extents => state.GuardEnumeration(Storage is SparseStream sparse
        ? sparse.Extents : new[] { new StreamExtent(0, Length) });

    public override IEnumerable<StreamExtent> GetExtentsInRange(long start, long count) =>
        state.GuardEnumeration(Storage is SparseStream sparse ? sparse.GetExtentsInRange(start, count)
            : base.GetExtentsInRange(start, count));

    public override IEnumerable<StreamExtent> MapContent(long start, long length) =>
        state.GuardEnumeration((Storage as MappedStream ?? _cachedDevice) is { } mapped ? mapped.MapContent(start, length)
            : new[] { new StreamExtent(start, length) });

    public override long? GetPositionInBaseStream(Stream baseStream, long virtualPosition)
    {
        var storage = Storage;
        return ReferenceEquals(this, baseStream) || ReferenceEquals(storage, baseStream) ? virtualPosition
            : (_cachedDevice ?? storage).GetPositionInBaseStream(baseStream, virtualPosition);
    }

    public override int Read(byte[] buffer, int offset, int count) => Storage.Read(buffer, offset, count);
    public override int Read(Span<byte> buffer) => Storage.Read(buffer);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
        Storage.ReadAsync(buffer, offset, count, token);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
        Storage.ReadAsync(buffer, token);

    public override void Write(byte[] buffer, int offset, int count) => Storage.Write(buffer, offset, count);
    public override void Write(ReadOnlySpan<byte> buffer) => Storage.Write(buffer);
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
        Storage.WriteAsync(buffer, offset, count, token);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) =>
        Storage.WriteAsync(buffer, token);

    public override void Clear(int count)
    {
        if (Storage is SparseStream sparse)
            sparse.Clear(count);
        else
            base.Clear(count);
    }

    public override ValueTask ClearAsync(int count, CancellationToken token) =>
        Storage is SparseStream sparse ? sparse.ClearAsync(count, token) : base.ClearAsync(count, token);

#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP
    public override void CopyTo(Stream destination, int bufferSize)
    {
        _ = Storage;
        base.CopyTo(destination, bufferSize);
    }
#endif

    public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
    {
        _ = Storage;
        return base.CopyToAsync(destination, bufferSize, cancellationToken);
    }

    public override void Flush() => Storage.Flush();

    void IFlushGuard.ValidateFlush() => _ = Storage;
    public override Task FlushAsync(CancellationToken token) => Storage.FlushAsync(token);
    public override void Flush(bool flushToDisk) => FlushWrappedStream(Storage, flushToDisk);

    // Healthy volume close historically did not flush the borrowed device. Retire
    // the device facade before disposing the read cache, which otherwise flushes it.
    internal void CloseVolume()
    {
        try
        {
            _cachedDevice?.Dispose();
        }
        finally
        {
            Dispose();
        }
    }

    protected override void Dispose(bool disposing)
    {
        var storage = _stream;
        _stream = null;
        var device = _cachedDevice;
        _cachedDevice = null;
        try
        {
            if (disposing && ownership == Ownership.Dispose)
                storage?.Dispose();
        }
        finally
        {
            if (disposing)
                device?.Dispose();
            base.Dispose(disposing);
        }
    }
}
