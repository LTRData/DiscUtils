#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using DiscUtils.Streams;

namespace DiscUtils.Ntfs;

// Clusters a file has detached from its mapping while a file record on disk may still map them.
// Their volume bitmap bits stay set, so the allocator gives them to no other file. The owner
// frees them once its records are written, or takes them back for its own allocations.
internal sealed class HeldClusters(NtfsMountState? state = null)
{
    private const int SmallTail = 8;

    // The first _ordered ranges are in LCN order with no two of them adjacent. Ranges detached
    // out of order wait behind them until the list is next read, so that releasing a fragmented
    // file costs one sort and not one insertion per run.
    private readonly List<Range<long, long>> _ranges = [];
    private int _ordered;
    private IOException? _error;

    private IOException Reject()
    {
        _error ??= new IOException("Overlapping or invalid physical cluster ownership");
        state?.SetFault("held cluster ownership", _error);
        return _error;
    }

    internal void Validate() => Order();

    internal bool IsEmpty => _ranges.Count == 0;

    internal void Add(long start, long count)
    {
        if (_error != null)
        {
            throw _error;
        }
        if (start < 0 || count <= 0 || start > long.MaxValue - count)
        {
            throw Reject();
        }

        if (_ordered == _ranges.Count && _ordered != 0)
        {
            var last = _ranges[_ordered - 1];
            if (start == last.Offset + last.Count)
            {
                _ranges[_ordered - 1] = new Range<long, long>(last.Offset, last.Count + count);
                return;
            }

            if (start > last.Offset + last.Count)
            {
                ++_ordered;
            }
        }
        else if (_ranges.Count == 0)
        {
            _ordered = 1;
        }

        _ranges.Add(new Range<long, long>(start, count));
    }

    // Removes the start of one range: the range beginning at the preferred LCN if there is one, else the highest.
    internal bool TryTake(long maximum, long preferredStart, out Range<long, long> taken)
    {
        taken = default;
        if (_error != null)
        {
            throw _error;
        }
        if (_ranges.Count == 0 || maximum <= 0)
        {
            return false;
        }

        Order();
        var index = FirstAfter(preferredStart) - 1;
        if (index < 0 || _ranges[index].Offset != preferredStart)
        {
            index = _ranges.Count - 1;
        }

        taken = new Range<long, long>(_ranges[index].Offset, Math.Min(maximum, _ranges[index].Count));
        RemovePrefix(index, taken.Count);
        return true;
    }

    // The range the owner frees next. Only its start moves, so freeing every range costs no shifting.
    internal Range<long, long> Next
    {
        get
        {
            Order();
            return _ranges[^1];
        }
    }

    internal void RemoveNextPrefix(long count)
    {
        Order();
        RemovePrefix(_ranges.Count - 1, count);
    }

    private void RemovePrefix(int index, long count)
    {
        var range = _ranges[index];
        if (count <= 0 || count > range.Count)
        {
            throw Reject();
        }
        if (count == range.Count)
        {
            _ranges.RemoveAt(index);
        }
        else
        {
            _ranges[index] = new Range<long, long>(range.Offset + count, range.Count - count);
        }

        _ordered = _ranges.Count;
    }

    private void Order()
    {
        if (_error != null)
        {
            throw _error;
        }
        var tail = _ranges.Count - _ordered;
        if (tail == 0)
        {
            return;
        }

        if (tail <= SmallTail)
        {
            Span<Range<long, long>> late = stackalloc Range<long, long>[tail];
            for (var i = 0; i < tail; ++i)
            {
                late[i] = _ranges[_ordered + i];
            }

            _ranges.RemoveRange(_ordered, tail);
            foreach (var range in late)
            {
                Insert(range);
            }
        }
        else
        {
            _ranges.Sort(static (a, b) => a.Offset.CompareTo(b.Offset));
            var kept = 0;
            for (var i = 1; i < _ranges.Count; ++i)
            {
                var previous = _ranges[kept];
                if (previous.Offset + previous.Count > _ranges[i].Offset)
                {
                    throw Reject();
                }
                if (previous.Offset + previous.Count == _ranges[i].Offset)
                {
                    _ranges[kept] = new Range<long, long>(previous.Offset, previous.Count + _ranges[i].Count);
                }
                else
                {
                    _ranges[++kept] = _ranges[i];
                }
            }

            _ranges.RemoveRange(kept + 1, _ranges.Count - kept - 1);
        }

        _ordered = _ranges.Count;
    }

    // Index of the first ordered range that starts after the given LCN.
    private int FirstAfter(long lcn)
    {
        int low = 0, high = _ranges.Count;
        while (low < high)
        {
            var middle = low + ((high - low) / 2);
            if (_ranges[middle].Offset <= lcn)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    private void Insert(Range<long, long> range)
    {
        var index = FirstAfter(range.Offset);
        if ((index > 0 && _ranges[index - 1].Offset + _ranges[index - 1].Count > range.Offset) ||
            (index < _ranges.Count && range.Offset + range.Count > _ranges[index].Offset))
        {
            throw Reject();
        }
        if (index > 0 && _ranges[index - 1].Offset + _ranges[index - 1].Count == range.Offset)
        {
            --index;
            _ranges[index] = new Range<long, long>(_ranges[index].Offset, _ranges[index].Count + range.Count);
        }
        else
        {
            _ranges.Insert(index, range);
        }

        if (index + 1 < _ranges.Count && _ranges[index].Offset + _ranges[index].Count == _ranges[index + 1].Offset)
        {
            _ranges[index] = new Range<long, long>(_ranges[index].Offset, _ranges[index].Count + _ranges[index + 1].Count);
            _ranges.RemoveAt(index + 1);
        }
    }
}
