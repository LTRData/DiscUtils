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
using Buffer = DiscUtils.Streams.Buffer;

namespace DiscUtils.Ntfs;

internal class NonResidentDataBuffer : Buffer, IMappedBuffer, IFlushGuard
{
    protected readonly AttributeRecord _sourceRecord;
    private readonly NtfsAttribute _ownerAttribute;
    private readonly long _generation;
    protected ClusterStream _activeStream;

    protected long _bytesPerCluster;
    protected INtfsContext _context;
    protected CookedDataRuns _cookedRuns;

    protected byte[] _ioBuffer;
    protected RawClusterStream _rawStream;

    public NonResidentDataBuffer(INtfsContext context, NonResidentAttributeRecord record)
        : this(context, new CookedDataRuns(record.DataRuns, record), false) => _sourceRecord = record;

    public NonResidentDataBuffer(INtfsContext context, CookedDataRuns cookedRuns, bool isMft, File file = null, NtfsAttribute attribute = null)
    {
        _sourceRecord = attribute?.PrimaryRecord;
        _ownerAttribute = attribute;
        _generation = attribute?.RawBufferGeneration ?? 0;
        _context = context;
        _cookedRuns = cookedRuns;

        _rawStream = new RawClusterStream(_context, _cookedRuns, isMft, file, attribute);
        _activeStream = _rawStream;

        _bytesPerCluster = _context.BiosParameterBlock.BytesPerCluster;
        _ioBuffer = StreamUtilities.GetUninitializedArray<byte>((int)_bytesPerCluster);
    }

    protected bool IsCurrent => _sourceRecord?.Retired != true &&
        (_ownerAttribute == null || _ownerAttribute.RawBufferGeneration == _generation);

    protected void CheckRepresentation()
    {
        _context.State.ThrowIfFaulted();
        if (!IsCurrent)
        {
            throw new IOException("Attribute representation has been replaced");
        }
    }

    public long VirtualClusterCount
    {
        get
        {
            CheckRepresentation();
            return _cookedRuns.NextVirtualCluster;
        }
    }

    public override bool CanRead => IsCurrent && !_context.State.IsFaulted && _context.RawStream.CanRead;

    public override bool CanWrite => false;

    public override void Flush() => CheckRepresentation();

    void IFlushGuard.ValidateFlush() => CheckRepresentation();

    public override long Capacity => VirtualClusterCount * _bytesPerCluster;

    public override IEnumerable<StreamExtent> Extents
    {
        get
        {
            CheckRepresentation();
            var extents = new List<StreamExtent>();
            foreach (var range in _activeStream.StoredClusters)
            {
                extents.Add(new StreamExtent(range.Offset * _bytesPerCluster, range.Count * _bytesPerCluster));
            }

            return _context.State.GuardEnumeration(StreamExtent.Intersect(extents, new StreamExtent(0, Capacity)));
        }
    }

    public override IEnumerable<StreamExtent> GetExtentsInRange(long start, long count)
    {
        return _context.State.GuardEnumeration(StreamExtent.Intersect(Extents, new StreamExtent(start, count)));
    }

    public long MapPosition(long pos)
    {
        CheckRepresentation();
        var vcn = pos / _bytesPerCluster;
        var dataRunIdx = _cookedRuns.FindDataRun(vcn, 0);

        if (_cookedRuns[dataRunIdx].IsSparse)
        {
            return -1;
        }

        return _cookedRuns[dataRunIdx].StartLcn * _bytesPerCluster +
               (pos - _cookedRuns[dataRunIdx].StartVcn * _bytesPerCluster);
    }

    public override int Read(long pos, byte[] buffer, int offset, int count)
    {
        if (!CanRead)
        {
            CheckRepresentation();
            throw new IOException("Attempt to read from file not opened for read");
        }

        StreamUtilities.AssertBufferParameters(buffer, offset, count);

        // Limit read to length of attribute
        var totalToRead = (int)Math.Min(count, Capacity - pos);
        if (totalToRead <= 0)
        {
            return 0;
        }

        var focusPos = pos;
        while (focusPos < pos + totalToRead)
        {
            var vcn = focusPos / _bytesPerCluster;
            var remaining = pos + totalToRead - focusPos;
            var clusterOffset = focusPos - vcn * _bytesPerCluster;

            if (vcn * _bytesPerCluster != focusPos || remaining < _bytesPerCluster)
            {
                // Unaligned or short read
                _activeStream.ReadClusters(vcn, 1, _ioBuffer, 0);

                var toRead = (int)Math.Min(remaining, _bytesPerCluster - clusterOffset);

                System.Buffer.BlockCopy(_ioBuffer, (int)clusterOffset, buffer, (int)(offset + (focusPos - pos)), toRead);

                focusPos += toRead;
            }
            else
            {
                // Aligned, full cluster reads...
                var fullClusters = (int)(remaining / _bytesPerCluster);
                _activeStream.ReadClusters(vcn, fullClusters, buffer, (int)(offset + (focusPos - pos)));

                focusPos += fullClusters * _bytesPerCluster;
            }
        }

        return totalToRead;
    }

