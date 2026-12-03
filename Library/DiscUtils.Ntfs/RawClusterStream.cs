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
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Streams;
using DiscUtils.Streams.Compatibility;

namespace DiscUtils.Ntfs;

/// <summary>
/// Low-level non-resident attribute operations.
/// </summary>
/// <remarks>
/// Responsible for:
/// * Cluster Allocation / Release
/// * Reading clusters from disk
/// * Writing clusters to disk
/// * Substituting zeros for 'sparse'/'unallocated' clusters
/// Not responsible for:
/// * Compression / Decompression
/// * Extending attributes.
/// </remarks>
internal sealed class RawClusterStream : ClusterStream
{
    private readonly int _bytesPerCluster;
    private readonly INtfsContext _context;
    private readonly CookedDataRuns _cookedRuns;
    private readonly Stream _fsStream;
    private readonly bool _isMft;
    private readonly File _file;
    private readonly NtfsAttribute _attribute;
    internal long MappingVersion { get; private set; }

    public RawClusterStream(INtfsContext context, CookedDataRuns cookedRuns, bool isMft, File file, NtfsAttribute attribute)
    {
        _context = context;
        _cookedRuns = cookedRuns;
        _isMft = isMft;
        _file = file;
        _attribute = attribute;

        _fsStream = _context.RawStream;
        _bytesPerCluster = context.BiosParameterBlock.BytesPerCluster;
    }

    public override long AllocatedClusterCount
    {
        get
        {
            long total = 0;
            for (var i = 0; i < _cookedRuns.Count; ++i)
            {
                var run = _cookedRuns[i];
                total += run.IsSparse ? 0 : run.Length;
            }

            return total;
        }
    }

    public override IEnumerable<Range<long, long>> StoredClusters
    {
        get
        {
            Range<long, long> lastVcnRange = default;
            var ranges = new List<Range<long, long>>();

            var runCount = _cookedRuns.Count;
            for (var i = 0; i < runCount; i++)
            {
                var cookedRun = _cookedRuns[i];
                if (!cookedRun.IsSparse)
                {
                    var startPos = cookedRun.StartVcn;
                    if (lastVcnRange != default && lastVcnRange.Offset + lastVcnRange.Count == startPos)
                    {
                        lastVcnRange = new Range<long, long>(lastVcnRange.Offset,
                            lastVcnRange.Count + cookedRun.Length);
                        ranges[ranges.Count - 1] = lastVcnRange;
                    }
                    else
                    {
                        lastVcnRange = new Range<long, long>(cookedRun.StartVcn, cookedRun.Length);
                        ranges.Add(lastVcnRange);
                    }
                }
            }

            return ranges;
        }
    }

    public override bool IsClusterStored(long vcn)
    {
        var runIdx = _cookedRuns.FindDataRun(vcn, 0);
        return !_cookedRuns[runIdx].IsSparse;
    }

    public bool AreAllClustersStored(long vcn, int count)
    {
        var runIdx = 0;
        var focusVcn = vcn;
        while (focusVcn < vcn + count)
        {
            runIdx = _cookedRuns.FindDataRun(focusVcn, runIdx);

            var run = _cookedRuns[runIdx];
            if (run.IsSparse)
            {
                return false;
            }

            focusVcn = run.StartVcn + run.Length;
        }

        return true;
    }

    public override void ExpandToClusters(long numVirtualClusters, NonResidentAttributeRecord extent, bool allocate)
    {
        _context.State.ThrowIfFaulted();
        var startVcn = _cookedRuns.NextVirtualCluster;
        if (numVirtualClusters <= startVcn)
        {
            return;
        }

        extent ??= _cookedRuns.Last.AttributeExtent;
        var index = AppendSparseRun(numVirtualClusters - startVcn, extent);
        if (allocate)
        {
            try
            {
                AllocateClusters(startVcn, checked((int)(numVirtualClusters - startVcn)));
            }
            catch when (!_context.State.IsFaulted)
            {
                _cookedRuns.TruncateAt(index);
                throw;
            }
        }

        extent.LastVcn = numVirtualClusters - 1;
    }

