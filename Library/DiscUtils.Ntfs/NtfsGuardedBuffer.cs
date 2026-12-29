using DiscUtils.Streams;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace DiscUtils.Ntfs;

// Covers buffers that can service even writes entirely from the resident record.
internal sealed class NtfsGuardedBuffer(NtfsMountState state, IBuffer buffer, AttributeRecord record = null) : Streams.Buffer, IFlushGuard
{
    private IBuffer Storage
    {
        get
        {
            state.ThrowIfFaulted();
            if (record?.Retired == true) throw new System.IO.IOException("Attribute representation has been replaced");
            return buffer;
        }
    }

    public override bool CanRead => !state.IsUnavailable && record?.Retired != true && buffer.CanRead;
    public override bool CanWrite => !state.IsUnavailable && record?.Retired != true && buffer.CanWrite;
    public override long Capacity => Storage.Capacity;
    public override IEnumerable<StreamExtent> Extents => state.GuardEnumeration(Storage.Extents, ValidateRecord);
    public override IEnumerable<StreamExtent> GetExtentsInRange(long start, long count) =>
        state.GuardEnumeration(Storage.GetExtentsInRange(start, count), ValidateRecord);
    public override int Read(long pos, byte[] bytes, int offset, int count) => Storage.Read(pos, bytes, offset, count);
    public override int Read(long pos, Span<byte> bytes) => Storage.Read(pos, bytes);
    public override ValueTask<int> ReadAsync(long pos, Memory<byte> bytes, CancellationToken token) =>
        Storage.ReadAsync(pos, bytes, token);
    public override void Write(long pos, byte[] bytes, int offset, int count) => Storage.Write(pos, bytes, offset, count);
    public override void Write(long pos, ReadOnlySpan<byte> bytes) => Storage.Write(pos, bytes);
    public override ValueTask WriteAsync(long pos, ReadOnlyMemory<byte> bytes, CancellationToken token) =>
        Storage.WriteAsync(pos, bytes, token);
    public override void SetCapacity(long value) => Storage.SetCapacity(value);
    public override void Clear(long pos, int count) => Storage.Clear(pos, count);
    public override ValueTask ClearAsync(long pos, int count, CancellationToken token) => Storage.ClearAsync(pos, count, token);
    public override void Flush() => Storage.Flush();

    private void ValidateRecord() => _ = Storage;

    void IFlushGuard.ValidateFlush() => (Storage as IFlushGuard)?.ValidateFlush();
}
