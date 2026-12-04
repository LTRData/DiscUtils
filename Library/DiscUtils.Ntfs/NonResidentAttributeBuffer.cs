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
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Streams;

namespace DiscUtils.Ntfs;

internal class NonResidentAttributeBuffer : NonResidentDataBuffer
{
    private readonly NtfsAttribute _attribute;
    private readonly File _file;

    public NonResidentAttributeBuffer(File file, NtfsAttribute attribute)
        : base(file.Context, CookRuns(attribute), file.IndexInMft == MasterFileTable.MftIndex, file, attribute)
    {
        _file = file;
        _attribute = attribute;

        _activeStream = (attribute.Flags & (AttributeFlags.Compressed | AttributeFlags.Sparse)) switch
        {
            AttributeFlags.Sparse => new SparseClusterStream(_attribute, _rawStream, (int)_bytesPerCluster),
            AttributeFlags.Compressed or (AttributeFlags.Compressed | AttributeFlags.Sparse) =>
                new CompressedClusterStream(_context, _attribute, _rawStream),
            AttributeFlags.None => _rawStream,
            _ => throw new NotImplementedException($"Unhandled attribute type '{attribute.Flags}'"),
        };
    }

    public override bool CanWrite => !_sourceRecord.Retired && !_context.State.IsFaulted && _context.RawStream.CanWrite && _file != null;

    public override long Capacity
    {
        get
        {
            CheckRepresentation();
            return PrimaryAttributeRecord.DataLength;
        }
    }

    private NonResidentAttributeRecord PrimaryAttributeRecord => _attribute.PrimaryRecord as NonResidentAttributeRecord;

    /// <summary>
    /// Extends the mapping of a newly sparse or compressed attribute to a whole number of compression units.
    /// </summary>
    public void AlignVirtualClusterCount()
    {
        CheckRepresentation();
        _file.MarkMftRecordDirty();
        var clusters = Math.Max(MathUtilities.Ceil(_attribute.Length, _bytesPerCluster), _cookedRuns.NextVirtualCluster);
        _activeStream.ExpandToClusters(clusters, (NonResidentAttributeRecord)_attribute.LastExtent, false);

        // The allocated length is the mapped size: the highest VCN must stay below it.
        PrimaryAttributeRecord.AllocatedLength = checked(_cookedRuns.NextVirtualCluster * _bytesPerCluster);
    }

    /// <summary>
    /// Allocates the remainder of the final compression unit of an attribute that is about to be marked compressed.
    /// </summary>
    /// <param name="unitClusters">The compression unit size, in clusters.</param>
    /// <remarks>A unit that is only partly stored is read as compressed data. Existing data is uncompressed,
    /// so the final unit must be stored in full before the compressed flag is set.</remarks>
    public void CompleteFinalCompressionUnit(int unitClusters)
    {
        CheckRepresentation();
        if (_activeStream != _rawStream)
        {
            throw new InvalidOperationException("Attribute is already sparse or compressed");
        }

        var current = _cookedRuns.NextVirtualCluster;
        var aligned = MathUtilities.RoundUp(current, unitClusters);
        if (aligned == current)
        {
            return;
        }

        _file.MarkMftRecordDirty();
        _rawStream.ExpandToClusters(aligned, (NonResidentAttributeRecord)_attribute.LastExtent, true);
        PrimaryAttributeRecord.AllocatedLength = checked(_cookedRuns.NextVirtualCluster * _bytesPerCluster);
        _cookedRuns.CollapseRuns();
    }