    public override async ValueTask ExpandToClustersAsync(long numVirtualClusters, NonResidentAttributeRecord extent, bool allocate, CancellationToken cancellationToken)
    {
        _context.State.ThrowIfFaulted();
        var startVcn = _cookedRuns.NextVirtualCluster;
        if (numVirtualClusters <= startVcn)
        {
            return;
        }

        extent ??= _cookedRuns.Last.AttributeExtent;
        var index = AppendSparseRun(numVirtualClusters - startVcn, extent);
        if (allocate)
        {
            try
            {
                await AllocateClustersAsync(startVcn, checked((int)(numVirtualClusters - startVcn)), cancellationToken).ConfigureAwait(false);
            }
            catch when (!_context.State.IsFaulted)
            {
                _cookedRuns.TruncateAt(index);
                throw;
            }
        }

        extent.LastVcn = numVirtualClusters - 1;
    }

    private int AppendSparseRun(long count, NonResidentAttributeRecord extent)
    {
        var index = _cookedRuns.Count;
        var run = new DataRun(0, count, true);
        extent.DataRuns.Add(run);
        _cookedRuns.Append(run, extent);
        return index;
    }

    public override void TruncateToClusters(long numVirtualClusters)
    {
        _context.State.ThrowIfFaulted();
        var end = _cookedRuns.NextVirtualCluster;
        if (numVirtualClusters >= end) return;
        for (long cursor = numVirtualClusters; cursor < end;)
        {
            var count = (int)Math.Min(end - cursor, int.MaxValue);
            ReleaseClusters(cursor, count);
            cursor += count;
        }
        TrimVirtualSuffix(numVirtualClusters);
    }

    public override async ValueTask TruncateToClustersAsync(long numVirtualClusters, CancellationToken cancellationToken)
    {
        _context.State.ThrowIfFaulted();
        cancellationToken.ThrowIfCancellationRequested();
        var end = _cookedRuns.NextVirtualCluster;
        if (numVirtualClusters >= end) return;
        for (long cursor = numVirtualClusters; cursor < end;)
        {
            var count = (int)Math.Min(end - cursor, int.MaxValue);
            await ReleaseClustersAsync(cursor, count, cancellationToken).ConfigureAwait(false);
            cursor += count;
        }
        TrimVirtualSuffix(numVirtualClusters);
    }

    private void TrimVirtualSuffix(long numVirtualClusters)
    {
        var index = _cookedRuns.FindDataRun(numVirtualClusters, 0);
        if (numVirtualClusters != _cookedRuns[index].StartVcn)
        {
            _cookedRuns.SplitRun(index, numVirtualClusters);
            ++index;
        }
        _cookedRuns.TruncateAt(index);
    }

    // Split only runs whose ownership will change. A release must also end at
    // the boundary of the bitmap edit that makes the detached clusters reusable.
    private CookedDataRun IsolateSegment(ref int index, long start, long end, bool releasing)
    {
        var run = _cookedRuns[index];
        if (start != run.StartVcn)
        {
            _cookedRuns.SplitRun(index, start);
            run = _cookedRuns[++index];
        }
        var length = Math.Min(end - start, run.Length);
        if (releasing)
            length = _context.ClusterBitmap.Bitmap.BoundedCount(run.StartLcn, length);
        if (length < run.Length)
            _cookedRuns.SplitRun(index, start + length);
        return run;
    }

    private long ProposedStart(int index)
    {
        for (var i = index - 1; i >= 0; --i)
            if (!_cookedRuns[i].IsSparse)
                return _cookedRuns[i].StartLcn + _cookedRuns[i].Length;
        return -1;
    }

