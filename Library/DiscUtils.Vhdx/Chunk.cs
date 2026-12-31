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
using System.Buffers;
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
/// The BAT entries for a chunk are always present in the BAT, but the data blocks and
/// sector bitmap blocks may (or may not) be present.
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

        var batBuffer = ArrayPool<byte>.Shared.Rent(chunkBatSize);
        try
        {
            var length = _bat.ReadMaximum(batBuffer, 0, chunkBatSize);
            _batData = batBuffer.AsSpan(0, length).ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(batBuffer);
        }
    }

    public bool HasSectorBitmap => new BatEntry(_batData, BlocksPerChunk * 8).BitmapBlockPresent;

    private long SectorBitmapPos
    {
        get => new BatEntry(_batData, BlocksPerChunk * 8).FileOffsetMB * Sizes.OneMiB;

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
        return new BatEntry(_batData, block * 8).FileOffsetMB * Sizes.OneMiB;
    }

    public PayloadBlockStatus GetBlockStatus(int block)
    {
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
        var bytesPerBlock = (int)(Sizes.OneMiB / BlocksPerChunk);
        var offset = bytesPerBlock * block;

        _file.Position = SectorBitmapPos + offset;
        _file.Write(_sectorBitmap, offset, bytesPerBlock);
    }

    public ValueTask WriteBlockBitmapAsync(int block, CancellationToken cancellationToken)
    {
        var bytesPerBlock = (int)(Sizes.OneMiB / BlocksPerChunk);
        var offset = bytesPerBlock * block;

        _file.Position = SectorBitmapPos + offset;
        return _file.WriteAsync(_sectorBitmap.AsMemory(offset, bytesPerBlock), cancellationToken);
    }

    public void WriteSectorBitmap()
    {
        _file.Position = SectorBitmapPos;
        _file.Write(_sectorBitmap, 0, _sectorBitmap.Length);
    }

    public ValueTask WriteSectorBitmapAsync(CancellationToken cancellationToken)
    {
        _file.Position = SectorBitmapPos;
        return _file.WriteAsync(_sectorBitmap, cancellationToken);
    }

    internal PayloadBlockStatus AllocateSpaceForBlock(int block)
    {
        var dataModified = false;
        var sectorBitmapModified = false;
        long previousSectorBitmapPos = 0;

        var blockEntry = new BatEntry(_batData, block * 8);
        var previousBlockEntry = blockEntry;
        var previousStatus = blockEntry.PayloadBlockStatus;
        var isLocallyZeroed = IsLocallyZeroedState(previousStatus);

        if (blockEntry.FileOffsetMB == 0)
        {
            blockEntry.FileOffsetMB = AllocateSpace((int)_fileParameters.BlockSize, zero: isLocallyZeroed) / Sizes.OneMiB;
            dataModified = true;
        }
        else if (isLocallyZeroed)
        {
            ClearRange(blockEntry.FileOffsetMB * Sizes.OneMiB, (int)_fileParameters.BlockSize);
        }

        if (previousStatus is not PayloadBlockStatus.FullyPresent
            and not PayloadBlockStatus.PartiallyPresent)
        {
            if ((_fileParameters.Flags & FileParametersFlags.HasParent) != 0
                && previousStatus == PayloadBlockStatus.NotPresent)
            {
                if (!HasSectorBitmap)
                {
                    previousSectorBitmapPos = SectorBitmapPos;
                    SectorBitmapPos = AllocateSpace((int)Sizes.OneMiB, zero: true);
                    sectorBitmapModified = true;
                }
                else
                {
                    ClearBlockBitmap(block);
                }

                blockEntry.PayloadBlockStatus = PayloadBlockStatus.PartiallyPresent;
            }
            else
            {
                blockEntry.PayloadBlockStatus = PayloadBlockStatus.FullyPresent;
            }

            dataModified = true;
        }

        if (dataModified)
        {
            blockEntry.WriteTo(_batData, block * 8);

            try
            {
                _bat.Position = _chunk * (BlocksPerChunk + 1) * 8;
                _bat.Write(_batData, 0, _batData.Length);
            }
            catch
            {
                previousBlockEntry.WriteTo(_batData, block * 8);
                if (sectorBitmapModified)
                {
                    SectorBitmapPos = previousSectorBitmapPos;
                }

                throw;
            }
        }

        return blockEntry.PayloadBlockStatus;
    }

    internal async ValueTask<PayloadBlockStatus> AllocateSpaceForBlockAsync(int block, CancellationToken cancellationToken)
    {
        var dataModified = false;
        var sectorBitmapModified = false;
        long previousSectorBitmapPos = 0;

        var blockEntry = new BatEntry(_batData, block * 8);
        var previousBlockEntry = blockEntry;
        var previousStatus = blockEntry.PayloadBlockStatus;
        var isLocallyZeroed = IsLocallyZeroedState(previousStatus);

        if (blockEntry.FileOffsetMB == 0)
        {
            blockEntry.FileOffsetMB = await AllocateSpaceAsync((int)_fileParameters.BlockSize, zero: isLocallyZeroed, cancellationToken).ConfigureAwait(false) / Sizes.OneMiB;
            dataModified = true;
        }
        else if (isLocallyZeroed)
        {
            await ClearRangeAsync(blockEntry.FileOffsetMB * Sizes.OneMiB, (int)_fileParameters.BlockSize, cancellationToken).ConfigureAwait(false);
        }

        if (previousStatus is not PayloadBlockStatus.FullyPresent
            and not PayloadBlockStatus.PartiallyPresent)
        {
            if ((_fileParameters.Flags & FileParametersFlags.HasParent) != 0
                && previousStatus == PayloadBlockStatus.NotPresent)
            {
                if (!HasSectorBitmap)
                {
                    previousSectorBitmapPos = SectorBitmapPos;
                    SectorBitmapPos = await AllocateSpaceAsync((int)Sizes.OneMiB, zero: true, cancellationToken).ConfigureAwait(false);
                    sectorBitmapModified = true;
                }
                else
                {
                    await ClearBlockBitmapAsync(block, cancellationToken).ConfigureAwait(false);
                }

                blockEntry.PayloadBlockStatus = PayloadBlockStatus.PartiallyPresent;
            }
            else
            {
                blockEntry.PayloadBlockStatus = PayloadBlockStatus.FullyPresent;
            }

            dataModified = true;
        }

        if (dataModified)
        {
            blockEntry.WriteTo(_batData, block * 8);

            try
            {
                _bat.Position = _chunk * (BlocksPerChunk + 1) * 8;
                await _bat.WriteAsync(_batData, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                previousBlockEntry.WriteTo(_batData, block * 8);
                if (sectorBitmapModified)
                {
                    SectorBitmapPos = previousSectorBitmapPos;
                }

                throw;
            }
        }

        return blockEntry.PayloadBlockStatus;
    }

    private static bool IsLocallyZeroedState(PayloadBlockStatus status)
        => status is PayloadBlockStatus.Undefined
            or PayloadBlockStatus.Zero
            or PayloadBlockStatus.Unmapped;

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

    private void ClearRange(long offset, int sizeBytes)
    {
        const int maxChunkBytes = 64 * Sizes.OneKiB;
        var chunkSize = Math.Min(sizeBytes, maxChunkBytes);
        var zeroBuffer = ArrayPool<byte>.Shared.Rent(chunkSize);
        try
        {
            Array.Clear(zeroBuffer, 0, chunkSize);
            _file.Position = offset;

            var remaining = sizeBytes;
            while (remaining > 0)
            {
                var toWrite = Math.Min(remaining, chunkSize);
                _file.Write(zeroBuffer, 0, toWrite);
                remaining -= toWrite;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(zeroBuffer);
        }
    }

    private async ValueTask ClearRangeAsync(long offset, int sizeBytes, CancellationToken cancellationToken)
    {
        const int maxChunkBytes = 64 * Sizes.OneKiB;
        var chunkSize = Math.Min(sizeBytes, maxChunkBytes);
        var zeroBuffer = ArrayPool<byte>.Shared.Rent(chunkSize);
        try
        {
            Array.Clear(zeroBuffer, 0, chunkSize);
            _file.Position = offset;

            var remaining = sizeBytes;
            while (remaining > 0)
            {
                var toWrite = Math.Min(remaining, chunkSize);
                await _file.WriteAsync(zeroBuffer.AsMemory(0, toWrite), cancellationToken).ConfigureAwait(false);
                remaining -= toWrite;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(zeroBuffer);
        }
    }

    internal byte[] LoadSectorBitmap()
    {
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

    private long AllocateSpace(int sizeBytes, bool zero)
    {
        if (!_freeSpace.TryAllocate(sizeBytes, out var pos))
        {
            pos = MathUtilities.RoundUp(_file.Length, Sizes.OneMiB);
            _file.SetLength(pos + sizeBytes);
            _freeSpace.ExtendTo(pos + sizeBytes, false);
        }

        if (zero)
        {
            ClearRange(pos, sizeBytes);
        }

        return pos;
    }

    private async ValueTask<long> AllocateSpaceAsync(int sizeBytes, bool zero, CancellationToken cancellationToken)
    {
        if (!_freeSpace.TryAllocate(sizeBytes, out var pos))
        {
            pos = MathUtilities.RoundUp(_file.Length, Sizes.OneMiB);
            _file.SetLength(pos + sizeBytes);
            _freeSpace.ExtendTo(pos + sizeBytes, false);
        }

        if (zero)
        {
            await ClearRangeAsync(pos, sizeBytes, cancellationToken).ConfigureAwait(false);
        }

        return pos;
    }
}