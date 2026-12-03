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
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Streams;

namespace DiscUtils.Ntfs;

internal sealed class SparseClusterStream : ClusterStream
{
    private readonly int _bytesPerCluster;
    private readonly NtfsAttribute _attr;
    private readonly RawClusterStream _rawStream;

    public SparseClusterStream(NtfsAttribute attr, RawClusterStream rawStream, int bytesPerCluster)
    {
        _attr = attr;
        _bytesPerCluster = bytesPerCluster;
        _rawStream = rawStream;
    }

    public override long AllocatedClusterCount => _rawStream.AllocatedClusterCount;

    public override IEnumerable<Range<long, long>> StoredClusters => _rawStream.StoredClusters;

    public override bool IsClusterStored(long vcn)
    {
        return _rawStream.IsClusterStored(vcn);
    }

    public override void ExpandToClusters(long numVirtualClusters, NonResidentAttributeRecord extent, bool allocate)
    {
        _rawStream.ExpandToClusters(CompressionStart(numVirtualClusters), extent, false);
    }

    public override ValueTask ExpandToClustersAsync(long numVirtualClusters, NonResidentAttributeRecord extent, bool allocate, CancellationToken cancellationToken)
    {
        return _rawStream.ExpandToClustersAsync(CompressionStart(numVirtualClusters), extent, false, cancellationToken);
    }

    public override void TruncateToClusters(long numVirtualClusters)
    {
        var alignedNum = CompressionStart(numVirtualClusters);
        _rawStream.TruncateToClusters(alignedNum);
        if (alignedNum != numVirtualClusters)
        {
            _rawStream.ReleaseClusters(numVirtualClusters, (int)(alignedNum - numVirtualClusters));
        }
    }

    public override async ValueTask TruncateToClustersAsync(long numVirtualClusters, CancellationToken cancellationToken)
    {
        var alignedNum = CompressionStart(numVirtualClusters);
        await _rawStream.TruncateToClustersAsync(alignedNum, cancellationToken).ConfigureAwait(false);
        if (alignedNum != numVirtualClusters)
        {
            await _rawStream.ReleaseClustersAsync(numVirtualClusters, (int)(alignedNum - numVirtualClusters), cancellationToken).ConfigureAwait(false);
        }
    }

    public override void ReadClusters(long startVcn, int count, byte[] buffer, int offset)
    {
        _rawStream.ReadClusters(startVcn, count, buffer, offset);
    }

    public override void ReadClusters(long startVcn, int count, Span<byte> buffer)
    {
        _rawStream.ReadClusters(startVcn, count, buffer);
    }

    public override ValueTask ReadClustersAsync(long startVcn, int count, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        return _rawStream.ReadClustersAsync(startVcn, count, buffer, cancellationToken);
    }

    public override int WriteClusters(long startVcn, int count, byte[] buffer, int offset) =>
        WriteClusters(startVcn, count, buffer.AsSpan(offset, checked(count * _bytesPerCluster)));

    public override int WriteClusters(long startVcn, int count, ReadOnlySpan<byte> buffer)
    {
        int allocated = 0;
        while (count > 0)
        {
            int clusters = _rawStream.RunLength(startVcn, count, out var stored);
            if (!stored) clusters = Math.Min(clusters, Math.Max(1, (int)Sizes.OneMiB / _bytesPerCluster));
            var bytes = checked(clusters * _bytesPerCluster);
            if (!stored && startVcn * _bytesPerCluster < _attr.PrimaryRecord.InitializedDataLength)
            {
                _rawStream.WritePrivateClusters(startVcn, clusters, buffer[..bytes]);
                allocated += clusters;
            }
            else
            {
                if (!stored) allocated += _rawStream.AllocateClusters(startVcn, clusters);
                _rawStream.WriteClusters(startVcn, clusters, buffer[..bytes]);
            }
            buffer = buffer[bytes..];
            startVcn += clusters;
            count -= clusters;
        }
        return allocated;
    }

    public override async ValueTask<int> WriteClustersAsync(long startVcn, int count, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        int allocated = 0;
        while (count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int clusters = _rawStream.RunLength(startVcn, count, out var stored);
            if (!stored) clusters = Math.Min(clusters, Math.Max(1, (int)Sizes.OneMiB / _bytesPerCluster));
            var bytes = checked(clusters * _bytesPerCluster);
            if (!stored && startVcn * _bytesPerCluster < _attr.PrimaryRecord.InitializedDataLength)
            {
                await _rawStream.WritePrivateClustersAsync(startVcn, clusters, buffer[..bytes], cancellationToken).ConfigureAwait(false);
                allocated += clusters;
            }
            else
            {
                if (!stored) allocated += await _rawStream.AllocateClustersAsync(startVcn, clusters, cancellationToken).ConfigureAwait(false);
                await _rawStream.WriteClustersAsync(startVcn, clusters, buffer[..bytes], cancellationToken).ConfigureAwait(false);
            }
            buffer = buffer[bytes..];
            startVcn += clusters;
            count -= clusters;
        }
        return allocated;
    }

    public override int ClearClusters(long startVcn, int count)
    {
        return _rawStream.ReleaseClusters(startVcn, count);
    }

    public override ValueTask<int> ClearClustersAsync(long startVcn, int count, CancellationToken cancellationToken)
    {
        return _rawStream.ReleaseClustersAsync(startVcn, count, cancellationToken);
    }

    private long CompressionStart(long vcn)
    {
        return MathUtilities.RoundUp(vcn, _attr.CompressionUnitSize);
    }
}