    public int AllocateClusters(long startVcn, int count)
    {
        _context.State.ThrowIfFaulted();
        var end = checked(startVcn + count);
        if (startVcn < 0 || count < 0 || end > _cookedRuns.NextVirtualCluster)
        {
            throw new IOException("Attempt to allocate unknown clusters");
        }

        var totalAllocated = 0;
        var runIdx = 0;

        var focus = startVcn;
        while (focus < end)
        {
            runIdx = _cookedRuns.FindDataRun(focus, runIdx);
            var run = _cookedRuns[runIdx];

            if (run.IsSparse)
            {
                run = IsolateSegment(ref runIdx, focus, end, false);
                var alloced = _context.ClusterBitmap.AllocateClusters(run.Length, ProposedStart(runIdx), _isMft,
                                                          AllocatedClusterCount);

                try
                {
                    StoreAllocatedRuns(runIdx, alloced);
                }
                catch (Exception error)
                {
                    _context.ClusterBitmap.CancelReservation(alloced, error);
                    throw;
                }

                totalAllocated += (int)run.Length;
                focus += run.Length;
            }
            else
            {
                focus = run.StartVcn + run.Length;
            }
        }

        return totalAllocated;
    }

    private void StoreAllocatedRuns(int runIdx, ClusterReservation reservation)
    {
        var target = _cookedRuns[runIdx];
        try
        {
            _cookedRuns.MakeNonSparse(runIdx, reservation);
            MappingChanged(target.StartVcn, target.Length);
            reservation.State = ClusterReservation.Ownership.Transferred;
        }
        catch (Exception error) when (reservation.State == ClusterReservation.Ownership.Installing)
        {
            reservation.State = ClusterReservation.Ownership.Indeterminate;
            _context.State.SetFault($"installing cluster reservation at VCN {target.StartVcn}", error);
            throw;
        }
    }

    internal int RunLength(long vcn, int maximum, out bool stored)
    {
        var run = _cookedRuns[_cookedRuns.FindDataRun(vcn, 0)];
        stored = !run.IsSparse;
        return (int)Math.Min(maximum, run.StartVcn + run.Length - vcn);
    }

    internal void WritePrivateClusters(long start, int count, ReadOnlySpan<byte> payload)
    {
        var index = _cookedRuns.FindDataRun(start, 0);
        var receipt = _context.ClusterBitmap.AllocateClusters(count, ProposedStart(index), _isMft, AllocatedClusterCount);
        try
        {
            receipt.Populate(_context, payload);
            InstallPrivate(start, count, index, receipt);
        }
        catch (Exception error)
        {
            _context.ClusterBitmap.CancelReservation(receipt, error);
            throw;
        }
    }

