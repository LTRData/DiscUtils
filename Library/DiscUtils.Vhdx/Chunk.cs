//
// Copyright (c) 2008-2012, Kenneth Bell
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
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Streams;
using DiscUtils.Streams.Compatibility;

namespace DiscUtils.Vhdx;

/// <summary>
/// Represents a chunk of blocks in the Block Allocation Table.
/// </summary>
/// <remarks>
/// The final fixed or dynamic chunk can end at its last payload entry.
/// </remarks>
public sealed class Chunk
{
    public const ulong SectorBitmapPresent = 6;

    private readonly Stream _bat;
    private readonly byte[] _batData;
    private readonly int _chunk;
    private readonly SparseStream _file;
    private readonly FileParameters _fileParameters;
    private readonly FreeSpaceTable _freeSpace;
    private byte[] _sectorBitmap;

    internal Chunk(Stream bat, SparseStream file, FreeSpaceTable freeSpace, FileParameters fileParameters, int chunk,
                   int blocksPerChunk)
    {
        _bat = bat;
        _file = file;
        _freeSpace = freeSpace;
        _fileParameters = fileParameters;
        _chunk = chunk;
        BlocksPerChunk = blocksPerChunk;

        var chunkBatSize = (BlocksPerChunk + 1) * 8;

        _bat.Position = _chunk * chunkBatSize;

        _batData = _bat.ReadExactly((int)Math.Min(chunkBatSize, _bat.Length - _bat.Position));
    }

    /// <summary>Returns whether this child chunk has an allocated sector bitmap.</summary>
    public bool HasSectorBitmap
    {
        get
        {
            _freeSpace.CheckHealthy();
            return (_fileParameters.Flags & FileParametersFlags.HasParent) != 0
                && _batData.Length >= (BlocksPerChunk + 1) * 8
                && new BatEntry(_batData, BlocksPerChunk * 8).BitmapBlockPresent;
        }
    }

    private long SectorBitmapPos
    {
        get => HasSectorBitmap ? new BatEntry(_batData, BlocksPerChunk * 8).FileOffsetMB * Sizes.OneMiB : 0;

        set
        {
            var entry = new BatEntry
            {
                BitmapBlockPresent = value != 0,
                FileOffsetMB = value / Sizes.OneMiB
            };
            entry.WriteTo(_batData, BlocksPerChunk * 8);
        }
    }

    public int BlocksPerChunk { get; }

    public long GetBlockPosition(int block)
    {
        _freeSpace.CheckHealthy();
        return new BatEntry(_batData, block * 8).FileOffsetMB * Sizes.OneMiB;
    }

    public PayloadBlockStatus GetBlockStatus(int block)
    {
        _freeSpace.CheckHealthy();
        return new BatEntry(_batData, block * 8).PayloadBlockStatus;
    }

    public AllocationBitmap GetBlockBitmap(int block)
    {
        var bytesPerBlock = (int)(Sizes.OneMiB / BlocksPerChunk);
        var offset = bytesPerBlock * block;
        var data = LoadSectorBitmap();
        return new AllocationBitmap(data, offset, bytesPerBlock);
    }

    public async ValueTask<AllocationBitmap> GetBlockBitmapAsync(int block, CancellationToken cancellationToken)
    {
        var bytesPerBlock = (int)(Sizes.OneMiB / BlocksPerChunk);
        var offset = bytesPerBlock * block;
        var data = await LoadSectorBitmapAsync(cancellationToken).ConfigureAwait(false);
        return new AllocationBitmap(data, offset, bytesPerBlock);
    }

    public void WriteBlockBitmap(int block)
    {
        var size = (int)(Sizes.OneMiB / BlocksPerChunk);
        Persist(_file, SectorBitmapPos + (block * size), _sectorBitmap, block * size, size);
    }

    public ValueTask WriteBlockBitmapAsync(int block, CancellationToken cancellationToken)
    {
        var size = (int)(Sizes.OneMiB / BlocksPerChunk);
        return PersistAsync(_file, SectorBitmapPos + (block * size), _sectorBitmap, block * size, size, cancellationToken);
    }

    public void WriteSectorBitmap()
        => Persist(_file, SectorBitmapPos, _sectorBitmap, 0, (int)Sizes.OneMiB);

