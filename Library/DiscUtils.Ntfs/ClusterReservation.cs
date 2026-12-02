using System.Collections.Generic;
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