    internal async ValueTask WritePrivateClustersAsync(long start, int count, ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        var index = _cookedRuns.FindDataRun(start, 0);
        var receipt = await _context.ClusterBitmap.AllocateClustersAsync(count, ProposedStart(index), _isMft,
            AllocatedClusterCount, token).ConfigureAwait(false);
        try
        {
            await receipt.PopulateAsync(_context, payload, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            InstallPrivate(start, count, index, receipt);
        }
        catch (Exception error)
        {
            await _context.ClusterBitmap.CancelReservationAsync(receipt, error).ConfigureAwait(false);
            throw;
        }
    }

    private void InstallPrivate(long start, int count, int index, ClusterReservation receipt)
    {
        var end = checked(start + count);
        var cursor = new ClusterReservation.Cursor(receipt);
        try
        {
            for (var vcn = start; vcn < end;)
            {
                index = _cookedRuns.FindDataRun(vcn, index);
                var run = IsolateSegment(ref index, vcn, end, false);
                _cookedRuns.InstallSegment(index, receipt, ref cursor);
                MappingChanged(vcn, run.Length);
                vcn += run.Length;
            }
            if (!cursor.AtEnd) throw new IOException("Private reservation exceeds its target mapping");
            receipt.State = ClusterReservation.Ownership.Transferred;
        }
        catch (Exception error) when (receipt.State == ClusterReservation.Ownership.Installing)
        {
            receipt.State = ClusterReservation.Ownership.Indeterminate;
            _context.State.SetFault($"installing private storage at VCN {start}", error);
            throw;
        }
    }

    private void MappingChanged(long vcn, long delta)
    {
        ++MappingVersion;
        if ((_attribute.Flags & (AttributeFlags.Sparse | AttributeFlags.Compressed)) != 0)
        {
            var primary = (NonResidentAttributeRecord)_attribute.PrimaryRecord;
            var size = checked(primary.CompressedDataSize + delta * _bytesPerCluster);
            if (size < 0) throw new IOException("Mapped release exceeds recorded physical size");
            primary.CompressedDataSize = size;
        }
        _file.MarkMftRecordDirty();
    }

    public async ValueTask<int> AllocateClustersAsync(long startVcn, int count, CancellationToken cancellationToken)
    {
        _context.State.ThrowIfFaulted();
        cancellationToken.ThrowIfCancellationRequested();
        var end = checked(startVcn + count);
        if (startVcn < 0 || count < 0 || end > _cookedRuns.NextVirtualCluster)
        {
            throw new IOException("Attempt to allocate unknown clusters");
        }

        var totalAllocated = 0;
        var runIdx = 0;

        var focus = startVcn;
        while (focus < end)
        {
            cancellationToken.ThrowIfCancellationRequested();
            runIdx = _cookedRuns.FindDataRun(focus, runIdx);
            var run = _cookedRuns[runIdx];

            if (run.IsSparse)
            {
                run = IsolateSegment(ref runIdx, focus, end, false);
                var alloced = await _context.ClusterBitmap.AllocateClustersAsync(run.Length, ProposedStart(runIdx), _isMft,
                                                          AllocatedClusterCount, cancellationToken).ConfigureAwait(false);

                try
                {
                    StoreAllocatedRuns(runIdx, alloced);
                }
                catch (Exception error)
                {
                    await _context.ClusterBitmap.CancelReservationAsync(alloced, error).ConfigureAwait(false);
                    throw;
                }

                totalAllocated += (int)run.Length;
                focus += run.Length;
            }
            else
            {
                focus = run.StartVcn + run.Length;
            }
        }

        return totalAllocated;
    }

    public int ReleaseClusters(long startVcn, int count)
    {
        _context.State.ThrowIfFaulted();
        var runIdx = 0;

        var end = checked(startVcn + count);
        var totalReleased = 0;

        var focus = startVcn;
        while (focus < end)
        {
            runIdx = _cookedRuns.FindDataRun(focus, runIdx);
            var run = _cookedRuns[runIdx];

            if (run.IsSparse)
            {
                focus = run.StartVcn + run.Length;
            }
            else
            {
                run = IsolateSegment(ref runIdx, focus, end, true);
                using var edit = _context.ClusterBitmap.PrepareRelease(run.StartLcn, checked((int)run.Length));
                try
                {
                    _cookedRuns.MakeSparse(runIdx);
                    MappingChanged(run.StartVcn, -run.Length);
                    _context.ClusterBitmap.CommitRelease(edit);
                }
                catch (Exception error)
                {
                    _context.State.SetFault($"detaching VCN {run.StartVcn} from LCN {run.StartLcn}", error);
                    throw;
                }
                totalReleased += (int)run.Length;

                focus += run.Length;
            }
        }

        return totalReleased;
    }

    public async ValueTask<int> ReleaseClustersAsync(long startVcn, int count, CancellationToken cancellationToken)
    {
        _context.State.ThrowIfFaulted();
        cancellationToken.ThrowIfCancellationRequested();
        var runIdx = 0;

        var end = checked(startVcn + count);
        var totalReleased = 0;

        var focus = startVcn;
        while (focus < end)
        {
            cancellationToken.ThrowIfCancellationRequested();
            runIdx = _cookedRuns.FindDataRun(focus, runIdx);
            var run = _cookedRuns[runIdx];

            if (run.IsSparse)
            {
                focus = run.StartVcn + run.Length;
            }
            else
            {
                run = IsolateSegment(ref runIdx, focus, end, true);
                using var edit = _context.ClusterBitmap.PrepareRelease(run.StartLcn, checked((int)run.Length));
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    _cookedRuns.MakeSparse(runIdx);
                    MappingChanged(run.StartVcn, -run.Length);
                    await _context.ClusterBitmap.CommitReleaseAsync(edit).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    _context.State.SetFault($"detaching VCN {run.StartVcn} from LCN {run.StartLcn}", error);
                    throw;
                }
                totalReleased += (int)run.Length;

                focus += run.Length;
            }
        }

        return totalReleased;
    }

