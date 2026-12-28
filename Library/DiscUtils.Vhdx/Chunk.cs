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
using System.Collections.Generic;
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
    private readonly BatAllocationValidator _validator;
    private byte[] _sectorBitmap;

    internal Chunk(Stream bat, SparseStream file, FreeSpaceTable freeSpace, FileParameters fileParameters, int chunk,
                   int blocksPerChunk, BatAllocationValidator validator = null)
    {
        _bat = bat;
        _file = file;
        _freeSpace = freeSpace;
        _fileParameters = fileParameters;
        _chunk = chunk;
        BlocksPerChunk = blocksPerChunk;
        _validator = validator;

        var chunkBatSize = (BlocksPerChunk + 1) * 8;

        _bat.Position = (long)_chunk * chunkBatSize;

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

    internal bool HasUncertainMetadata { get; private set; }

    public bool HasSectorBitmap => new BatEntry(_batData, BlocksPerChunk * 8).BitmapBlockPresent;

    private long SectorBitmapPos => new BatEntry(_batData, BlocksPerChunk * 8).FileOffsetMB * Sizes.OneMiB;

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
        GetBlockBitmapRange(block, out var offset, out var bytesPerBlock);
        var data = LoadSectorBitmap();
        return new AllocationBitmap(data, offset, bytesPerBlock);
    }

    public async ValueTask<AllocationBitmap> GetBlockBitmapAsync(int block, CancellationToken cancellationToken)
    {
        GetBlockBitmapRange(block, out var offset, out var bytesPerBlock);
        var data = await LoadSectorBitmapAsync(cancellationToken).ConfigureAwait(false);
        return new AllocationBitmap(data, offset, bytesPerBlock);
    }

    public void WriteBlockBitmap(int block)
    {
        var segment = GetBlockBitmap(block).Bitmap;
        _file.Position = SectorBitmapPos + segment.Offset;
        _file.Write(segment.Array!, segment.Offset, segment.Count);
    }

    public async ValueTask WriteBlockBitmapAsync(int block, CancellationToken cancellationToken)
    {
        var bitmap = await GetBlockBitmapAsync(block, cancellationToken).ConfigureAwait(false);
        var segment = bitmap.Bitmap;
        _file.Position = SectorBitmapPos + segment.Offset;
        await _file.WriteAsync(segment.Array.AsMemory(segment.Offset, segment.Count), cancellationToken).ConfigureAwait(false);
    }

    public void WriteSectorBitmap()
    {
        var data = LoadSectorBitmap();
        _file.Position = SectorBitmapPos;
        _file.Write(data, 0, data.Length);
    }

    public async ValueTask WriteSectorBitmapAsync(CancellationToken cancellationToken)
    {
        var data = await LoadSectorBitmapAsync(cancellationToken).ConfigureAwait(false);
        _file.Position = SectorBitmapPos;
        await _file.WriteAsync(data, cancellationToken).ConfigureAwait(false);
    }

    internal static void ValidatePayloadBlockStatus(PayloadBlockStatus status, bool hasParent)
    {
        switch (status)
        {
            case PayloadBlockStatus.NotPresent:
            case PayloadBlockStatus.Undefined:
            case PayloadBlockStatus.Zero:
            case PayloadBlockStatus.Unmapped:
            case PayloadBlockStatus.FullyPresent:
                return;
            case PayloadBlockStatus.PartiallyPresent:
                if (!hasParent)
                {
                    throw new IOException("Invalid VHDX BAT state: PartiallyPresent is only valid on differencing disks");
                }

                return;
            default:
                throw new IOException($"Invalid VHDX payload block status: {(ulong)status}");
        }
    }

    internal long GetValidatedBlockPosition(int block)
    {
        var entry = new BatEntry(_batData, block * 8);
        var pos = entry.FileOffsetMB * Sizes.OneMiB;
        ValidateBlockExtent(block, pos, _fileParameters.BlockSize);
        return pos;
    }

    internal void ValidateNonPresentBlockEntry(int block, PayloadBlockStatus status)
    {
        var entry = new BatEntry(_batData, block * 8);
        if (entry.FileOffsetMB != 0)
        {
            if (status is PayloadBlockStatus.NotPresent or PayloadBlockStatus.Zero)
            {
                throw new IOException($"Invalid non-zero FileOffsetMB for VHDX block status {status}");
            }

            ValidateBlockExtent(block, entry.FileOffsetMB * Sizes.OneMiB, _fileParameters.BlockSize);
        }
    }

    internal void ValidateSectorBitmapPresent()
    {
        var sbEntry = new BatEntry(_batData, BlocksPerChunk * 8);
        if (!sbEntry.BitmapBlockPresent || sbEntry.FileOffsetMB == 0)
        {
            throw new IOException("Invalid VHDX BAT: missing sector bitmap for PartiallyPresent block");
        }

        ValidateSectorBitmapExtent(sbEntry.FileOffsetMB * Sizes.OneMiB);
    }

    internal BlockWritePreparation PrepareBlockForWrite(int block, bool isFullBlockWrite)
    {
        var plan = PlanBlockWrite(block, isFullBlockWrite);
        long payloadPos = plan.ExistingPayloadPos;
        var ownsNewPayload = false;
        long sbPos = plan.ExistingSectorBitmapPos;
        var ownsNewSb = false;

        try
        {
            if (plan.NeedAllocatePayload)
            {
                payloadPos = AllocateSpace((int)_fileParameters.BlockSize, zero: plan.NeedZeroPayloadBlock);
                ownsNewPayload = true;
            }
            else if (plan.NeedZeroPayloadBlock)
            {
                _file.Position = payloadPos;
                _file.Clear((int)_fileParameters.BlockSize);
            }

            if (plan.NeedAllocateSectorBitmap)
            {
                sbPos = AllocateSpace((int)Sizes.OneMiB, zero: true);
                ownsNewSb = true;
            }
            else if (plan.NeedLoadExistingSectorBitmap)
            {
                LoadSectorBitmap();
            }

            return new BlockWritePreparation(
                plan.OldStatus,
                plan.TargetStatus,
                payloadPos,
                ownsNewPayload,
                sbPos,
                ownsNewSb);
        }
        catch
        {
            ReleasePrivateAllocations(payloadPos, ownsNewPayload, sbPos, ownsNewSb);
            throw;
        }
    }

    internal async ValueTask<BlockWritePreparation> PrepareBlockForWriteAsync(
        int block,
        bool isFullBlockWrite,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var plan = PlanBlockWrite(block, isFullBlockWrite);
        long payloadPos = plan.ExistingPayloadPos;
        var ownsNewPayload = false;
        long sbPos = plan.ExistingSectorBitmapPos;
        var ownsNewSb = false;

        try
        {
            if (plan.NeedAllocatePayload)
            {
                payloadPos = await AllocateSpaceAsync((int)_fileParameters.BlockSize, zero: plan.NeedZeroPayloadBlock, cancellationToken).ConfigureAwait(false);
                ownsNewPayload = true;
            }
            else if (plan.NeedZeroPayloadBlock)
            {
                _file.Position = payloadPos;
                await _file.ClearAsync((int)_fileParameters.BlockSize, cancellationToken).ConfigureAwait(false);
            }

            if (plan.NeedAllocateSectorBitmap)
            {
                sbPos = await AllocateSpaceAsync((int)Sizes.OneMiB, zero: true, cancellationToken).ConfigureAwait(false);
                ownsNewSb = true;
            }
            else if (plan.NeedLoadExistingSectorBitmap)
            {
                await LoadSectorBitmapAsync(cancellationToken).ConfigureAwait(false);
            }

            return new BlockWritePreparation(
                plan.OldStatus,
                plan.TargetStatus,
                payloadPos,
                ownsNewPayload,
                sbPos,
                ownsNewSb);
        }
        catch
        {
            ReleasePrivateAllocations(payloadPos, ownsNewPayload, sbPos, ownsNewSb);
            throw;
        }
    }

    internal void AbortPreparedBlockWrite(in BlockWritePreparation prep)
    {
        ReleasePrivateAllocations(
            prep.PayloadFilePos,
            prep.OwnsNewPayloadAllocation,
            prep.SectorBitmapFilePos,
            prep.OwnsNewSectorBitmapAllocation);
    }

    internal void CommitBlockWrite(int block, int sectorIndex, int sectorCount, in BlockWritePreparation prep)
    {
        var bitmapCommitted = false;
        byte[] newFullBitmap = null;

        if (prep.TargetStatus == PayloadBlockStatus.PartiallyPresent)
        {
            GetBlockBitmapRange(block, out var sliceOffset, out var sliceLength);
            var stagedSlice = StageBlockBitmapSlice(prep, sliceOffset, sliceLength, sectorIndex, sectorCount, out var needsBitmapWrite, out newFullBitmap);

            if (needsBitmapWrite)
            {
                try
                {
                    _file.Position = prep.SectorBitmapFilePos + sliceOffset;
                    _file.Write(stagedSlice, 0, sliceLength);
                }
                catch
                {
                    _sectorBitmap = null;
                    if (prep.OldStatus != PayloadBlockStatus.PartiallyPresent)
                    {
                        AbortPreparedBlockWrite(prep);
                    }

                    throw;
                }

                if (!prep.OwnsNewSectorBitmapAllocation && _sectorBitmap != null)
                {
                    System.Buffer.BlockCopy(stagedSlice, 0, _sectorBitmap, sliceOffset, sliceLength);
                }

                bitmapCommitted = true;
            }
        }

        var needsBatWrite = prep.OldStatus != prep.TargetStatus
                            || prep.OwnsNewPayloadAllocation
                            || prep.OwnsNewSectorBitmapAllocation;

        if (!needsBatWrite)
        {
            return;
        }

        if (prep.OwnsNewSectorBitmapAllocation)
        {
            var sbEntry = new BatEntry
            {
                BitmapBlockPresent = true,
                FileOffsetMB = prep.SectorBitmapFilePos / Sizes.OneMiB
            };
            WriteSingleBatEntry(BlocksPerChunk, sbEntry);
            _validator?.RegisterCommittedAllocation(GetLinearBatIndex(BlocksPerChunk), prep.SectorBitmapFilePos, Sizes.OneMiB);
            if (bitmapCommitted && newFullBitmap != null)
            {
                _sectorBitmap = newFullBitmap;
            }
        }

        var blockEntry = new BatEntry
        {
            PayloadBlockStatus = prep.TargetStatus,
            FileOffsetMB = prep.PayloadFilePos / Sizes.OneMiB
        };
        WriteSingleBatEntry(block, blockEntry);
        _validator?.RegisterCommittedAllocation(GetLinearBatIndex(block), prep.PayloadFilePos, _fileParameters.BlockSize);
    }

    internal async ValueTask CommitBlockWriteAsync(
        int block,
        int sectorIndex,
        int sectorCount,
        BlockWritePreparation prep,
        CancellationToken cancellationToken)
    {
        var bitmapCommitted = false;
        byte[] newFullBitmap = null;

        if (prep.TargetStatus == PayloadBlockStatus.PartiallyPresent)
        {
            GetBlockBitmapRange(block, out var sliceOffset, out var sliceLength);
            var stagedSlice = StageBlockBitmapSlice(prep, sliceOffset, sliceLength, sectorIndex, sectorCount, out var needsBitmapWrite, out newFullBitmap);

            if (needsBitmapWrite)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    if (prep.OldStatus != PayloadBlockStatus.PartiallyPresent)
                    {
                        AbortPreparedBlockWrite(prep);
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                }

                try
                {
                    _file.Position = prep.SectorBitmapFilePos + sliceOffset;
                    await _file.WriteAsync(stagedSlice.AsMemory(0, sliceLength), cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    _sectorBitmap = null;
                    if (prep.OldStatus != PayloadBlockStatus.PartiallyPresent)
                    {
                        AbortPreparedBlockWrite(prep);
                    }

                    throw;
                }

                if (!prep.OwnsNewSectorBitmapAllocation && _sectorBitmap != null)
                {
                    System.Buffer.BlockCopy(stagedSlice, 0, _sectorBitmap, sliceOffset, sliceLength);
                }

                bitmapCommitted = true;
            }
        }

        var needsBatWrite = prep.OldStatus != prep.TargetStatus
                            || prep.OwnsNewPayloadAllocation
                            || prep.OwnsNewSectorBitmapAllocation;

        if (!needsBatWrite)
        {
            return;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            if (prep.OldStatus != PayloadBlockStatus.PartiallyPresent)
            {
                AbortPreparedBlockWrite(prep);
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        if (prep.OwnsNewSectorBitmapAllocation)
        {
            var sbEntry = new BatEntry
            {
                BitmapBlockPresent = true,
                FileOffsetMB = prep.SectorBitmapFilePos / Sizes.OneMiB
            };
            await WriteSingleBatEntryAsync(BlocksPerChunk, sbEntry, cancellationToken).ConfigureAwait(false);
            _validator?.RegisterCommittedAllocation(GetLinearBatIndex(BlocksPerChunk), prep.SectorBitmapFilePos, Sizes.OneMiB);
            if (bitmapCommitted && newFullBitmap != null)
            {
                _sectorBitmap = newFullBitmap;
            }
        }

        var blockEntry = new BatEntry
        {
            PayloadBlockStatus = prep.TargetStatus,
            FileOffsetMB = prep.PayloadFilePos / Sizes.OneMiB
        };
        await WriteSingleBatEntryAsync(block, blockEntry, cancellationToken).ConfigureAwait(false);
        _validator?.RegisterCommittedAllocation(GetLinearBatIndex(block), prep.PayloadFilePos, _fileParameters.BlockSize);
    }

    internal void AllocateFixedBlocks(int blockCount, long dirtyPreExistingLimit, bool requiresExplicitZero)
    {
        var stagedBat = (byte[])_batData.Clone();
        var allocated = new List<KeyValuePair<int, long>>(blockCount);

        try
        {
            for (var block = 0; block < blockCount; block++)
            {
                var entry = new BatEntry(stagedBat, block * 8);
                if (entry.PayloadBlockStatus == PayloadBlockStatus.FullyPresent && entry.FileOffsetMB != 0)
                {
                    continue;
                }

                var pos = AllocateSpaceForFixedBlock((int)_fileParameters.BlockSize, dirtyPreExistingLimit, requiresExplicitZero);
                allocated.Add(new KeyValuePair<int, long>(block, pos));

                entry.FileOffsetMB = pos / Sizes.OneMiB;
                entry.PayloadBlockStatus = PayloadBlockStatus.FullyPresent;
                entry.WriteTo(stagedBat, block * 8);
            }
        }
        catch
        {
            foreach (var item in allocated)
            {
                _freeSpace.Release(item.Value, _fileParameters.BlockSize);
            }

            throw;
        }

        if (allocated.Count == 0)
        {
            return;
        }

        try
        {
            _bat.Position = (long)_chunk * (BlocksPerChunk + 1) * 8;
            _bat.Write(stagedBat, 0, stagedBat.Length);
        }
        catch
        {
            HasUncertainMetadata = true;
            throw;
        }

        System.Buffer.BlockCopy(stagedBat, 0, _batData, 0, stagedBat.Length);
        foreach (var item in allocated)
        {
            _validator?.RegisterCommittedAllocation(GetLinearBatIndex(item.Key), item.Value, _fileParameters.BlockSize);
        }
    }

    internal async ValueTask AllocateFixedBlocksAsync(
        int blockCount,
        long dirtyPreExistingLimit,
        bool requiresExplicitZero,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var stagedBat = (byte[])_batData.Clone();
        var allocated = new List<KeyValuePair<int, long>>(blockCount);

        try
        {
            for (var block = 0; block < blockCount; block++)
            {
                var entry = new BatEntry(stagedBat, block * 8);
                if (entry.PayloadBlockStatus == PayloadBlockStatus.FullyPresent && entry.FileOffsetMB != 0)
                {
                    continue;
                }

                var pos = await AllocateSpaceForFixedBlockAsync(
                    (int)_fileParameters.BlockSize,
                    dirtyPreExistingLimit,
                    requiresExplicitZero,
                    cancellationToken).ConfigureAwait(false);
                allocated.Add(new KeyValuePair<int, long>(block, pos));

                entry.FileOffsetMB = pos / Sizes.OneMiB;
                entry.PayloadBlockStatus = PayloadBlockStatus.FullyPresent;
                entry.WriteTo(stagedBat, block * 8);
            }
        }
        catch
        {
            foreach (var item in allocated)
            {
                _freeSpace.Release(item.Value, _fileParameters.BlockSize);
            }

            throw;
        }

        if (allocated.Count == 0)
        {
            return;
        }

        try
        {
            _bat.Position = (long)_chunk * (BlocksPerChunk + 1) * 8;
            await _bat.WriteAsync(stagedBat, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            HasUncertainMetadata = true;
            throw;
        }

        System.Buffer.BlockCopy(stagedBat, 0, _batData, 0, stagedBat.Length);
        foreach (var item in allocated)
        {
            _validator?.RegisterCommittedAllocation(GetLinearBatIndex(item.Key), item.Value, _fileParameters.BlockSize);
        }
    }

    internal byte[] LoadSectorBitmap()
    {
        if (_sectorBitmap == null)
        {
            ValidateSectorBitmapPresent();
            _file.Position = SectorBitmapPos;
            _sectorBitmap = _file.ReadExactly((int)Sizes.OneMiB);
        }

        return _sectorBitmap;
    }

    internal async ValueTask<byte[]> LoadSectorBitmapAsync(CancellationToken cancellationToken)
    {
        if (_sectorBitmap == null)
        {
            ValidateSectorBitmapPresent();
            _file.Position = SectorBitmapPos;
            _sectorBitmap = await _file.ReadExactlyAsync((int)Sizes.OneMiB, cancellationToken).ConfigureAwait(false);
        }

        return _sectorBitmap;
    }

    private BlockWritePlan PlanBlockWrite(int block, bool isFullBlockWrite)
    {
        var hasParent = (_fileParameters.Flags & FileParametersFlags.HasParent) != 0;
        var blockEntry = new BatEntry(_batData, block * 8);
        var oldStatus = blockEntry.PayloadBlockStatus;

        ValidatePayloadBlockStatus(oldStatus, hasParent);

        var existingPayloadPos = blockEntry.FileOffsetMB * Sizes.OneMiB;
        if (oldStatus is PayloadBlockStatus.FullyPresent or PayloadBlockStatus.PartiallyPresent)
        {
            if (blockEntry.FileOffsetMB == 0)
            {
                throw new IOException($"Invalid zero FileOffsetMB for VHDX block status {oldStatus}");
            }

            ValidateBlockExtent(block, existingPayloadPos, _fileParameters.BlockSize);
        }
        else if (blockEntry.FileOffsetMB != 0)
        {
            if (oldStatus is PayloadBlockStatus.NotPresent or PayloadBlockStatus.Zero)
            {
                throw new IOException($"Invalid non-zero FileOffsetMB for VHDX block status {oldStatus}");
            }

            ValidateBlockExtent(block, existingPayloadPos, _fileParameters.BlockSize);
        }

        var sbEntry = new BatEntry(_batData, BlocksPerChunk * 8);
        var existingSbPos = sbEntry.FileOffsetMB * Sizes.OneMiB;
        if (sbEntry.BitmapBlockPresent || sbEntry.FileOffsetMB != 0)
        {
            if (!sbEntry.BitmapBlockPresent || sbEntry.FileOffsetMB == 0)
            {
                throw new IOException("Invalid VHDX sector bitmap BAT entry");
            }

            ValidateSectorBitmapExtent(existingSbPos);
        }

        if (oldStatus == PayloadBlockStatus.FullyPresent)
        {
            return new BlockWritePlan(
                oldStatus,
                PayloadBlockStatus.FullyPresent,
                existingPayloadPos,
                needAllocatePayload: false,
                needZeroPayloadBlock: false,
                existingSbPos,
                needAllocateSectorBitmap: false,
                needLoadExistingSectorBitmap: false);
        }

        if (oldStatus == PayloadBlockStatus.PartiallyPresent)
        {
            if (!sbEntry.BitmapBlockPresent)
            {
                throw new IOException("Invalid VHDX BAT: missing sector bitmap for PartiallyPresent block");
            }

            var targetForPartial = isFullBlockWrite
                ? PayloadBlockStatus.FullyPresent
                : PayloadBlockStatus.PartiallyPresent;

            return new BlockWritePlan(
                oldStatus,
                targetForPartial,
                existingPayloadPos,
                needAllocatePayload: false,
                needZeroPayloadBlock: false,
                existingSbPos,
                needAllocateSectorBitmap: false,
                needLoadExistingSectorBitmap: targetForPartial == PayloadBlockStatus.PartiallyPresent);
        }

        // Old status is NotPresent (0), Undefined (1), Zero (2), or Unmapped (3).
        var targetStatus = (!isFullBlockWrite && hasParent && oldStatus == PayloadBlockStatus.NotPresent)
            ? PayloadBlockStatus.PartiallyPresent
            : PayloadBlockStatus.FullyPresent;

        var needZeroPayloadBlock = targetStatus == PayloadBlockStatus.FullyPresent && !isFullBlockWrite;
        var needAllocatePayload = blockEntry.FileOffsetMB == 0;
        var needSectorBitmap = targetStatus == PayloadBlockStatus.PartiallyPresent;
        var needAllocateSb = needSectorBitmap && !sbEntry.BitmapBlockPresent;
        var needLoadExistingSb = needSectorBitmap && sbEntry.BitmapBlockPresent;

        return new BlockWritePlan(
            oldStatus,
            targetStatus,
            existingPayloadPos,
            needAllocatePayload,
            needZeroPayloadBlock,
            existingSbPos,
            needAllocateSb,
            needLoadExistingSb);
    }

    private byte[] StageBlockBitmapSlice(
        in BlockWritePreparation prep,
        int sliceOffset,
        int sliceLength,
        int sectorIndex,
        int sectorCount,
        out bool needsBitmapWrite,
        out byte[] newFullBitmap)
    {
        if (prep.OwnsNewSectorBitmapAllocation)
        {
            newFullBitmap = new byte[Sizes.OneMiB];
            var bitmap = new AllocationBitmap(newFullBitmap, sliceOffset, sliceLength);
            bitmap.MarkBitsAllocated(sectorIndex, sectorCount);

            var slice = new byte[sliceLength];
            var seg = bitmap.Bitmap;
            System.Buffer.BlockCopy(seg.Array!, seg.Offset, slice, 0, seg.Count);
            needsBitmapWrite = true;
            return slice;
        }

        newFullBitmap = null;
        var staged = new byte[sliceLength];

        if (prep.OldStatus == PayloadBlockStatus.PartiallyPresent)
        {
            var existingSegment = GetBlockBitmap(GetBlockIndexFromSliceOffset(sliceOffset, sliceLength)).Bitmap;
            System.Buffer.BlockCopy(existingSegment.Array!, existingSegment.Offset, staged, 0, existingSegment.Count);

            var stagedBitmap = new AllocationBitmap(staged, 0, sliceLength);
            needsBitmapWrite = stagedBitmap.MarkBitsAllocated(sectorIndex, sectorCount);
            return staged;
        }

        // Transitioning NotPresent (0) -> PartiallyPresent (7) using an existing chunk sector bitmap:
        // start from an all-zero slice and mark only the sectors written in this operation.
        var freshBitmap = new AllocationBitmap(staged, 0, sliceLength);
        freshBitmap.MarkBitsAllocated(sectorIndex, sectorCount);
        needsBitmapWrite = true;
        return staged;
    }

    private void WriteSingleBatEntry(int slotIndex, BatEntry entry)
    {
        var entryBytes = new byte[8];
        entry.WriteTo(entryBytes, 0);

        try
        {
            _bat.Position = (long)_chunk * (BlocksPerChunk + 1) * 8 + slotIndex * 8L;
            _bat.Write(entryBytes, 0, entryBytes.Length);
        }
        catch
        {
            HasUncertainMetadata = true;
            throw;
        }

        System.Buffer.BlockCopy(entryBytes, 0, _batData, slotIndex * 8, entryBytes.Length);
    }

    private async ValueTask WriteSingleBatEntryAsync(int slotIndex, BatEntry entry, CancellationToken cancellationToken)
    {
        var entryBytes = new byte[8];
        entry.WriteTo(entryBytes, 0);

        try
        {
            _bat.Position = (long)_chunk * (BlocksPerChunk + 1) * 8 + slotIndex * 8L;
            await _bat.WriteAsync(entryBytes, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            HasUncertainMetadata = true;
            throw;
        }

        System.Buffer.BlockCopy(entryBytes, 0, _batData, slotIndex * 8, entryBytes.Length);
    }

    private void ReleasePrivateAllocations(long payloadPos, bool ownsPayload, long sbPos, bool ownsSb)
    {
        if (ownsSb)
        {
            _freeSpace.Release(sbPos, Sizes.OneMiB);
        }

        if (ownsPayload)
        {
            _freeSpace.Release(payloadPos, _fileParameters.BlockSize);
        }
    }

    private void GetBlockBitmapRange(int block, out int offset, out int bytesPerBlock)
    {
        bytesPerBlock = (int)(Sizes.OneMiB / BlocksPerChunk);
        offset = bytesPerBlock * block;
    }

    private static int GetBlockIndexFromSliceOffset(int sliceOffset, int sliceLength) => sliceOffset / sliceLength;

    private long GetLinearBatIndex(int slotIndex) => (long)_chunk * (BlocksPerChunk + 1) + slotIndex;

    private void ValidateBlockExtent(int block, long filePos, long length)
    {
        if (_validator != null)
        {
            _validator.ValidateExistingExtent(GetLinearBatIndex(block), filePos, length, _file.Length);
        }
        else if (filePos < Sizes.OneMiB || filePos % Sizes.OneMiB != 0 || filePos > _file.Length || length > _file.Length - filePos)
        {
            throw new IOException("Invalid VHDX payload block offset");
        }
    }

    private void ValidateSectorBitmapExtent(long filePos)
    {
        if (_validator != null)
        {
            _validator.ValidateExistingExtent(GetLinearBatIndex(BlocksPerChunk), filePos, Sizes.OneMiB, _file.Length);
        }
        else if (filePos < Sizes.OneMiB || filePos % Sizes.OneMiB != 0 || filePos > _file.Length || Sizes.OneMiB > _file.Length - filePos)
        {
            throw new IOException("Invalid VHDX sector bitmap offset");
        }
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
            _file.Position = pos;
            _file.Clear(sizeBytes);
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
            _file.Position = pos;
            await _file.ClearAsync(sizeBytes, cancellationToken).ConfigureAwait(false);
        }

        return pos;
    }

    private long AllocateSpaceForFixedBlock(int sizeBytes, long dirtyPreExistingLimit, bool requiresExplicitZero)
    {
        if (!_freeSpace.TryAllocate(sizeBytes, out var pos))
        {
            pos = MathUtilities.RoundUp(_file.Length, Sizes.OneMiB);
            _file.SetLength(pos + sizeBytes);
            _freeSpace.ExtendTo(pos + sizeBytes, false);
        }

        if (requiresExplicitZero)
        {
            _file.Position = pos;
            _file.Clear(sizeBytes);
        }
        else if (pos < dirtyPreExistingLimit)
        {
            var dirtyBytes = (int)Math.Min(sizeBytes, dirtyPreExistingLimit - pos);
            _file.Position = pos;
            _file.Clear(dirtyBytes);
        }

        return pos;
    }

    private async ValueTask<long> AllocateSpaceForFixedBlockAsync(
        int sizeBytes,
        long dirtyPreExistingLimit,
        bool requiresExplicitZero,
        CancellationToken cancellationToken)
    {
        if (!_freeSpace.TryAllocate(sizeBytes, out var pos))
        {
            pos = MathUtilities.RoundUp(_file.Length, Sizes.OneMiB);
            _file.SetLength(pos + sizeBytes);
            _freeSpace.ExtendTo(pos + sizeBytes, false);
        }

        if (requiresExplicitZero)
        {
            _file.Position = pos;
            await _file.ClearAsync(sizeBytes, cancellationToken).ConfigureAwait(false);
        }
        else if (pos < dirtyPreExistingLimit)
        {
            var dirtyBytes = (int)Math.Min(sizeBytes, dirtyPreExistingLimit - pos);
            _file.Position = pos;
            await _file.ClearAsync(dirtyBytes, cancellationToken).ConfigureAwait(false);
        }

        return pos;
    }

    internal readonly struct BlockWritePreparation
    {
        public BlockWritePreparation(
            PayloadBlockStatus oldStatus,
            PayloadBlockStatus targetStatus,
            long payloadFilePos,
            bool ownsNewPayloadAllocation,
            long sectorBitmapFilePos,
            bool ownsNewSectorBitmapAllocation)
        {
            OldStatus = oldStatus;
            TargetStatus = targetStatus;
            PayloadFilePos = payloadFilePos;
            OwnsNewPayloadAllocation = ownsNewPayloadAllocation;
            SectorBitmapFilePos = sectorBitmapFilePos;
            OwnsNewSectorBitmapAllocation = ownsNewSectorBitmapAllocation;
        }

        public PayloadBlockStatus OldStatus { get; }
        public PayloadBlockStatus TargetStatus { get; }
        public long PayloadFilePos { get; }
        public bool OwnsNewPayloadAllocation { get; }
        public long SectorBitmapFilePos { get; }
        public bool OwnsNewSectorBitmapAllocation { get; }
    }

    private readonly struct BlockWritePlan
    {
        public BlockWritePlan(
            PayloadBlockStatus oldStatus,
            PayloadBlockStatus targetStatus,
            long existingPayloadPos,
            bool needAllocatePayload,
            bool needZeroPayloadBlock,
            long existingSectorBitmapPos,
            bool needAllocateSectorBitmap,
            bool needLoadExistingSectorBitmap)
        {
            OldStatus = oldStatus;
            TargetStatus = targetStatus;
            ExistingPayloadPos = existingPayloadPos;
            NeedAllocatePayload = needAllocatePayload;
            NeedZeroPayloadBlock = needZeroPayloadBlock;
            ExistingSectorBitmapPos = existingSectorBitmapPos;
            NeedAllocateSectorBitmap = needAllocateSectorBitmap;
            NeedLoadExistingSectorBitmap = needLoadExistingSectorBitmap;
        }

        public PayloadBlockStatus OldStatus { get; }
        public PayloadBlockStatus TargetStatus { get; }
        public long ExistingPayloadPos { get; }
        public bool NeedAllocatePayload { get; }
        public bool NeedZeroPayloadBlock { get; }
        public long ExistingSectorBitmapPos { get; }
        public bool NeedAllocateSectorBitmap { get; }
        public bool NeedLoadExistingSectorBitmap { get; }
    }
}

internal sealed class BatAllocationValidator
{
    private readonly List<StreamExtent> _structuralExtents;
    private readonly Dictionary<long, StreamExtent> _batExtentsByIndex;

    public BatAllocationValidator(List<StreamExtent> structuralExtents, Dictionary<long, StreamExtent> batExtentsByIndex)
    {
        _structuralExtents = structuralExtents;
        _batExtentsByIndex = batExtentsByIndex;
    }

    public void ValidateExistingExtent(long linearBatIndex, long filePos, long length, long currentFileLength)
    {
        if (filePos < Sizes.OneMiB
            || filePos % Sizes.OneMiB != 0
            || length <= 0
            || filePos > currentFileLength
            || length > currentFileLength - filePos)
        {
            throw new IOException("Invalid VHDX BAT block offset or length");
        }

        var end = filePos + length;

        for (var i = 0; i < _structuralExtents.Count; i++)
        {
            var s = _structuralExtents[i];
            if (filePos < s.Start + s.Length && end > s.Start)
            {
                throw new IOException("VHDX BAT entry overlaps protected header, log or region structure");
            }
        }

        foreach (var kvp in _batExtentsByIndex)
        {
            if (kvp.Key == linearBatIndex)
            {
                continue;
            }

            var other = kvp.Value;
            if (filePos < other.Start + other.Length && end > other.Start)
            {
                throw new IOException("VHDX BAT entry overlaps another allocated payload or sector bitmap block");
            }
        }
    }

    public void RegisterCommittedAllocation(long linearBatIndex, long filePos, long length)
    {
        _batExtentsByIndex[linearBatIndex] = new StreamExtent(filePos, length);
    }
}
