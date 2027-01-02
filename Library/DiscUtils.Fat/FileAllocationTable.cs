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

using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Streams;

namespace DiscUtils.Fat;

internal class FileAllocationTable
{
    private readonly FatBuffer _buffer;
    private readonly long _firstWriteOffset;
    private readonly int _copiesToWrite;
    private readonly Stream _stream;

    public FileAllocationTable(FatType type, Stream stream, ushort firstFatSector, uint fatSize, byte numFats,
                               byte activeFat, bool mirrorFat, int bytesPerSector, uint dataClusters)
    {
        if (activeFat >= numFats)
        {
            throw new InvalidFileSystemException("Active FAT index is outside the declared FAT copies.");
        }

        var tableSize = (long)fatSize * bytesPerSector;
        if (tableSize <= 0 || tableSize > int.MaxValue)
        {
            throw new InvalidFileSystemException("Invalid or unsupported FAT size.");
        }

        _stream = stream;
        // Mirrored volumes read copy zero and update all copies. Otherwise only the selected copy is used.
        _firstWriteOffset = (long)firstFatSector * bytesPerSector + activeFat * tableSize;
        _copiesToWrite = mirrorFat ? numFats : 1;
        _stream.Position = _firstWriteOffset;
        _buffer = new FatBuffer(type, _stream.ReadExactly((int)tableSize), bytesPerSector, dataClusters);
    }

    internal static bool IsFree(uint val)
    {
        return FatBuffer.IsFree(val);
    }

    internal bool IsEndOfChain(uint val)
    {
        return _buffer.IsEndOfChain(val);
    }

    internal bool IsBadCluster(uint val)
    {
        return _buffer.IsBadCluster(val);
    }

    internal uint GetNext(uint cluster)
    {
        return _buffer.GetNext(cluster);
    }

    internal void SetEndOfChain(uint cluster)
    {
        _buffer.SetEndOfChain(cluster);
    }

    internal void SetBadCluster(uint cluster)
    {
        _buffer.SetBadCluster(cluster);
    }

    internal void SetNext(uint cluster, uint next)
    {
        _buffer.SetNext(cluster, next);
    }

    internal void Flush()
    {
        for (var i = 0; i < _copiesToWrite; ++i)
        {
            _buffer.WriteDirtyRegions(_stream, _firstWriteOffset + (long)_buffer.Size * i);
        }

        _buffer.ClearDirtyRegions();
    }

    internal async ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        for (var i = 0; i < _copiesToWrite; ++i)
        {
            await _buffer.WriteDirtyRegionsAsync(_stream, _firstWriteOffset + (long)_buffer.Size * i, cancellationToken).ConfigureAwait(false);
        }

        _buffer.ClearDirtyRegions();
    }

    internal bool TryGetFreeCluster(out uint cluster)
    {
        return _buffer.TryGetFreeCluster(out cluster);
    }

    internal void FreeChain(uint head)
    {
        _buffer.FreeChain(head);
    }

    internal int NumEntries => _buffer.NumEntries;
}