    public override void ReadClusters(long startVcn, int count, byte[] buffer, int offset)
    {
        StreamUtilities.AssertBufferParameters(buffer, offset, count * _bytesPerCluster);

        var runIdx = 0;
        var totalRead = 0;
        while (totalRead < count)
        {
            var focusVcn = startVcn + totalRead;

            runIdx = _cookedRuns.FindDataRun(focusVcn, runIdx);
            var run = _cookedRuns[runIdx];

            var toRead = (int)Math.Min(count - totalRead, run.Length - (focusVcn - run.StartVcn));

            if (run.IsSparse)
            {
                Array.Clear(buffer, offset + totalRead * _bytesPerCluster, toRead * _bytesPerCluster);
            }
            else
            {
                var lcn = _cookedRuns[runIdx].StartLcn + (focusVcn - run.StartVcn);
                _fsStream.Position = lcn * _bytesPerCluster;
                _fsStream.ReadExactly(buffer, offset + totalRead * _bytesPerCluster, toRead * _bytesPerCluster);
            }

            totalRead += toRead;
        }
    }

    public override void ReadClusters(long startVcn, int count, Span<byte> buffer)
    {
        var runIdx = 0;
        var totalRead = 0;
        while (totalRead < count)
        {
            var focusVcn = startVcn + totalRead;

            runIdx = _cookedRuns.FindDataRun(focusVcn, runIdx);
            var run = _cookedRuns[runIdx];

            var toRead = (int)Math.Min(count - totalRead, run.Length - (focusVcn - run.StartVcn));

            if (run.IsSparse)
            {
                buffer.Slice(totalRead * _bytesPerCluster, toRead * _bytesPerCluster).Clear();
            }
            else
            {
                var lcn = _cookedRuns[runIdx].StartLcn + (focusVcn - run.StartVcn);
                _fsStream.Position = lcn * _bytesPerCluster;
                _fsStream.ReadExactly(buffer.Slice(totalRead * _bytesPerCluster, toRead * _bytesPerCluster));
            }

            totalRead += toRead;
        }
    }

    public override async ValueTask ReadClustersAsync(long startVcn, int count, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var runIdx = 0;
        var totalRead = 0;
        while (totalRead < count)
        {
            _context.State.ThrowIfFaulted();
            cancellationToken.ThrowIfCancellationRequested();
            var focusVcn = startVcn + totalRead;

            runIdx = _cookedRuns.FindDataRun(focusVcn, runIdx);
            var run = _cookedRuns[runIdx];

            var toRead = (int)Math.Min(count - totalRead, run.Length - (focusVcn - run.StartVcn));

            if (run.IsSparse)
            {
                buffer.Slice(totalRead * _bytesPerCluster, toRead * _bytesPerCluster).Span.Clear();
            }
            else
            {
                var lcn = _cookedRuns[runIdx].StartLcn + (focusVcn - run.StartVcn);
                _fsStream.Position = lcn * _bytesPerCluster;
                await _fsStream.ReadExactlyAsync(buffer.Slice(totalRead * _bytesPerCluster, toRead * _bytesPerCluster), cancellationToken).ConfigureAwait(false);
            }

            totalRead += toRead;
        }
    }

