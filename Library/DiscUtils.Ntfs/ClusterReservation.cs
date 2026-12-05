using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Streams.Compatibility;
using DiscUtils.Streams;

namespace DiscUtils.Ntfs;

// Before a write there is already a slot for its confirmed prefix. While installing
// a mapping the request cannot compensate, since the attribute may already own it.
internal sealed class ClusterReservation
{
    internal enum Ownership { Pending, Confirmed, Installing, Transferred, Released, Indeterminate }

    private readonly List<Range<long, long>> _ranges = [];
    internal IReadOnlyList<Range<long, long>> Ranges => _ranges;
    internal Ownership State { get; set; }
    internal int Count => _ranges.Count;

    // The leading ranges were taken from this file's held clusters, not from the volume bitmap.
    // Their bits were set before the request and a file record on disk may still map them.
    private File _heldOwner;
    internal int HeldRanges { get; private set; }

    internal void AddHeld(File owner, Range<long, long> range)
    {
        if (_ranges.Count != HeldRanges)
        {
            throw new InvalidOperationException("Held clusters precede bitmap reservations");
        }

        _heldOwner = owner;
        _ranges.Add(range);
        ++HeldRanges;
        State = Ownership.Confirmed;
    }

    // Compensation hands a held range back to its file. Clearing its bit could free storage a record still maps.
    internal bool ReturnHeld(int i)
    {
        if (i >= HeldRanges)
        {
            return false;
        }

        var range = _ranges[i];
        if (range.Count != 0)
        {
            _heldOwner.ReturnHeldClusters(range);
            _ranges[i] = new Range<long, long>(range.Offset + range.Count, 0);
        }

        return true;
    }

    // A logical hole can span extent boundaries, even within one compression unit.
    internal struct Cursor(ClusterReservation receipt)
    {
        private int _index;
        private long _skip;
        internal bool AtEnd => _index == receipt.Count;
        internal Range<long, long> Take(long maximum)
        {
            var range = receipt.Ranges[_index];
            var count = Math.Min(range.Count - _skip, maximum);
            var part = new Range<long, long>(checked(range.Offset + _skip), count);
            _skip += count;
            if (_skip == range.Count)
            {
                ++_index;
                _skip = 0;
            }
            return part;
        }
    }

    private int PositionPrivateRange(INtfsContext context, Range<long, long> range)
    {
        if (State != Ownership.Confirmed)
            throw new InvalidOperationException("Private writes require a confirmed cluster reservation");
        var cluster = context.BiosParameterBlock.BytesPerCluster;
        context.RawStream.Position = checked(range.Offset * cluster);
        return checked((int)(range.Count * cluster));
    }

    internal void Populate(INtfsContext context, ReadOnlySpan<byte> payload, CancellationToken token = default)
    {
        foreach (var range in _ranges)
        {
            var bytes = PositionPrivateRange(context, range);
            token.ThrowIfCancellationRequested();
            context.RawStream.Write(payload[..bytes]);
            payload = payload[bytes..];
        }
        if (!payload.IsEmpty) throw new IOException("Private payload exceeds its reservation");
    }

    internal async ValueTask PopulateAsync(INtfsContext context, ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        foreach (var range in _ranges)
        {
            token.ThrowIfCancellationRequested();
            var bytes = PositionPrivateRange(context, range);
            await context.RawStream.WriteAsync(payload[..bytes], token).ConfigureAwait(false);
            payload = payload[bytes..];
        }
        if (!payload.IsEmpty) throw new IOException("Private payload exceeds its reservation");
    }

    internal void BeginRange(long start)
    {
        _ranges.Add(new Range<long, long>(start, 0));
        State = Ownership.Pending;
    }

    internal void Confirm(int count)
    {
        var i = _ranges.Count - 1;
        var range = _ranges[i];
        _ranges[i] = new Range<long, long>(range.Offset, range.Count + count);
        State = Ownership.Confirmed;
    }

    internal void ReleasedPrefix(int i, int count)
    {
        var range = _ranges[i];
        _ranges[i] = new Range<long, long>(range.Offset + count, range.Count - count);
    }
}