    public override void Write(long pos, byte[] buffer, int offset, int count)
    {
        CheckRepresentation();
        throw new NotSupportedException();
    }

    public override int Read(long pos, Span<byte> buffer)
    {
        if (!CanRead)
        {
            CheckRepresentation();
            throw new IOException("Attempt to read from file not opened for read");
        }

        // Limit read to length of attribute
        var totalToRead = (int)Math.Min(buffer.Length, Capacity - pos);
        if (totalToRead <= 0)
        {
            return 0;
        }

        var focusPos = pos;
        while (focusPos < pos + totalToRead)
        {
            var vcn = focusPos / _bytesPerCluster;
            var remaining = pos + totalToRead - focusPos;
            var clusterOffset = focusPos - vcn * _bytesPerCluster;

            if (vcn * _bytesPerCluster != focusPos || remaining < _bytesPerCluster)
            {
                // Unaligned or short read
                _activeStream.ReadClusters(vcn, 1, _ioBuffer, 0);

                var toRead = (int)Math.Min(remaining, _bytesPerCluster - clusterOffset);

                _ioBuffer.AsSpan((int)clusterOffset, toRead).CopyTo(buffer[(int)(focusPos - pos)..]);

                focusPos += toRead;
            }
            else
            {
                // Aligned, full cluster reads...
                var fullClusters = (int)(remaining / _bytesPerCluster);
                _activeStream.ReadClusters(vcn, fullClusters, buffer[(int)(focusPos - pos)..]);

                focusPos += fullClusters * _bytesPerCluster;
            }
        }

        return totalToRead;
    }

    public override async ValueTask<int> ReadAsync(long pos, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (!CanRead)
        {
            CheckRepresentation();
            throw new IOException("Attempt to read from file not opened for read");
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Limit read to length of attribute
        var totalToRead = (int)Math.Min(buffer.Length, Capacity - pos);
        if (totalToRead <= 0)
        {
            return 0;
        }

        var focusPos = pos;
        while (focusPos < pos + totalToRead)
        {
            var vcn = focusPos / _bytesPerCluster;
            var remaining = pos + totalToRead - focusPos;
            var clusterOffset = focusPos - vcn * _bytesPerCluster;

            if (vcn * _bytesPerCluster != focusPos || remaining < _bytesPerCluster)
            {
                // Unaligned or short read
                await _activeStream.ReadClustersAsync(vcn, 1, _ioBuffer, cancellationToken).ConfigureAwait(false);

                var toRead = (int)Math.Min(remaining, _bytesPerCluster - clusterOffset);

                _ioBuffer.AsMemory((int)clusterOffset, toRead).CopyTo(buffer[(int)(focusPos - pos)..]);

                focusPos += toRead;
            }
            else
            {
                // Aligned, full cluster reads...
                var fullClusters = (int)(remaining / _bytesPerCluster);
                await _activeStream.ReadClustersAsync(vcn, fullClusters, buffer[(int)(focusPos - pos)..], cancellationToken).ConfigureAwait(false);

                focusPos += fullClusters * _bytesPerCluster;
            }
        }

        return totalToRead;
    }

    public override void Write(long pos, ReadOnlySpan<byte> buffer)
    {
        CheckRepresentation();
        throw new NotSupportedException();
    }

    public override ValueTask WriteAsync(long pos, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        CheckRepresentation();
        throw new NotSupportedException();
    }

    public override void Clear(long pos, int count)
    {
        CheckRepresentation();
        base.Clear(pos, count);
    }

    public override ValueTask ClearAsync(long pos, int count, CancellationToken cancellationToken)
    {
        CheckRepresentation();
        return base.ClearAsync(pos, count, cancellationToken);
    }

    public override void SetCapacity(long value)
    {
        CheckRepresentation();
        throw new NotSupportedException();
    }

    public virtual ValueTask SetCapacityAsync(long value, CancellationToken cancellationToken)
    {
        SetCapacity(value);
        return default;
    }
}