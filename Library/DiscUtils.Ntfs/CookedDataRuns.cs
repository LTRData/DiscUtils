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
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;

namespace DiscUtils.Ntfs;

public class CookedDataRuns
{
    private int _firstDirty = int.MaxValue;
    private int _lastDirty;
    private readonly List<CookedDataRun> _runs;

    internal CookedDataRuns()
    {
        _runs = [];
    }

    internal CookedDataRuns(IEnumerable<DataRun> rawRuns, NonResidentAttributeRecord attributeExtent)
    {
        _runs = [];
        Append(rawRuns, attributeExtent);
    }

    public ReadOnlyCollection<CookedDataRun> AsReadOnly() => _runs.AsReadOnly();

    public int Count => _runs.Count;

    public CookedDataRun this[int index] => _runs[index];

    public CookedDataRun Last
    {
        get
        {
            if (_runs.Count == 0)
            {
                return null;
            }

            return _runs[_runs.Count - 1];
        }
    }

    public long NextVirtualCluster
    {
        get
        {
            if (_runs.Count == 0)
            {
                return 0;
            }

            var lastRun = _runs.Count - 1;
            return _runs[lastRun].StartVcn + _runs[lastRun].Length;
        }
    }

    public int FindDataRun(long vcn, int startIdx)
    {
        var numRuns = _runs.Count;
        if (numRuns > 0)
        {
            var run = _runs[numRuns - 1];
            if (vcn >= run.StartVcn)
            {
                if (run.StartVcn + run.Length > vcn)
                {
                    return numRuns - 1;
                }

                throw new IOException("Looking for VCN outside of data runs");
            }

            // Callers walking forward usually want the current or next run. An
            // independent progress boundary can start anywhere in a fragmented file.
            int low = startIdx, high = numRuns - 1;
            if (low > high) throw new IOException("Looking for VCN outside of data runs");
            if (low == high || _runs[low + 1].StartVcn > vcn) return low;
            ++low;
            if (_runs[low + 1].StartVcn > vcn) return low;
            while (high - low > 1)
            {
                int mid = low + (high - low) / 2;
                if (_runs[mid].StartVcn <= vcn) low = mid;
                else high = mid;
            }
            return low;
        }

        throw new IOException("Looking for VCN outside of data runs");
    }

    internal void Append(DataRun rawRun, NonResidentAttributeRecord attributeExtent)
    {
        var last = Last;
        var baseLcn = last != null && last.AttributeExtent == attributeExtent ? last.StartLcn : 0;
        _runs.Add(new CookedDataRun(rawRun, NextVirtualCluster, baseLcn, attributeExtent));
    }

    internal void Append(IEnumerable<DataRun> rawRuns, NonResidentAttributeRecord attributeExtent)
    {
        foreach (var run in rawRuns)
        {
            Append(run, attributeExtent);
        }
    }

    internal void MakeSparse(int index)
    {
        if (index < _firstDirty)
        {
            _firstDirty = index;
        }

        if (index > _lastDirty)
        {
            _lastDirty = index;
        }

        var run = _runs[index];
        var prevLcn = index == 0 || _runs[index - 1].AttributeExtent != run.AttributeExtent
            ? 0 : _runs[index - 1].StartLcn;

        if (run.IsSparse)
        {
            throw new ArgumentException("Run is already sparse", nameof(index));
        }

        var extent = run.AttributeExtent;
        var rawIndex = extent.DataRuns.IndexOf(run.DataRun);
        if (rawIndex < 0) throw new IOException("Missing extent mapping during release");
        var replacement = new CookedDataRun(new DataRun(0, run.Length, true), run.StartVcn, prevLcn, extent);
        _runs[index] = replacement;
        extent.DataRuns[rawIndex] = replacement.DataRun;

        RebaseFollowingRuns(index + 1, run.AttributeExtent, prevLcn);
    }

    internal void MakeNonSparse(int index, ClusterReservation reservation)
    {
        var cursor = new ClusterReservation.Cursor(reservation);
        InstallSegment(index, reservation, ref cursor);
        if (!cursor.AtEnd) throw new IOException("Reservation exceeds its target mapping");
    }