    public override void SetCapacity(long value)
    {
        if (!CanWrite)
        {
            CheckRepresentation();
            throw new IOException("Attempt to change length of file not opened for write");
        }

        if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
        if (value == Capacity)
        {
            return;
        }

        _file.MarkMftRecordDirty();

        var newClusterCount = MathUtilities.Ceil(value, _bytesPerCluster);
        var coverage = _activeStream == _rawStream ? newClusterCount :
            MathUtilities.RoundUp(newClusterCount, _attribute.CompressionUnitSize);
        _ = checked(coverage * _bytesPerCluster);

        if (value < Capacity)
        {
            Truncate(value);
        }
        else
        {
            _activeStream.ExpandToClusters(newClusterCount, (NonResidentAttributeRecord)_attribute.LastExtent, true);

            PrimaryAttributeRecord.AllocatedLength = checked(_cookedRuns.NextVirtualCluster * _bytesPerCluster);
            PrimaryAttributeRecord.DataLength = value;
        }

        _cookedRuns.CollapseRuns();
    }

    public override async ValueTask SetCapacityAsync(long value, CancellationToken cancellationToken)
    {
        if (!CanWrite)
        {
            CheckRepresentation();
            throw new IOException("Attempt to change length of file not opened for write");
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
        if (value == Capacity)
        {
            return;
        }

        _file.MarkMftRecordDirty();

        var newClusterCount = MathUtilities.Ceil(value, _bytesPerCluster);
        var coverage = _activeStream == _rawStream ? newClusterCount :
            MathUtilities.RoundUp(newClusterCount, _attribute.CompressionUnitSize);
        _ = checked(coverage * _bytesPerCluster);

        if (value < Capacity)
        {
            await TruncateAsync(value, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _activeStream.ExpandToClustersAsync(newClusterCount, (NonResidentAttributeRecord)_attribute.LastExtent, true, cancellationToken).ConfigureAwait(false);

            PrimaryAttributeRecord.AllocatedLength = checked(_cookedRuns.NextVirtualCluster * _bytesPerCluster);
            PrimaryAttributeRecord.DataLength = value;
        }

        _cookedRuns.CollapseRuns();
    }

    public override void Write(long pos, byte[] buffer, int offset, int count)
    {
        if (!CanWrite)
        {
            CheckRepresentation();
            throw new IOException("Attempt to write to file not opened for write");
        }

        StreamUtilities.AssertBufferParameters(buffer, offset, count);

        Write(pos, buffer.AsSpan(offset, count));
    }

    public override void Write(long pos, ReadOnlySpan<byte> buffer)
    {
        if (!CanWrite)
        {
            CheckRepresentation();
            throw new IOException("Attempt to write to file not opened for write");
        }

        if (buffer.IsEmpty)
        {
            return;
        }

        if (pos < 0) throw new ArgumentOutOfRangeException(nameof(pos));
        if (checked(pos + buffer.Length) > Capacity)
        {
            SetCapacity(pos + buffer.Length);
        }

        // Write zeros from end of current initialized data to the start of the new write
        if (pos > PrimaryAttributeRecord.InitializedDataLength)
        {
            InitializeData(pos);
        }

        var focusPos = pos;
        while (focusPos < pos + buffer.Length)
        {
            var vcn = focusPos / _bytesPerCluster;
            var remaining = pos + buffer.Length - focusPos;
            var clusterOffset = focusPos - vcn * _bytesPerCluster;

            if (vcn * _bytesPerCluster != focusPos || remaining < _bytesPerCluster)
            {
                // Unaligned or short write
                var toWrite = (int)Math.Min(remaining, _bytesPerCluster - clusterOffset);

                ReadLogicalCluster(vcn);
                buffer.Slice((int)(focusPos - pos), toWrite).CopyTo(_ioBuffer.AsSpan((int)clusterOffset));
                _activeStream.WriteClusters(vcn, 1, _ioBuffer, 0);

                focusPos += toWrite;
            }
            else
            {
                // Aligned, full cluster writes...
                var fullClusters = MutationGroup(vcn, remaining, false);
                if (_activeStream is SparseClusterStream && vcn * _bytesPerCluster >= PrimaryAttributeRecord.InitializedDataLength &&
                    !_rawStream.IsClusterStored(vcn))
                {
                    _rawStream.AllocateClusters(vcn, fullClusters);
                    fullClusters = _rawStream.RunLength(vcn, fullClusters, out _);
                }
                _activeStream.WriteClusters(vcn, fullClusters,
                    buffer[(int)(focusPos - pos)..]);

                focusPos += fullClusters * _bytesPerCluster;
            }
            AdvanceInitialized(focusPos);
        }

        _cookedRuns.CollapseRuns();
    }

    public override async ValueTask WriteAsync(long pos, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        if (!CanWrite)
        {
            CheckRepresentation();
            throw new IOException("Attempt to write to file not opened for write");
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (buffer.IsEmpty)
        {
            return;
        }

        if (pos < 0) throw new ArgumentOutOfRangeException(nameof(pos));
        if (checked(pos + buffer.Length) > Capacity)
        {
            await SetCapacityAsync(pos + buffer.Length, cancellationToken).ConfigureAwait(false);
        }

        // Write zeros from end of current initialized data to the start of the new write
        if (pos > PrimaryAttributeRecord.InitializedDataLength)
        {
            await InitializeDataAsync(pos, cancellationToken).ConfigureAwait(false);
        }

        var focusPos = pos;
        while (focusPos < pos + buffer.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var vcn = focusPos / _bytesPerCluster;
            var remaining = pos + buffer.Length - focusPos;
            var clusterOffset = focusPos - vcn * _bytesPerCluster;

            if (vcn * _bytesPerCluster != focusPos || remaining < _bytesPerCluster)
            {
                // Unaligned or short write
                var toWrite = (int)Math.Min(remaining, _bytesPerCluster - clusterOffset);

                await ReadLogicalClusterAsync(vcn, cancellationToken).ConfigureAwait(false);
                buffer.Slice((int)(focusPos - pos), toWrite).CopyTo(_ioBuffer.AsMemory((int)clusterOffset));
                await _activeStream.WriteClustersAsync(vcn, 1, _ioBuffer, cancellationToken).ConfigureAwait(false);

                focusPos += toWrite;
            }
            else
            {
                // Aligned, full cluster writes...
                var fullClusters = MutationGroup(vcn, remaining, false);
                if (_activeStream is SparseClusterStream && vcn * _bytesPerCluster >= PrimaryAttributeRecord.InitializedDataLength &&
                    !_rawStream.IsClusterStored(vcn))
                {
                    await _rawStream.AllocateClustersAsync(vcn, fullClusters, cancellationToken).ConfigureAwait(false);
                    fullClusters = _rawStream.RunLength(vcn, fullClusters, out _);
                }
                await _activeStream.WriteClustersAsync(vcn, fullClusters,
                    buffer[(int)(focusPos - pos)..], cancellationToken).ConfigureAwait(false);

                focusPos += fullClusters * _bytesPerCluster;
            }
            AdvanceInitialized(focusPos);
        }

        _cookedRuns.CollapseRuns();
    }

    public override void Clear(long pos, int count)
    {
        if (!CanWrite)
        {
            CheckRepresentation();
            throw new IOException("Attempt to erase bytes from file not opened for write");
        }

        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        if (count == 0)
        {
            return;
        }

        if (pos < 0) throw new ArgumentOutOfRangeException(nameof(pos));
        if (checked(pos + count) > Capacity)
        {
            SetCapacity(pos + count);
        }

        _file.MarkMftRecordDirty();

        // Write zeros from end of current initialized data to the start of the new write
        if (pos > PrimaryAttributeRecord.InitializedDataLength)
        {
            InitializeData(pos);
        }

        var focusPos = pos;
        while (focusPos < pos + count)
        {
            var vcn = focusPos / _bytesPerCluster;
            var remaining = pos + count - focusPos;
            var clusterOffset = focusPos - vcn * _bytesPerCluster;

            if (vcn * _bytesPerCluster != focusPos || remaining < _bytesPerCluster)
            {
                // Unaligned or short write
                var toClear = (int)Math.Min(remaining, _bytesPerCluster - clusterOffset);

                if (_activeStream.IsClusterStored(vcn))
                {
                    ReadLogicalCluster(vcn);
                    Array.Clear(_ioBuffer, (int)clusterOffset, toClear);
                    _activeStream.WriteClusters(vcn, 1, _ioBuffer, 0);
                }

                focusPos += toClear;
            }
            else
            {
                // Aligned, full cluster clears...
                var fullClusters = MutationGroup(vcn, remaining, true);
                _activeStream.ClearClusters(vcn, fullClusters);

                focusPos += fullClusters * _bytesPerCluster;
            }
            AdvanceInitialized(focusPos);
        }

        _cookedRuns.CollapseRuns();
    }

    public override async ValueTask ClearAsync(long pos, int count, CancellationToken cancellationToken)
    {
        if (!CanWrite)
        {
            CheckRepresentation();
            throw new IOException("Attempt to erase bytes from file not opened for write");
        }

        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (count == 0)
        {
            return;
        }

        if (pos < 0) throw new ArgumentOutOfRangeException(nameof(pos));
        if (checked(pos + count) > Capacity)
        {
            await SetCapacityAsync(pos + count, cancellationToken).ConfigureAwait(false);
        }

        _file.MarkMftRecordDirty();

        // Write zeros from end of current initialized data to the start of the new write
        if (pos > PrimaryAttributeRecord.InitializedDataLength)
        {
            await InitializeDataAsync(pos, cancellationToken).ConfigureAwait(false);
        }

        var focusPos = pos;
        while (focusPos < pos + count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var vcn = focusPos / _bytesPerCluster;
            var remaining = pos + count - focusPos;
            var clusterOffset = focusPos - vcn * _bytesPerCluster;

            if (vcn * _bytesPerCluster != focusPos || remaining < _bytesPerCluster)
            {
                // Unaligned or short write
                var toClear = (int)Math.Min(remaining, _bytesPerCluster - clusterOffset);

                if (_activeStream.IsClusterStored(vcn))
                {
                    await ReadLogicalClusterAsync(vcn, cancellationToken).ConfigureAwait(false);
                    Array.Clear(_ioBuffer, (int)clusterOffset, toClear);
                    await _activeStream.WriteClustersAsync(vcn, 1, _ioBuffer, cancellationToken).ConfigureAwait(false);
                }

                focusPos += toClear;
            }
            else
            {
                // Aligned, full cluster clears...
                var fullClusters = MutationGroup(vcn, remaining, true);
                await _activeStream.ClearClustersAsync(vcn, fullClusters, cancellationToken).ConfigureAwait(false);

                focusPos += fullClusters * _bytesPerCluster;
            }
            AdvanceInitialized(focusPos);
        }

        _cookedRuns.CollapseRuns();
    }

    private void AdvanceInitialized(long end)
    {
        if (end > PrimaryAttributeRecord.InitializedDataLength)
        {
            PrimaryAttributeRecord.InitializedDataLength = end;
            _file.MarkMftRecordDirty();
        }
    }

    private int MutationGroup(long vcn, long remaining, bool clearing)
    {
        int count = (int)Math.Min(int.MaxValue, remaining / _bytesPerCluster);
        if (_activeStream is CompressedClusterStream)
            return Math.Min(count, _attribute.CompressionUnitSize - (int)(vcn % _attribute.CompressionUnitSize));

        // Preserve the bulk overwrite path. Progress beyond VDL follows physical runs.
        if ((!clearing || _activeStream is SparseClusterStream) &&
            vcn * _bytesPerCluster + remaining <= PrimaryAttributeRecord.InitializedDataLength)
            return count;
        count = _rawStream.RunLength(vcn, count, out var stored);
        if (clearing && _activeStream == _rawStream)
            return Math.Min(16, count); // RawClusterStream uses a 16-cluster zero buffer.
        if (clearing && !stored)
            return count; // The hole already establishes zero across this range.
        return Math.Min(count, Math.Max(1, (int)(Sizes.OneMiB / _bytesPerCluster)));
    }

    private int LogicalClusterBytes(long vcn) =>
        (int)Math.Max(0, Math.Min(_bytesPerCluster, PrimaryAttributeRecord.InitializedDataLength - vcn * _bytesPerCluster));

    private void ReadLogicalCluster(long vcn)
    {
        var valid = LogicalClusterBytes(vcn);
        if (valid != 0) _activeStream.ReadClusters(vcn, 1, _ioBuffer, 0);
        Array.Clear(_ioBuffer, valid, _ioBuffer.Length - valid);
    }

    private async ValueTask ReadLogicalClusterAsync(long vcn, CancellationToken token)
    {
        var valid = LogicalClusterBytes(vcn);
        if (valid != 0)
            await _activeStream.ReadClustersAsync(vcn, 1, _ioBuffer, token).ConfigureAwait(false);
        Array.Clear(_ioBuffer, valid, _ioBuffer.Length - valid);
    }

    private static CookedDataRuns CookRuns(NtfsAttribute attribute)
    {
        var result = new CookedDataRuns();

        foreach (NonResidentAttributeRecord record in attribute.Records)
        {
            if (record.StartVcn != result.NextVirtualCluster)
            {
                throw new IOException("Invalid NTFS attribute - non-contiguous data runs");
            }

            result.Append(record.DataRuns, record);
        }

        return result;
    }

    private void InitializeData(long pos)
    {
        var initDataLen = PrimaryAttributeRecord.InitializedDataLength;
        _file.MarkMftRecordDirty();

        while (initDataLen < pos)
        {
            var vcn = initDataLen / _bytesPerCluster;
            if (initDataLen % _bytesPerCluster != 0 || pos - initDataLen < _bytesPerCluster)
            {
                var clusterOffset = (int)(initDataLen - vcn * _bytesPerCluster);
                var toClear = (int)Math.Min(_bytesPerCluster - clusterOffset, pos - initDataLen);

                if (_activeStream.IsClusterStored(vcn))
                {
                    ReadLogicalCluster(vcn);
                    Array.Clear(_ioBuffer, clusterOffset, toClear);
                    _activeStream.WriteClusters(vcn, 1, _ioBuffer, 0);
                }

                initDataLen += toClear;
            }
            else
            {
                var numClusters = MutationGroup(vcn, pos - initDataLen, true);
                _activeStream.ClearClusters(vcn, numClusters);

                initDataLen = checked(initDataLen + (long)numClusters * _bytesPerCluster);
            }
            AdvanceInitialized(initDataLen);
        }
    }

    private async ValueTask InitializeDataAsync(long pos, CancellationToken cancellationToken)
    {
        var initDataLen = PrimaryAttributeRecord.InitializedDataLength;
        _file.MarkMftRecordDirty();

        while (initDataLen < pos)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var vcn = initDataLen / _bytesPerCluster;
            if (initDataLen % _bytesPerCluster != 0 || pos - initDataLen < _bytesPerCluster)
            {
                var clusterOffset = (int)(initDataLen - vcn * _bytesPerCluster);
                var toClear = (int)Math.Min(_bytesPerCluster - clusterOffset, pos - initDataLen);

                if (_activeStream.IsClusterStored(vcn))
                {
                    await ReadLogicalClusterAsync(vcn, cancellationToken).ConfigureAwait(false);
                    Array.Clear(_ioBuffer, clusterOffset, toClear);
                    await _activeStream.WriteClustersAsync(vcn, 1, _ioBuffer, cancellationToken).ConfigureAwait(false);
                }

                initDataLen += toClear;
            }
            else
            {
                var numClusters = MutationGroup(vcn, pos - initDataLen, true);
                await _activeStream.ClearClustersAsync(vcn, numClusters, cancellationToken).ConfigureAwait(false);

                initDataLen = checked(initDataLen + (long)numClusters * _bytesPerCluster);
            }
            AdvanceInitialized(initDataLen);
        }
    }

    private long NextTruncateBoundary(long target)
    {
        var last = _cookedRuns.Last;
        if (last == null) return target;
        long start = last.StartVcn;
        if (!last.IsSparse)
        {
            long bits = _context.BiosParameterBlock.BytesPerSector * 8L;
            long lastLcn = checked(last.StartLcn + last.Length - 1);
            start = Math.Max(start, checked(last.StartVcn + last.Length - 1) - lastLcn % bits);
        }
        // Keep a complete representation at each boundary, including the final rounded unit.
        if (_activeStream != _rawStream)
            start = MathUtilities.RoundDown(start, _attribute.CompressionUnitSize);
        long boundary = checked(start * _bytesPerCluster);
        return boundary >= Capacity ? target : Math.Max(target, boundary);
    }

    private void Truncate(long value)
    {
        while (value < Capacity)
        {
            var next = NextTruncateBoundary(value);
            var endVcn = MathUtilities.Ceil(next, _bytesPerCluster);
            var version = _rawStream.MappingVersion;
            var coverage = _cookedRuns.NextVirtualCluster;
            var oldLast = _cookedRuns.Last?.AttributeExtent;
            try
            {
                _activeStream.TruncateToClusters(endVcn);
                FinishTruncate(next, oldLast);
            }
            catch (Exception error) when (version != _rawStream.MappingVersion || coverage != _cookedRuns.NextVirtualCluster)
            {
                _context.State.SetFault("attribute truncation after mapping changes", error);
                throw;
            }
        }
    }

    private async ValueTask TruncateAsync(long value, CancellationToken cancellationToken)
    {
        while (value < Capacity)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var next = NextTruncateBoundary(value);
            var endVcn = MathUtilities.Ceil(next, _bytesPerCluster);
            var version = _rawStream.MappingVersion;
            var coverage = _cookedRuns.NextVirtualCluster;
            var oldLast = _cookedRuns.Last?.AttributeExtent;
            try
            {
                await _activeStream.TruncateToClustersAsync(endVcn, CancellationToken.None).ConfigureAwait(false);
                FinishTruncate(next, oldLast);
            }
            catch (Exception error) when (version != _rawStream.MappingVersion || coverage != _cookedRuns.NextVirtualCluster)
            {
                _context.State.SetFault("attribute truncation after mapping changes", error);
                throw;
            }
        }
    }

    private void FinishTruncate(long value, NonResidentAttributeRecord oldLast)
    {
        // Compression and sparse streams can retain a rounded final unit. The VCN range
        // belongs to each extent, while the length fields on the first describe the stream.
        var primary = PrimaryAttributeRecord;
        var retainedVcns = _cookedRuns.NextVirtualCluster;
        var lastExtent = _cookedRuns.Last?.AttributeExtent ?? primary;
        lastExtent.LastVcn = retainedVcns - 1;

        primary.AllocatedLength = checked(retainedVcns * _bytesPerCluster);
        primary.InitializedDataLength = Math.Min(primary.InitializedDataLength, value);
        primary.DataLength = value;
        if (oldLast != lastExtent && _attribute.Extents.Count > 1)
        {
            var removed = false;
            foreach (var extent in new Dictionary<AttributeReference, AttributeRecord>(_attribute.Extents))
            {
                if (extent.Value != primary && extent.Value.StartVcn >= retainedVcns)
                {
                    _file.RemoveAttributeExtent(extent.Key);
                    _attribute.RemoveExtentCacheSafe(extent.Key);
                    removed = true;
                }
            }

            if (removed)
            {
                _file.UpdateAttributeList();
            }
        }
    }
}