    public override int WriteClusters(long startVcn, int count, byte[] buffer, int offset)
    {
        StreamUtilities.AssertBufferParameters(buffer, offset, count * _bytesPerCluster);

        var runIdx = 0;
        var totalWritten = 0;
        while (totalWritten < count)
        {
            var focusVcn = startVcn + totalWritten;

            runIdx = _cookedRuns.FindDataRun(focusVcn, runIdx);
            var run = _cookedRuns[runIdx];

            if (run.IsSparse)
            {
                throw new NotImplementedException("Writing to sparse datarun");
            }

            var toWrite = (int)Math.Min(count - totalWritten, run.Length - (focusVcn - run.StartVcn));

            var lcn = _cookedRuns[runIdx].StartLcn + (focusVcn - run.StartVcn);
            _fsStream.Position = lcn * _bytesPerCluster;
            _fsStream.Write(buffer, offset + totalWritten * _bytesPerCluster, toWrite * _bytesPerCluster);

            totalWritten += toWrite;
        }

        return 0;
    }

    public override int WriteClusters(long startVcn, int count, ReadOnlySpan<byte> buffer)
    {
        var runIdx = 0;
        var totalWritten = 0;
        while (totalWritten < count)
        {
            var focusVcn = startVcn + totalWritten;

            runIdx = _cookedRuns.FindDataRun(focusVcn, runIdx);
            var run = _cookedRuns[runIdx];

            if (run.IsSparse)
            {
                throw new NotImplementedException("Writing to sparse datarun");
            }

            var toWrite = (int)Math.Min(count - totalWritten, run.Length - (focusVcn - run.StartVcn));

            var lcn = _cookedRuns[runIdx].StartLcn + (focusVcn - run.StartVcn);
            _fsStream.Position = lcn * _bytesPerCluster;
            _fsStream.Write(buffer.Slice(totalWritten * _bytesPerCluster, toWrite * _bytesPerCluster));

            totalWritten += toWrite;
        }

        return 0;
    }

    public override async ValueTask<int> WriteClustersAsync(long startVcn, int count, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        var runIdx = 0;
        var totalWritten = 0;
        while (totalWritten < count)
        {
            var focusVcn = startVcn + totalWritten;

            runIdx = _cookedRuns.FindDataRun(focusVcn, runIdx);
            var run = _cookedRuns[runIdx];

            if (run.IsSparse)
            {
                throw new NotImplementedException("Writing to sparse datarun");
            }

            var toWrite = (int)Math.Min(count - totalWritten, run.Length - (focusVcn - run.StartVcn));

            var lcn = _cookedRuns[runIdx].StartLcn + (focusVcn - run.StartVcn);
            _fsStream.Position = lcn * _bytesPerCluster;
            await _fsStream.WriteAsync(buffer.Slice(totalWritten * _bytesPerCluster, toWrite * _bytesPerCluster), cancellationToken).ConfigureAwait(false);

            totalWritten += toWrite;
        }

        return 0;
    }

    public override int ClearClusters(long startVcn, int count)
    {
        var zeroBuffer = ArrayPool<byte>.Shared.Rent(16 * _bytesPerCluster);
        try
        {
            zeroBuffer.AsSpan(0, 16 * _bytesPerCluster).Clear();

            var clustersAllocated = 0;

            var numWritten = 0;
            while (numWritten < count)
            {
                var toWrite = Math.Min(count - numWritten, 16);

                clustersAllocated += WriteClusters(startVcn + numWritten, toWrite, zeroBuffer, 0);

                numWritten += toWrite;
            }

            return -clustersAllocated;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(zeroBuffer);
        }
    }

    public override async ValueTask<int> ClearClustersAsync(long startVcn, int count, CancellationToken cancellationToken)
    {
        var zeroBuffer = ArrayPool<byte>.Shared.Rent(16 * _bytesPerCluster);
        try
        {
            zeroBuffer.AsMemory(0, 16 * _bytesPerCluster).Span.Clear();

            var clustersAllocated = 0;

            var numWritten = 0;
            while (numWritten < count)
            {
                var toWrite = Math.Min(count - numWritten, 16);

                clustersAllocated += await WriteClustersAsync(startVcn + numWritten, toWrite, zeroBuffer, cancellationToken).ConfigureAwait(false);

                numWritten += toWrite;
            }

            return -clustersAllocated;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(zeroBuffer);
        }
    }
}