    internal void InstallSegment(int index, ClusterReservation reservation, ref ClusterReservation.Cursor cursor)
    {
        var run = _runs[index];
        var extent = run.AttributeExtent;
        var insertAt = extent.DataRuns.IndexOf(run.DataRun);
        if (!run.IsSparse || insertAt < 0 ||
            reservation.State is not (ClusterReservation.Ownership.Confirmed or ClusterReservation.Ownership.Installing))
            throw new IOException("Missing sparse mapping at reservation handoff");

        var measure = cursor;
        var remaining = run.Length;
        int count = 0;
        while (remaining > 0)
        {
            remaining -= measure.Take(remaining).Count;
            ++count;
        }
        var replacements = new CookedDataRun[count];
        var lcn = run.StartLcn;
        var vcn = run.StartVcn;
        for (var i = 0; i < replacements.Length; i++)
        {
            var range = cursor.Take(run.StartVcn + run.Length - vcn);
            var raw = new DataRun(checked(range.Offset - lcn), range.Count, false);
            replacements[i] = new CookedDataRun(raw, vcn, lcn, extent);
            lcn = replacements[i].StartLcn;
            vcn = checked(vcn + raw.RunLength);
        }

        ReserveSlots(_runs, replacements.Length - 1);
        ReserveSlots(extent.DataRuns, replacements.Length - 1);
        reservation.State = ClusterReservation.Ownership.Installing;
        _firstDirty = Math.Min(_firstDirty, index);
        _lastDirty = Math.Max(_lastDirty, index + replacements.Length - 1);
        _runs[index] = replacements[0];
        extent.DataRuns[insertAt] = replacements[0].DataRun;
        for (var i = 1; i < replacements.Length; i++)
        {
            _runs.Insert(index + i, replacements[i]);
            extent.DataRuns.Insert(insertAt + i, replacements[i].DataRun);
        }
        RebaseFollowingRuns(index + replacements.Length, extent, lcn);
    }

    private static void ReserveSlots<T>(List<T> list, int extra)
    {
        var required = checked(list.Count + extra);
        if (required > list.Capacity)
            list.Capacity = Math.Max(required, (int)Math.Min(int.MaxValue, 2L * list.Capacity));
    }

    // Sparse runs carry the preceding stored LCN within their owning extent.
    private void RebaseFollowingRuns(int index, NonResidentAttributeRecord extent, long lcn)
    {
        for (var i = index; i < _runs.Count && _runs[i].AttributeExtent == extent; ++i)
        {
            if (_runs[i].IsSparse)
            {
                _runs[i].StartLcn = lcn;
            }
            else
            {
                _runs[i].DataRun.RunOffset = _runs[i].StartLcn - lcn;
                break;
            }
        }
    }

    internal void SplitRun(int runIdx, long vcn)
    {
        if (runIdx < _firstDirty)
        {
            _firstDirty = runIdx;
        }

        if (runIdx > _lastDirty)
        {
            _lastDirty = runIdx;
        }

        var run = _runs[runIdx];

        if (run.StartVcn >= vcn || run.StartVcn + run.Length <= vcn)
        {
            throw new ArgumentException("Attempt to split run outside of it's range", nameof(vcn));
        }

        var distance = vcn - run.StartVcn;
        var offset = run.IsSparse ? 0 : distance;
        var newRun = new CookedDataRun(new DataRun(offset, run.Length - distance, run.IsSparse), vcn,
            run.StartLcn, run.AttributeExtent);

        var extentRuns = run.AttributeExtent.DataRuns;
        var extentIndex = extentRuns.IndexOf(run.DataRun);
        if (extentIndex < 0) throw new IOException("Missing extent mapping at run split");
        ReserveSlots(_runs, 1);
        ReserveSlots(extentRuns, 1);
        run.Length = distance;

        _runs.Insert(runIdx + 1, newRun);
        extentRuns.Insert(extentIndex + 1, newRun.DataRun);

        RebaseFollowingRuns(runIdx + 2, run.AttributeExtent, newRun.StartLcn);
    }

    /// <summary>
    /// Truncates the set of data runs.
    /// </summary>
    /// <param name="index">The first run to be truncated.</param>
    internal void TruncateAt(int index)
    {
        for (int i = _runs.Count - 1; i >= index; --i)
        {
            var run = _runs[i];
            var extentRuns = run.AttributeExtent.DataRuns;
            int last = extentRuns.Count - 1;
            if (last < 0 || extentRuns[last] != run.DataRun)
                throw new IOException("Missing extent mapping during tail truncation");
            extentRuns.RemoveAt(last);
            _runs.RemoveAt(i);
        }
    }

    internal void CollapseRuns()
    {
        var i = _firstDirty > 1 ? _firstDirty - 1 : 0;
        while (i < _runs.Count - 1 && i <= _lastDirty + 1)
        {
            // Mapping-pair offsets restart at zero in each attribute extent.
            if (_runs[i].AttributeExtent != _runs[i + 1].AttributeExtent)
            {
                ++i;
                continue;
            }

            if (_runs[i].IsSparse && _runs[i + 1].IsSparse)
            {
                _runs[i].Length += _runs[i + 1].Length;
                _runs[i + 1].AttributeExtent.RemoveRun(_runs[i + 1].DataRun);
                _runs.RemoveAt(i + 1);
            }
            else if (!_runs[i].IsSparse && !_runs[i + 1].IsSparse &&
                     _runs[i].StartLcn + _runs[i].Length == _runs[i + 1].StartLcn)
            {
                _runs[i].Length += _runs[i + 1].Length;
                _runs[i + 1].AttributeExtent.RemoveRun(_runs[i + 1].DataRun);
                _runs.RemoveAt(i + 1);

                RebaseFollowingRuns(i + 1, _runs[i].AttributeExtent, _runs[i].StartLcn);
            }
            else
            {
                ++i;
            }
        }

        _firstDirty = int.MaxValue;
        _lastDirty = 0;
    }
}