    public ValueTask WriteSectorBitmapAsync(CancellationToken cancellationToken)
        => PersistAsync(_file, SectorBitmapPos, _sectorBitmap, 0, (int)Sizes.OneMiB, cancellationToken);

    // Once persistence starts, the stream may have accepted any prefix, including
    // all bytes. Neither rolling back the cache nor freeing the extent is safe.
    private void Persist(Stream stream, long position, byte[] data, int offset, int count)
    {
        _freeSpace.CheckHealthy();
        try
        {
            stream.Position = position;
            stream.Write(data, offset, count);
        }
        catch
        {
            _freeSpace.MarkFaulted();
            throw;
        }
    }

    private async ValueTask PersistAsync(Stream stream, long position, byte[] data, int offset, int count,
                                         CancellationToken cancellationToken)
    {
        _freeSpace.CheckHealthy();
        try
        {
            stream.Position = position;
            await stream.WriteAsync(data.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _freeSpace.MarkFaulted();
            throw;
        }
    }

    private long BatPosition(int index) => (((long)_chunk * (BlocksPerChunk + 1)) + index) * 8;

    private BatEntry ReservePayload(int block, out long reservation, out bool initialized)
    {
        var entry = new BatEntry(_batData, block * 8);
        var inherit = entry.PayloadBlockStatus == PayloadBlockStatus.NotPresent
            && (_fileParameters.Flags & FileParametersFlags.HasParent) != 0;
        reservation = 0;
        initialized = false;
        if (entry.FileOffsetMB == 0)
        {
            reservation = AllocateSpace((int)_fileParameters.BlockSize, out initialized);
            entry.FileOffsetMB = reservation / Sizes.OneMiB;
        }

        entry.PayloadBlockStatus = inherit ? PayloadBlockStatus.PartiallyPresent : PayloadBlockStatus.FullyPresent;
        return entry;
    }

    private void ReleasePrivate(long payload, long bitmap)
    {
        if (payload != 0)
        {
            _freeSpace.Release(payload, _fileParameters.BlockSize);
        }

        if (bitmap != 0)
        {
            _freeSpace.Release(bitmap, Sizes.OneMiB);
        }
    }

    internal PayloadBlockStatus AllocateSpaceForBlock(int block)
    {
        var entry = ReservePayload(block, out var payload, out var initialized);
        var bitmap = 0L;
        try
        {
            if (entry.PayloadBlockStatus == PayloadBlockStatus.FullyPresent)
            {
                if (!initialized)
                {
                    ClearRange(entry.FileOffsetMB * Sizes.OneMiB, (int)_fileParameters.BlockSize);
                }
            }
            else if (HasSectorBitmap)
            {
                ClearBlockBitmap(block);
            }
            else
            {
                // Publish the initialized bitmap before the first dependent entry.
                bitmap = AllocateSpace((int)Sizes.OneMiB, out initialized);
                if (!initialized)
                {
                    ClearRange(bitmap, (int)Sizes.OneMiB);
                }

                SectorBitmapPos = bitmap;
                bitmap = 0;
                Persist(_bat, BatPosition(BlocksPerChunk), _batData, BlocksPerChunk * 8, 8);
            }

            entry.WriteTo(_batData, block * 8);
            payload = 0;
            Persist(_bat, BatPosition(block), _batData, block * 8, 8);
            return entry.PayloadBlockStatus;
        }
        finally
        {
            ReleasePrivate(payload, bitmap);
        }
    }

    internal async ValueTask<PayloadBlockStatus> AllocateSpaceForBlockAsync(int block, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entry = ReservePayload(block, out var payload, out var initialized);
        var bitmap = 0L;
        try
        {
            if (entry.PayloadBlockStatus == PayloadBlockStatus.FullyPresent)
            {
                if (!initialized)
                {
                    await ClearRangeAsync(entry.FileOffsetMB * Sizes.OneMiB, (int)_fileParameters.BlockSize, cancellationToken).ConfigureAwait(false);
                }
            }
            else if (HasSectorBitmap)
            {
                await ClearBlockBitmapAsync(block, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                bitmap = AllocateSpace((int)Sizes.OneMiB, out initialized);
                if (!initialized)
                {
                    await ClearRangeAsync(bitmap, (int)Sizes.OneMiB, cancellationToken).ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();
                SectorBitmapPos = bitmap;
                bitmap = 0;
                await PersistAsync(_bat, BatPosition(BlocksPerChunk), _batData, BlocksPerChunk * 8, 8, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            entry.WriteTo(_batData, block * 8);
            payload = 0;
            await PersistAsync(_bat, BatPosition(block), _batData, block * 8, 8, cancellationToken).ConfigureAwait(false);
            return entry.PayloadBlockStatus;
        }
        finally
        {
            ReleasePrivate(payload, bitmap);
        }
    }

    private void ClearBlockBitmap(int block)
    {
        var bytesPerBlock = (int)(Sizes.OneMiB / BlocksPerChunk);
        var offset = bytesPerBlock * block;
        var bitmap = LoadSectorBitmap();
        Array.Clear(bitmap, offset, bytesPerBlock);
        WriteBlockBitmap(block);
    }

    private async ValueTask ClearBlockBitmapAsync(int block, CancellationToken cancellationToken)
    {
        var bytesPerBlock = (int)(Sizes.OneMiB / BlocksPerChunk);
        var offset = bytesPerBlock * block;
        var bitmap = await LoadSectorBitmapAsync(cancellationToken).ConfigureAwait(false);
        Array.Clear(bitmap, offset, bytesPerBlock);
        await WriteBlockBitmapAsync(block, cancellationToken).ConfigureAwait(false);
    }

    // SparseStream.Clear may rent the entire request. Keep the fallback bounded
    // while allowing sparse implementations to discard storage directly.
    private const int ClearBufferSize = 64 * Sizes.OneKiB;

    private void ClearRange(long offset, int sizeBytes)
    {
        _file.Position = offset;
        while (sizeBytes > 0)
        {
            var count = Math.Min(sizeBytes, ClearBufferSize);
            _file.Clear(count);
            sizeBytes -= count;
        }
    }

    private async ValueTask ClearRangeAsync(long offset, int sizeBytes, CancellationToken cancellationToken)
    {
        _file.Position = offset;
        while (sizeBytes > 0)
        {
            var count = Math.Min(sizeBytes, ClearBufferSize);
            await _file.ClearAsync(count, cancellationToken).ConfigureAwait(false);
            sizeBytes -= count;
        }
    }

    internal byte[] LoadSectorBitmap()
    {
        _freeSpace.CheckHealthy();
        if (_sectorBitmap == null)
        {
            if (SectorBitmapPos == 0)
            {
                throw new InvalidOperationException("No bitmaps in use for present chunk");
            }

            _file.Position = SectorBitmapPos;
            _sectorBitmap = _file.ReadExactly((int)Sizes.OneMiB);
        }

        return _sectorBitmap;
    }

    internal async ValueTask<byte[]> LoadSectorBitmapAsync(CancellationToken cancellationToken)
    {
        _freeSpace.CheckHealthy();
        if (_sectorBitmap == null)
        {
            if (SectorBitmapPos == 0)
            {
                throw new InvalidOperationException("No bitmaps in use for present chunk");
            }

            _file.Position = SectorBitmapPos;
            _sectorBitmap = await _file.ReadExactlyAsync((int)Sizes.OneMiB, cancellationToken).ConfigureAwait(false);
        }

        return _sectorBitmap;
    }

    private long AllocateSpace(int sizeBytes, out bool initialized)
    {
        initialized = false;
        if (!_freeSpace.TryAllocate(sizeBytes, out var pos))
        {
            if (_file.Length > long.MaxValue - Sizes.OneMiB - sizeBytes)
            {
                throw new IOException("VHDX allocation exceeds the stream address space");
            }

            pos = MathUtilities.RoundUp(_file.Length, Sizes.OneMiB);
            try
            {
                _file.SetLength(pos + sizeBytes);
                _freeSpace.ExtendTo(pos + sizeBytes, false);
            }
            catch
            {
                // A failed resize may already have changed the backing length.
                // Rebuild ownership from the BAT on reopen.
                _freeSpace.MarkFaulted();
                throw;
            }

            initialized = _freeSpace.ZeroOnExtension;
        }

        return pos;
    }
}