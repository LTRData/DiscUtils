//
// Copyright (c) 2008-2011, Kenneth Bell
//
// Permission is hereby granted, free of charge, to any person obtaining a
// copy of this software and associated documentation files (the "Software"),
// to deal in the Software without restriction, including without limitation
// the rights to use, copy, modify, merge, publish, distribute, sublicense,
// and/or sell copies of the Software, and to permit persons to whom the
// Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.
//

using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Streams;

namespace DiscUtils.Ntfs;

internal sealed class Bitmap : IDisposable
{
    private BlockCacheStream _bitmap;
    private readonly long _maxIndex;

    private long _nextAvailable;
    private readonly Stream _stream;

    private readonly NtfsMountState _state;
    private readonly int _bytesPerEdit;

    public Bitmap(Stream stream, long maxIndex, NtfsMountState state = null, int bytesPerEdit = 512)
    {
        _state = state;
        _bytesPerEdit = bytesPerEdit;
        _stream = stream;
        _maxIndex = maxIndex;
        _bitmap = new BlockCacheStream(SparseStream.FromStream(stream, Ownership.None), Ownership.None);
    }

    public void Dispose()
    {
        if (_bitmap != null)
        {
            if (_state?.IsFaulted == true)
            {
                var release = new NtfsResourceRelease(_state);
                release.Close(_bitmap);
                _bitmap = null;
                release.Close(_stream);
                release.ThrowIfFailed();
            }
            else
            {
                _bitmap.Dispose();
                _bitmap = null;
            }
        }
    }

    public bool IsPresent(long index)
    {
        var byteIdx = index / 8;
        var mask = 1 << (int)(index & 0x7);
        return (GetByte(byteIdx) & mask) != 0;
    }

    public void MarkPresent(long index) => ChangeRange(index, 1, true);

    public void MarkPresentRange(long index, long count) => ChangeRange(index, count, true);

    public ValueTask MarkPresentRangeAsync(long index, long count, CancellationToken cancellationToken) =>
        ChangeRangeAsync(index, count, true, cancellationToken);

    public void MarkAbsent(long index)
    {
        _state?.ThrowIfFaulted();
        var byteIdx = index / 8;

        if (byteIdx < _stream.Length)
        {
            ChangeRange(index, 1, false);
        }

        if (index < _nextAvailable)
        {
            _nextAvailable = index;
        }
    }

    internal void MarkAbsentRange(long index, long count) => ChangeRange(index, count, false);

    internal ValueTask MarkAbsentRangeAsync(long index, long count, CancellationToken cancellationToken) =>
        ChangeRangeAsync(index, count, false, cancellationToken);

    internal int BoundedCount(long index, long count)
    {
        long bitsPerSector = checked(_bytesPerEdit * 8);
        return (int)Math.Min(count, bitsPerSector - index % bitsPerSector);
    }

    private void ChangeRange(long index, long count, bool present)
    {
        _state?.ThrowIfFaulted();
        var end = checked(index + count);
        while (index < end)
        {
            using var edit = Prepare(index, BoundedCount(index, end - index), present);
            Submit(edit);
            index += edit.Count;
        }
    }

    private async ValueTask ChangeRangeAsync(long index, long count, bool present, CancellationToken token)
    {
        _state?.ThrowIfFaulted();
        token.ThrowIfCancellationRequested();
        var end = checked(index + count);
        while (index < end)
        {
            token.ThrowIfCancellationRequested();
            using var edit = Prepare(index, BoundedCount(index, end - index), present);
            token.ThrowIfCancellationRequested();
            await SubmitAsync(edit).ConfigureAwait(false);
            index += edit.Count;
        }
    }

    internal readonly struct Edit(long index, int count, bool present, byte[] bytes, int length, int changed, long extendTo) : IDisposable
    {
        internal readonly long Index = index;
        internal readonly int Count = count;
        internal readonly bool Present = present;
        internal readonly byte[] Bytes = bytes;
        internal readonly int Length = length;
        internal readonly int Changed = changed;
        internal readonly long ExtendTo = extendTo;
        public void Dispose() => ArrayPool<byte>.Shared.Return(Bytes);
    }

