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

using DiscUtils.Streams;
using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace DiscUtils.Ntfs;

internal class ClusterBitmap : IDisposable
{
    private readonly File _file;
    private readonly NtfsAttribute _allocationMap;
    private bool _fragmentedDiskMode;

    private long _nextDataCluster;

    private long? _usedClusters;

    public ClusterBitmap(File file)
    {
        _file = file;
        _allocationMap = file.GetAttribute(AttributeType.Data, null);
        Bitmap = new Bitmap(
            _file.OpenStream(AttributeType.Data, null, FileAccess.ReadWrite),
            MathUtilities.Ceil(file.Context.BiosParameterBlock.TotalSectors64,
                file.Context.BiosParameterBlock.SectorsPerCluster), file.Context.State, file.Context.BiosParameterBlock.BytesPerSector);
    }

    // Only whole clusters before the backup boot sector belong to this volume.
    internal long TotalClusters => Math.Min(
        _file.Context.BiosParameterBlock.TotalSectors64 / _file.Context.BiosParameterBlock.SectorsPerCluster,
        _file.Context.RawStream.Length / _file.Context.BiosParameterBlock.BytesPerCluster);

    internal Bitmap Bitmap { get; private set; }

    public long GetUsedClustersCount()
    {
        _file.State.ThrowIfFaulted();
        if (_usedClusters is null)
        {
            long usedClusters = 0;
            long processed = 0;

            var clusters = TotalClusters;
            var bytes = Math.Min(Bitmap.Size, MathUtilities.Ceil(clusters, 8));
            var bufferSize = (int)Math.Min(4 * Sizes.OneMiB, bytes);
            var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
            try
            {
                while (processed < bytes)
                {
                    var count = Bitmap.GetBytes(processed, buffer, 0, (int)Math.Min(bufferSize, bytes - processed));
                    if (count == 0)
                    {
                        throw new EndOfStreamException("Unexpected end of cluster bitmap");
                    }

                    if (processed + count == clusters / 8 + 1 && clusters % 8 != 0)
                    {
                        buffer[count - 1] &= (byte)((1 << (int)(clusters % 8)) - 1);
                    }

                    usedClusters += BitCounter.Count(buffer, 0, count);
                    processed += count;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            _usedClusters = usedClusters;
        }

        return _usedClusters.Value;
    }

    public void Dispose()
    {
        if (Bitmap != null)
        {
            Bitmap.Dispose();
            Bitmap = null;
        }
    }

    /// <summary>
    /// Allocates clusters from the disk.
    /// </summary>
    /// <param name="count">The number of clusters to allocate.</param>
    /// <param name="proposedStart">The proposed start cluster (or -1).</param>
    /// <param name="isMft"><c>true</c> if this attribute is the $MFT\$DATA attribute.</param>
    /// <param name="currentAllocation">The number of clusters currently allocated to the file,
    /// before this allocation.</param>
    /// <param name="heldOwner">The file the clusters are for. Its held clusters are used before free ones.</param>
    /// <returns>The list of cluster allocations.</returns>
    public ClusterReservation AllocateClusters(long count, long proposedStart, bool isMft, long currentAllocation, File heldOwner = null)
    {
        _file.State.ThrowIfFaulted();
        var result = new ClusterReservation();

        long numHeld, numFound;
        try
        {
            numFound = numHeld = TakeHeld(result, heldOwner, count, ref proposedStart);
            if (numFound < count)
            {
                numFound += FindAllocation(count - numFound, proposedStart, isMft, currentAllocation, result);
            }

            if (numFound < count)
            {
                throw new IOException("Out of disk space");
            }
        }
        catch (Exception error)
        {
            CancelReservation(result, error);
            throw;
        }

        NoteFragmentation(numFound - numHeld, result.Count - result.HeldRanges);
        return result;
    }

    // A file's own held clusters are already marked allocated and counted as used, so taking them
    // back changes neither the bitmap nor the count. Until the file's records are rewritten they
    // can be given to no one else: a record on disk may still map them.
    private static long TakeHeld(ClusterReservation result, File owner, long count, ref long proposedStart)
    {
        long numFound = 0;
        while (owner != null && numFound < count && owner.HeldClusters.TryTake(count - numFound, proposedStart, out var range))
        {
            result.AddHeld(owner, range);
            numFound += range.Count;
            proposedStart = range.Offset + range.Count;
        }

        return numFound;
    }

    private void NoteFragmentation(long numFound, int ranges)
    {
        // If we found more than two clusters, or we have a fragmented result,
        // then switch out of trying to allocate contiguous ranges.  Similarly,
        // switch back if we found a reasonable quantity in a single span.
        if ((numFound > 4 && ranges == 1) || ranges > 1)
        {
            _fragmentedDiskMode = numFound / ranges < 4;
        }
    }

    private long FindAllocation(long count, long proposedStart, bool isMft, long currentAllocation,
        ClusterReservation result)
    {
        long numFound = 0;

        var totalClusters = TotalClusters;

        if (isMft)
        {
            // First, try to extend the existing cluster run (if available)
            if (proposedStart >= 0)
            {
                numFound += ExtendRun(count - numFound, result, proposedStart, totalClusters);
            }

            // The MFT grows sequentially across the disk
            if (numFound < count && !_fragmentedDiskMode)
            {
                numFound += FindClusters(count - numFound, result, 0, totalClusters, isMft, true, 0);
            }

            if (numFound < count)
            {
                numFound += FindClusters(count - numFound, result, 0, totalClusters, isMft, false, 0);
            }
        }
        else
        {
            // First, try to extend the existing cluster run (if available)
            if (proposedStart >= 0)
            {
                numFound += ExtendRun(count - numFound, result, proposedStart, totalClusters);
            }

            // Try to find a contiguous range
            if (numFound < count && !_fragmentedDiskMode)
            {
                numFound += FindClusters(count - numFound, result, totalClusters / 8, totalClusters, isMft, true,
                    currentAllocation / 4);
            }

            if (numFound < count)
            {
                numFound += FindClusters(count - numFound, result, totalClusters / 8, totalClusters, isMft, false, 0);
            }

            if (numFound < count)
            {
                numFound += FindClusters(count - numFound, result, totalClusters / 16, totalClusters / 8, isMft, false, 0);
            }

            if (numFound < count)
            {
                numFound += FindClusters(count - numFound, result, totalClusters / 32, totalClusters / 16, isMft, false,
                    0);
            }

            if (numFound < count)
            {
                numFound += FindClusters(count - numFound, result, 0, totalClusters / 32, isMft, false, 0);
            }
        }

        return numFound;
    }

    /// <summary>
    /// Allocates clusters from the disk.
    /// </summary>
    /// <param name="count">The number of clusters to allocate.</param>
    /// <param name="proposedStart">The proposed start cluster (or -1).</param>
    /// <param name="isMft"><c>true</c> if this attribute is the $MFT\$DATA attribute.</param>
    /// <param name="currentAllocation">The clusters already allocated before this request.</param>
    /// <param name="cancellationToken"></param>
    /// <param name="heldOwner">The file the clusters are for. Its held clusters are used before free ones.</param>
    /// <returns>The list of cluster allocations.</returns>
    public async ValueTask<ClusterReservation> AllocateClustersAsync(long count, long proposedStart, bool isMft, long currentAllocation, CancellationToken cancellationToken, File heldOwner = null)
    {
        _file.State.ThrowIfFaulted();
        cancellationToken.ThrowIfCancellationRequested();
        var result = new ClusterReservation();

        long numHeld, numFound;
        try
        {
            numFound = numHeld = TakeHeld(result, heldOwner, count, ref proposedStart);
            if (numFound < count)
            {
                numFound += await FindAllocationAsync(count - numFound, proposedStart, isMft, currentAllocation, result, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (numFound < count)
            {
                throw new IOException("Out of disk space");
            }
        }
        catch (Exception error)
        {
            await CancelReservationAsync(result, error).ConfigureAwait(false);
            throw;
        }

        NoteFragmentation(numFound - numHeld, result.Count - result.HeldRanges);
        return result;
    }

    private async ValueTask<long> FindAllocationAsync(long count, long proposedStart, bool isMft, long currentAllocation,
        ClusterReservation result, CancellationToken cancellationToken)
    {
        long numFound = 0;

        var totalClusters = TotalClusters;

        if (isMft)
        {
            // First, try to extend the existing cluster run (if available)
            if (proposedStart >= 0)
            {
                numFound += await ExtendRunAsync(count - numFound, result, proposedStart, totalClusters, cancellationToken).ConfigureAwait(false);
            }

            // The MFT grows sequentially across the disk
            if (numFound < count && !_fragmentedDiskMode)
            {
                numFound += await FindClustersAsync(count - numFound, result, 0, totalClusters, isMft, true, 0, cancellationToken).ConfigureAwait(false);
            }

            if (numFound < count)
            {
                numFound += await FindClustersAsync(count - numFound, result, 0, totalClusters, isMft, false, 0, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            // First, try to extend the existing cluster run (if available)
            if (proposedStart >= 0)
            {
                numFound += await ExtendRunAsync(count - numFound, result, proposedStart, totalClusters, cancellationToken).ConfigureAwait(false);
            }

            // Try to find a contiguous range
            if (numFound < count && !_fragmentedDiskMode)
            {
                numFound += await FindClustersAsync(count - numFound, result, totalClusters / 8, totalClusters, isMft, true,
                    currentAllocation / 4, cancellationToken).ConfigureAwait(false);
            }

            if (numFound < count)
            {
                numFound += await FindClustersAsync(count - numFound, result, totalClusters / 8, totalClusters, isMft, false, 0, cancellationToken).ConfigureAwait(false);
            }

            if (numFound < count)
            {
                numFound += await FindClustersAsync(count - numFound, result, totalClusters / 16, totalClusters / 8, isMft, false, 0, cancellationToken).ConfigureAwait(false);
            }

            if (numFound < count)
            {
                numFound += await FindClustersAsync(count - numFound, result, totalClusters / 32, totalClusters / 16, isMft, false,
                    0, cancellationToken).ConfigureAwait(false);
            }

            if (numFound < count)
            {
                numFound += await FindClustersAsync(count - numFound, result, 0, totalClusters / 32, isMft, false, 0, cancellationToken).ConfigureAwait(false);
            }
        }

        return numFound;
    }

    internal void MarkAllocated(long first, long count)
    {
        // Formatter bootstrap describes known storage, including the bitmap itself.
        _file.State.ThrowIfFaulted();
        Bitmap.MarkPresentRange(first, count);
        _usedClusters = null;
    }

    private Bitmap.Edit Prepare(long start, long remaining, bool allocate, Exception recoveryCause = null)
    {
        var count = Bitmap.BoundedCount(start, remaining);
        var lastByte = checked(start + count - 1) / 8;
        if (lastByte >= _allocationMap.PrimaryRecord.InitializedDataLength ||
            (_allocationMap.Flags & (AttributeFlags.Sparse | AttributeFlags.Compressed)) != 0)
        {
            // Growing or materializing the allocation map can itself ask for clusters.
            // No edit has been submitted. Previously confirmed ranges still have an owner.
            throw new IOException($"Volume bitmap edit at LCN {start} requires materializing its own storage");
        }
        var edit = Bitmap.Prepare(start, count, allocate);
        if (edit.ExtendTo != 0 || edit.Changed != edit.Count)
        {
            edit.Dispose();
            _usedClusters = null;
            // The volume allocation map must already describe an eligible cluster.
            // Extending it recursively while reserving that same storage has no safe owner.
            var error = new IOException($"Volume bitmap does not support the expected transition at LCN {start}");
            _file.State.SetFault("volume bitmap ownership", recoveryCause == null ? error : new AggregateException(recoveryCause, error));
            throw error;
        }
        return edit;
    }

    internal Bitmap.Edit PrepareRelease(long start, int count)
    {
        if (start < 0 || count <= 0 || start > TotalClusters - count)
        {
            var error = new IOException("Released range lies outside the volume");
            _file.State.SetFault("mapped cluster ownership", error);
            throw error;
        }
        return Prepare(start, count, false);
    }

    internal void CommitRelease(Bitmap.Edit edit, Exception recoveryCause = null)
    {
        try
        {
            Bitmap.Submit(edit, recoveryCause);
            _usedClusters -= edit.Count;
        }
        catch
        {
            _usedClusters = null;
            throw;
        }
    }

    internal async ValueTask CommitReleaseAsync(Bitmap.Edit edit, Exception recoveryCause = null)
    {
        try
        {
            await Bitmap.SubmitAsync(edit, recoveryCause).ConfigureAwait(false);
            _usedClusters -= edit.Count;
        }
        catch
        {
            _usedClusters = null;
            throw;
        }
    }

    // Frees clusters their owner detached earlier. Call only once no file record on disk maps them.
    // A completed edit leaves the held list before the next one starts.
    internal void ReleaseHeld(HeldClusters held)
    {
        while (!held.IsEmpty)
        {
            var range = held.Next;
            using var edit = Prepare(range.Offset, range.Count, false);
            CommitRelease(edit);
            held.RemoveNextPrefix(edit.Count);
        }
    }

    private void Reserve(ClusterReservation result, long start, long count)
    {
        result.BeginRange(start);
        while (count > 0)
        {
            using var edit = Prepare(start, count, true);
            Bitmap.Submit(edit);
            result.Confirm(edit.Count);
            _usedClusters += edit.Count;
            start += edit.Count;
            count -= edit.Count;
        }
    }

    private async ValueTask ReserveAsync(ClusterReservation result, long start, long count, CancellationToken token)
    {
        result.BeginRange(start);
        while (count > 0)
        {
            token.ThrowIfCancellationRequested();
            using var edit = Prepare(start, count, true);
            token.ThrowIfCancellationRequested();
            await Bitmap.SubmitAsync(edit).ConfigureAwait(false);
            result.Confirm(edit.Count);
            _usedClusters += edit.Count;
            start += edit.Count;
            count -= edit.Count;
        }
    }

    private bool CanCompensate(ClusterReservation reservation)
    {
        if (_file.State.IsFaulted)
        {
            _usedClusters = null;
            reservation.State = ClusterReservation.Ownership.Indeterminate;
            return false;
        }
        return reservation.State is ClusterReservation.Ownership.Pending or ClusterReservation.Ownership.Confirmed;
    }

    internal void CancelReservation(ClusterReservation reservation, Exception original)
    {
        if (!CanCompensate(reservation)) return;
        try
        {
            for (var i = 0; i < reservation.Count; i++)
            {
                if (reservation.ReturnHeld(i))
                {
                    continue;
                }

                while (reservation.Ranges[i].Count != 0)
                {
                    var range = reservation.Ranges[i];
                    using var edit = Prepare(range.Offset, range.Count, false, original);
                    CommitRelease(edit, original);
                    reservation.ReleasedPrefix(i, edit.Count);
                }
            }
            reservation.State = ClusterReservation.Ownership.Released;
        }
        catch (Exception cleanup)
        {
            throw FailedCleanup(reservation, original, cleanup);
        }
    }

    internal async ValueTask CancelReservationAsync(ClusterReservation reservation, Exception original)
    {
        if (!CanCompensate(reservation)) return;
        try
        {
            for (var i = 0; i < reservation.Count; i++)
            {
                if (reservation.ReturnHeld(i))
                {
                    continue;
                }

                while (reservation.Ranges[i].Count != 0)
                {
                    var range = reservation.Ranges[i];
                    using var edit = Prepare(range.Offset, range.Count, false, original);
                    await CommitReleaseAsync(edit, original).ConfigureAwait(false);
                    reservation.ReleasedPrefix(i, edit.Count);
                }
            }
            reservation.State = ClusterReservation.Ownership.Released;
        }
        catch (Exception cleanup)
        {
            throw FailedCleanup(reservation, original, cleanup);
        }
    }

    private AggregateException FailedCleanup(ClusterReservation reservation, Exception original, Exception cleanup)
    {
        var failure = new AggregateException("Unable to release known NTFS cluster reservations", original, cleanup);
        reservation.State = ClusterReservation.Ownership.Indeterminate;
        _usedClusters = null;
        _file.State.SetFault("allocation compensation", failure);
        return failure;
    }

    /// <summary>
    /// Sets the total number of clusters managed in the volume.
    /// </summary>
    /// <param name="numClusters">Total number of clusters in the volume.</param>
    /// <remarks>
    /// Any clusters represented in the bitmap beyond the total number in the volume are marked as in-use.
    /// </remarks>
    internal void SetTotalClusters(long numClusters)
    {
        _file.State.ThrowIfFaulted();
        var actualClusters = Bitmap.SetTotalEntries(numClusters);
        if (actualClusters != numClusters)
        {
            _usedClusters = null;

            Bitmap.MarkPresentRange(numClusters, actualClusters - numClusters);
        }
    }

    private long ExtendRun(long count, ClusterReservation result, long start, long end)
    {
        var focusCluster = start;
        while (focusCluster < end && focusCluster - start < count && !Bitmap.IsPresent(focusCluster))
        {
            ++focusCluster;
        }

        var numFound = focusCluster - start;

        if (numFound > 0)
        {
            Reserve(result, start, numFound);
        }

        return numFound;
    }

    private async ValueTask<long> ExtendRunAsync(long count, ClusterReservation result, long start, long end, CancellationToken cancellationToken)
    {
        var focusCluster = start;
        while (focusCluster < end && focusCluster - start < count && !Bitmap.IsPresent(focusCluster))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ++focusCluster;
        }

        var numFound = focusCluster - start;

        if (numFound > 0)
        {
            await ReserveAsync(result, start, numFound, cancellationToken).ConfigureAwait(false);
        }

        return numFound;
    }

    /// <summary>
    /// Finds one or more free clusters in a range.
    /// </summary>
    /// <param name="count">The number of clusters required.</param>
    /// <param name="result">The list of clusters found (i.e. out param).</param>
    /// <param name="start">The first cluster in the range to look at.</param>
    /// <param name="end">The last cluster in the range to look at (exclusive).</param>
    /// <param name="isMft">Indicates if the clusters are for the MFT.</param>
    /// <param name="contiguous">Indicates if contiguous clusters are required.</param>
    /// <param name="headroom">Indicates how many clusters to skip before next allocation, to prevent fragmentation.</param>
    /// <returns>The number of clusters found in the range.</returns>
    private long FindClusters(long count, ClusterReservation result, long start, long end, bool isMft,
                              bool contiguous, long headroom)
    {
        long numFound = 0;

        long focusCluster;
        if (isMft)
        {
            focusCluster = start;
        }
        else
        {
            if (_nextDataCluster < start || _nextDataCluster >= end)
            {
                _nextDataCluster = start;
            }

            focusCluster = _nextDataCluster;
        }

        long numInspected = 0;
        while (numFound < count && focusCluster >= start && numInspected < end - start)
        {
            if (!Bitmap.IsPresent(focusCluster))
            {
                // Start of a run...
                var runStart = focusCluster;
                ++focusCluster;

                while (focusCluster < end && focusCluster - runStart < count - numFound && !Bitmap.IsPresent(focusCluster))
                {
                    ++focusCluster;
                    ++numInspected;
                }

                if (!contiguous || focusCluster - runStart == count - numFound)
                {
                    Reserve(result, runStart, focusCluster - runStart);
                    numFound += focusCluster - runStart;
                }
            }
            else
            {
                ++focusCluster;
            }

            ++numInspected;

            if (focusCluster >= end)
            {
                focusCluster = start;
            }
        }

        if (!isMft)
        {
            _nextDataCluster = focusCluster + headroom;
        }

        return numFound;
    }

    /// <summary>
    /// Finds one or more free clusters in a range.
    /// </summary>
    /// <param name="count">The number of clusters required.</param>
    /// <param name="result">The list of clusters found (i.e. out param).</param>
    /// <param name="start">The first cluster in the range to look at.</param>
    /// <param name="end">The last cluster in the range to look at (exclusive).</param>
    /// <param name="isMft">Indicates if the clusters are for the MFT.</param>
    /// <param name="contiguous">Indicates if contiguous clusters are required.</param>
    /// <param name="headroom">Indicates how many clusters to skip before next allocation, to prevent fragmentation.</param>
    /// <param name="cancellationToken"></param>
    /// <returns>The number of clusters found in the range.</returns>
    private async ValueTask<long> FindClustersAsync(long count, ClusterReservation result, long start, long end, bool isMft,
                              bool contiguous, long headroom, CancellationToken cancellationToken)
    {
        long numFound = 0;

        long focusCluster;
        if (isMft)
        {
            focusCluster = start;
        }
        else
        {
            if (_nextDataCluster < start || _nextDataCluster >= end)
            {
                _nextDataCluster = start;
            }

            focusCluster = _nextDataCluster;
        }

        long numInspected = 0;
        while (numFound < count && focusCluster >= start && numInspected < end - start)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Bitmap.IsPresent(focusCluster))
            {
                // Start of a run...
                var runStart = focusCluster;
                ++focusCluster;

                while (focusCluster < end && focusCluster - runStart < count - numFound && !Bitmap.IsPresent(focusCluster))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ++focusCluster;
                    ++numInspected;
                }

                if (!contiguous || focusCluster - runStart == count - numFound)
                {
                    await ReserveAsync(result, runStart, focusCluster - runStart, cancellationToken).ConfigureAwait(false);
                    numFound += focusCluster - runStart;
                }
            }
            else
            {
                ++focusCluster;
            }

            ++numInspected;

            if (focusCluster >= end)
            {
                focusCluster = start;
            }
        }

        if (!isMft)
        {
            _nextDataCluster = focusCluster + headroom;
        }

        return numFound;
    }
}