    // Snapshot one logical bitmap sector at most. Preserve both bordering bytes.
    internal Edit Prepare(long index, int count, bool present)
    {
        _state?.ThrowIfFaulted();
        if (index < 0 || count <= 0 || BoundedCount(index, count) != count)
            throw new ArgumentOutOfRangeException(nameof(count));

        var end = checked(index + count);
        long first = index / 8, last = (end - 1) / 8;
        var length = checked((int)(last - first + 1));
        var existing = _bitmap.Length;
        var bytes = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            int stored = (int)Math.Max(0, Math.Min(existing - first, length));
            if (stored > 0)
            {
                _bitmap.Position = first;
                _bitmap.ReadExactly(bytes, 0, stored);
            }
            Array.Clear(bytes, stored, length - stored);
            var changed = 0;
            for (var i = 0; i < length; ++i)
            {
                int mask = 255;
                if (i == 0) mask &= 255 << (int)(index & 7);
                if (i == length - 1) mask &= 255 >> (int)((8 - (end & 7)) & 7);
                int old = bytes[i];
                bytes[i] = (byte)(present ? old | mask : old & ~mask);
                changed += BitCounter.Count((byte)(old ^ bytes[i]));
            }
            return new(index, count, present, bytes, length, changed,
                last >= existing ? MathUtilities.RoundUp(last + 1, 8) : 0);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(bytes);
            throw;
        }
    }

    private void PositionForEdit(Edit edit)
    {
        if (edit.ExtendTo != 0)
        {
            _bitmap.Position = edit.ExtendTo - 1;
            _bitmap.WriteByte(0);
        }
        _bitmap.Position = edit.Index / 8;
    }

    internal void Submit(Edit edit, Exception recoveryCause = null)
    {
        try
        {
            PositionForEdit(edit);
            _bitmap.Write(edit.Bytes, 0, edit.Length);
            _bitmap.Flush();
            if (!edit.Present) _nextAvailable = Math.Min(_nextAvailable, edit.Index);
        }
        catch (Exception error)
        {
            ReportUncertain(edit, error, recoveryCause);
            throw;
        }
    }

    internal async ValueTask SubmitAsync(Edit edit, Exception recoveryCause = null)
    {
        try
        {
            PositionForEdit(edit);
            await _bitmap.WriteAsync(edit.Bytes.AsMemory(0, edit.Length), CancellationToken.None).ConfigureAwait(false);
            await _bitmap.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            if (!edit.Present) _nextAvailable = Math.Min(_nextAvailable, edit.Index);
        }
        catch (Exception error)
        {
            ReportUncertain(edit, error, recoveryCause);
            throw;
        }
    }

    private void ReportUncertain(Edit edit, Exception error, Exception recoveryCause)
    {
        _state?.SetFault($"bitmap {(edit.Present ? "reservation" : "release")} [{edit.Index}, {edit.Index + edit.Count})",
            recoveryCause == null ? error : new AggregateException(recoveryCause, error));
    }

    internal long AllocateFirstAvailable(long minValue)
    {
        var i = Math.Max(minValue, _nextAvailable);
        while (IsPresent(i) && i < _maxIndex)
        {
            ++i;
        }

        if (i < _maxIndex)
        {
            MarkPresent(i);
            _nextAvailable = i + 1;
            return i;
        }

        return -1;
    }

    internal long SetTotalEntries(long numEntries)
    {
        _state?.ThrowIfFaulted();
        var length = MathUtilities.RoundUp(MathUtilities.Ceil(numEntries, 8), 8);
        _stream.SetLength(length);
        return length * 8;
    }

    internal long Size => _bitmap.Length;

    internal byte GetByte(long index)
    {
        _state?.ThrowIfFaulted();
        if (index >= _bitmap.Length)
        {
            return 0;
        }

        _bitmap.Position = index;

        var buffer = _bitmap.ReadByte();

        if (buffer >= 0)
        {
            return (byte)buffer;
        }

        return 0;
    }

    internal int GetBytes(long index, byte[] buffer, int offset, int count)
    {
        _state?.ThrowIfFaulted();
        if (index + count >= _bitmap.Length)
        {
            count = (int)(_bitmap.Length - index);
        }

        if (count <= 0)
        {
            return 0;
        }

        _bitmap.Position = index;
        return _bitmap.Read(buffer, offset, count);
    }

    internal ValueTask<int> GetBytesAsync(long index, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        _state?.ThrowIfFaulted();
        if (index + buffer.Length >= _bitmap.Length)
        {
            buffer = buffer[..(int)(_bitmap.Length - index)];
        }

        if (buffer.IsEmpty)
        {
            return new(0);
        }

        _bitmap.Position = index;
        return _bitmap.ReadAsync(buffer, cancellationToken);
    }
}
