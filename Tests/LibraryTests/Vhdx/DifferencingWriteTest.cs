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
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.Streams;
using DiscUtils.Vhdx;

namespace LibraryTests.Vhdx;

public class DifferencingWriteTest
{
    private static readonly Guid BatRegionGuid = new("2DC27766-F623-4200-9D64-115E9BFD4A08");

    [Fact]
    public void PartialWriteToLocallyOwnedZeroUndefinedUnmappedBlocksTransitionsToFullyPresent()
    {
        const int blockSize = (int)(2 * Sizes.OneMiB);
        using var parentMs = CreateFilledDynamicParent(0x5A);
        using var diffMs = CreateDifferencingStream(parentMs);

        var batOffset = GetBatOffset(diffMs);

        // Simulate locally-owned non-present BAT states: Undefined (1), Zero (2), Unmapped (3) with FileOffsetMB == 0.
        WriteRawBatEntry(diffMs, batOffset, 1, 1UL);
        WriteRawBatEntry(diffMs, batOffset, 2, 2UL);
        WriteRawBatEntry(diffMs, batOffset, 3, 3UL);

        using (var parentFile = new DiskImageFile(parentMs, Ownership.None))
        using (var diffFile = new DiskImageFile(diffMs, Ownership.None))
        using (var disk = new Disk([diffFile, parentFile], Ownership.None))
        {
            var patch = new byte[4096];
            for (var b = 1; b <= 3; b++)
            {
                patch.AsSpan().Fill((byte)(0x10 * b));
                disk.Content.Position = (long)b * blockSize;
                disk.Content.Write(patch, 0, patch.Length);
            }

            disk.Content.Flush();
        }

        for (var b = 1; b <= 3; b++)
        {
            var raw = ReadRawBatEntry(diffMs, batOffset, b);
            Assert.Equal(6UL, raw & 7UL);
            Assert.NotEqual(0UL, raw >> 20);
        }

        // Chunk 0 Sector Bitmap BAT entry (index 2048 for 2 MiB blocks) must not be allocated.
        Assert.Equal(0UL, ReadRawBatEntry(diffMs, batOffset, 2048));

        using (var parentFile = new DiskImageFile(parentMs, Ownership.None))
        using (var diffFile = new DiskImageFile(diffMs, Ownership.None))
        using (var disk = new Disk([diffFile, parentFile], Ownership.None))
        {
            for (var b = 1; b <= 3; b++)
            {
                VerifyBlockRangePattern(disk.Content, b, blockSize, 0, 4096, (byte)(0x10 * b), 0x00);
            }
        }
    }

    [Fact]
    public async Task PartialWriteToSoftAnchoredDirtyBlocksZeroesUnwrittenSectorsAsync()
    {
        const int blockSize = (int)(2 * Sizes.OneMiB);
        using var parentMs = CreateFilledDynamicParent(0x5A);
        using var diffMs = CreateDifferencingStream(parentMs);

        var batOffset = GetBatOffset(diffMs);
        var p1 = MathUtilities.RoundUp(diffMs.Length, Sizes.OneMiB);
        var p2 = p1 + blockSize;
        diffMs.SetLength(p2 + blockSize);

        var dirty = new byte[blockSize];
        dirty.AsSpan().Fill(0xAB);
        diffMs.Position = p1;
        diffMs.Write(dirty, 0, dirty.Length);
        diffMs.Position = p2;
        diffMs.Write(dirty, 0, dirty.Length);

        // Simulate vhdmp.sys soft-anchored Undefined (1) and Unmapped (3) entries retaining non-zero FileOffsetMB.
        WriteRawBatEntry(diffMs, batOffset, 4, ((ulong)(p1 / Sizes.OneMiB) << 20) | 1UL);
        WriteRawBatEntry(diffMs, batOffset, 5, ((ulong)(p2 / Sizes.OneMiB) << 20) | 3UL);

        using (var parentFile = new DiskImageFile(parentMs, Ownership.None))
        using (var diffFile = new DiskImageFile(diffMs, Ownership.None))
        using (var disk = new Disk([diffFile, parentFile], Ownership.None))
        {
            var patch4 = new byte[4096];
            patch4.AsSpan().Fill(0x44);
            disk.Content.Position = 4L * blockSize + 4096;
            disk.Content.Write(patch4.AsSpan());

            var patch5 = new byte[4096];
            patch5.AsSpan().Fill(0x55);
            disk.Content.Position = 5L * blockSize + 4096;
            await disk.Content.WriteAsync(patch5.AsMemory(), CancellationToken.None);
            disk.Content.Flush();
        }

        var raw4 = ReadRawBatEntry(diffMs, batOffset, 4);
        var raw5 = ReadRawBatEntry(diffMs, batOffset, 5);
        Assert.Equal(6UL, raw4 & 7UL);
        Assert.Equal((ulong)(p1 / Sizes.OneMiB), raw4 >> 20);
        Assert.Equal(6UL, raw5 & 7UL);
        Assert.Equal((ulong)(p2 / Sizes.OneMiB), raw5 >> 20);

        using (var parentFile = new DiskImageFile(parentMs, Ownership.None))
        using (var diffFile = new DiskImageFile(diffMs, Ownership.None))
        using (var disk = new Disk([diffFile, parentFile], Ownership.None))
        {
            VerifyBlockRangePattern(disk.Content, 4, blockSize, 4096, 8192, 0x44, 0x00);
            VerifyBlockRangePattern(disk.Content, 5, blockSize, 4096, 8192, 0x55, 0x00);
        }
    }

    [Fact]
    public async Task PartialWriteToNotPresentBlockClearsDirtySectorBitmapSliceAndPreservesNeighborsAsync()
    {
        const int blockSize = (int)(2 * Sizes.OneMiB);
        using var parentMs = CreateFilledDynamicParent(0x5A);
        using var diffMs = CreateDifferencingStream(parentMs);

        var batOffset = GetBatOffset(diffMs);
        var sbPos = MathUtilities.RoundUp(diffMs.Length, Sizes.OneMiB);
        var neighborBlockPos = sbPos + Sizes.OneMiB;
        var holePos = neighborBlockPos + blockSize;
        diffMs.SetLength(holePos + blockSize);

        // Pre-populate 1 MiB SB with 0xFF (simulating vhdmp.sys initialization) and set up Block 1 as an existing
        // PartiallyPresent neighbor whose first 8 sectors (byte 0 = 0xFF, rest 0x00) belong to the child.
        var dirtySb = new byte[Sizes.OneMiB];
        dirtySb.AsSpan().Fill(0xFF);
        dirtySb.AsSpan(512, 512).Clear();
        dirtySb[512] = 0xFF;
        diffMs.Position = sbPos;
        diffMs.Write(dirtySb, 0, dirtySb.Length);

        var neighborPayload = new byte[blockSize];
        neighborPayload.AsSpan(0, 4096).Fill(0x33);
        diffMs.Position = neighborBlockPos;
        diffMs.Write(neighborPayload, 0, neighborPayload.Length);

        var dirtyHole = new byte[blockSize];
        dirtyHole.AsSpan().Fill(0xCD);
        diffMs.Position = holePos;
        diffMs.Write(dirtyHole, 0, dirtyHole.Length);

        WriteRawBatEntry(diffMs, batOffset, 2048, ((ulong)(sbPos / Sizes.OneMiB) << 20) | 6UL);
        WriteRawBatEntry(diffMs, batOffset, 1, ((ulong)(neighborBlockPos / Sizes.OneMiB) << 20) | 7UL);

        using (var parentFile = new DiskImageFile(parentMs, Ownership.None))
        using (var diffFile = new DiskImageFile(diffMs, Ownership.None))
        using (var disk = new Disk([diffFile, parentFile], Ownership.None))
        {
            var patch = new byte[4096];
            patch.AsSpan().Fill(0x77);

            disk.Content.Position = 0;
            disk.Content.Write(patch, 0, patch.Length);

            disk.Content.Position = 6L * blockSize;
            await disk.Content.WriteAsync(patch.AsMemory(), CancellationToken.None);
            disk.Content.Flush();
        }

        Assert.Equal(7UL, ReadRawBatEntry(diffMs, batOffset, 0) & 7UL);
        Assert.Equal(7UL, ReadRawBatEntry(diffMs, batOffset, 1) & 7UL);
        Assert.Equal(7UL, ReadRawBatEntry(diffMs, batOffset, 6) & 7UL);

        foreach (var b in new[] { 0, 6 })
        {
            diffMs.Position = sbPos + b * 512L;
            var sbSlice = diffMs.ReadExactly(512);
            Assert.Equal(0xFF, sbSlice[0]);
            AssertAllBytesEqual(sbSlice.AsSpan(1), 0x00);
        }

        // Neighboring Block 1's bitmap slice and payload must remain completely intact.
        diffMs.Position = sbPos + 512L;
        var neighborSbSlice = diffMs.ReadExactly(512);
        Assert.Equal(0xFF, neighborSbSlice[0]);
        AssertAllBytesEqual(neighborSbSlice.AsSpan(1), 0x00);

        using (var parentFile = new DiskImageFile(parentMs, Ownership.None))
        using (var diffFile = new DiskImageFile(diffMs, Ownership.None))
        using (var disk = new Disk([diffFile, parentFile], Ownership.None))
        {
            VerifyBlockRangePattern(disk.Content, 0, blockSize, 0, 4096, 0x77, 0x5A);
            VerifyBlockRangePattern(disk.Content, 1, blockSize, 0, 4096, 0x33, 0x5A);
            VerifyBlockRangePattern(disk.Content, 6, blockSize, 0, 4096, 0x77, 0x5A);
        }
    }

    [Fact]
    public void FullBlockWriteToNotPresentBlockTransitionsDirectlyToFullyPresentAndPersistsPayload()
    {
        const int blockSize = (int)(2 * Sizes.OneMiB);
        using var parentMs = CreateFilledDynamicParent(0x5A);
        using var diffMs = CreateDifferencingStream(parentMs);

        var batOffset = GetBatOffset(diffMs);

        using (var parentFile = new DiskImageFile(parentMs, Ownership.None))
        using (var diffFile = new DiskImageFile(diffMs, Ownership.None))
        using (var disk = new Disk([diffFile, parentFile], Ownership.None))
        {
            var full = new byte[blockSize];
            full.AsSpan().Fill(0x88);
            disk.Content.Position = 0;
            disk.Content.Write(full, 0, full.Length);
            disk.Content.Flush();
        }

        Assert.Equal(6UL, ReadRawBatEntry(diffMs, batOffset, 0) & 7UL);
        Assert.Equal(0UL, ReadRawBatEntry(diffMs, batOffset, 2048));

        // Verify actual logical payload after independent reopen.
        using (var parentFile = new DiskImageFile(parentMs, Ownership.None))
        using (var diffFile = new DiskImageFile(diffMs, Ownership.None))
        using (var disk = new Disk([diffFile, parentFile], Ownership.None))
        {
            disk.Content.Position = 0;
            AssertAllBytesEqual(disk.Content.ReadExactly(blockSize), 0x88);
            disk.Content.Position = blockSize;
            AssertAllBytesEqual(disk.Content.ReadExactly(4096), 0x5A);
        }
    }

    [Fact]
    public async Task FullBlockWriteToPartiallyPresentBlockPromotesToFullyPresentAndPersistsPayloadAsync()
    {
        const int blockSize = (int)(2 * Sizes.OneMiB);
        using var parentMs = CreateFilledDynamicParent(0x5A);
        using var diffMs = CreateDifferencingStream(parentMs);

        var batOffset = GetBatOffset(diffMs);

        using (var parentFile = new DiskImageFile(parentMs, Ownership.None))
        using (var diffFile = new DiskImageFile(diffMs, Ownership.None))
        using (var disk = new Disk([diffFile, parentFile], Ownership.None))
        {
            var patch = new byte[4096];
            patch.AsSpan().Fill(0x11);
            disk.Content.Position = 0;
            disk.Content.Write(patch, 0, patch.Length);
            disk.Content.Position = blockSize;
            disk.Content.Write(patch, 0, patch.Length);

            Assert.Equal(7UL, ReadRawBatEntry(diffMs, batOffset, 0) & 7UL);
            Assert.Equal(7UL, ReadRawBatEntry(diffMs, batOffset, 1) & 7UL);

            var full = new byte[blockSize];
            full.AsSpan().Fill(0x99);
            disk.Content.Position = 0;
            disk.Content.Write(full, 0, full.Length);

            disk.Content.Position = blockSize;
            await disk.Content.WriteAsync(full.AsMemory(), CancellationToken.None);
            disk.Content.Flush();
        }

        Assert.Equal(6UL, ReadRawBatEntry(diffMs, batOffset, 0) & 7UL);
        Assert.Equal(6UL, ReadRawBatEntry(diffMs, batOffset, 1) & 7UL);

        using (var parentFile = new DiskImageFile(parentMs, Ownership.None))
        using (var diffFile = new DiskImageFile(diffMs, Ownership.None))
        using (var disk = new Disk([diffFile, parentFile], Ownership.None))
        {
            disk.Content.Position = 0;
            AssertAllBytesEqual(disk.Content.ReadExactly(blockSize), 0x99);
            AssertAllBytesEqual(disk.Content.ReadExactly(blockSize), 0x99);
        }
    }

    [Fact]
    public void DynamicDiskPartialWriteToDirtyInternalHoleZeroesUnwrittenSectors()
    {
        const int blockSize = (int)(2 * Sizes.OneMiB);
        using var dynMs = new MemoryStream();
        using (var _ = Disk.InitializeDynamic(dynMs, Ownership.None, 32 * Sizes.OneMiB))
        {
        }

        var holePos = MathUtilities.RoundUp(dynMs.Length, Sizes.OneMiB);
        dynMs.SetLength(holePos + blockSize);
        var dirty = new byte[blockSize];
        dirty.AsSpan().Fill(0xCD);
        dynMs.Position = holePos;
        dynMs.Write(dirty, 0, dirty.Length);

        using (var disk = new Disk(dynMs, Ownership.None))
        {
            var patch = new byte[4096];
            patch.AsSpan().Fill(0x66);
            disk.Content.Position = 0;
            disk.Content.Write(patch, 0, patch.Length);
            disk.Content.Flush();
        }

        var batOffset = GetBatOffset(dynMs);
        var raw0 = ReadRawBatEntry(dynMs, batOffset, 0);
        Assert.Equal(6UL, raw0 & 7UL);
        Assert.Equal((ulong)(holePos / Sizes.OneMiB), raw0 >> 20);

        using (var disk = new Disk(dynMs, Ownership.None))
        {
            VerifyBlockRangePattern(disk.Content, 0, blockSize, 0, 4096, 0x66, 0x00);
        }
    }

    [Fact]
    public void FailedPayloadWriteDuringFullBlockAllocationDoesNotPublishBatOrExposeDirtyHole()
    {
        const int blockSize = (int)(2 * Sizes.OneMiB);
        using var parentMs = CreateFilledDynamicParent(0x5A);
        using var diffSeed = CreateDifferencingStream(parentMs);

        var batOffset = GetBatOffset(diffSeed);
        var holePos = MathUtilities.RoundUp(diffSeed.Length, Sizes.OneMiB);
        diffSeed.SetLength(holePos + blockSize);
        var dirty = new byte[blockSize];
        dirty.AsSpan().Fill(0xCD);
        diffSeed.Position = holePos;
        diffSeed.Write(dirty, 0, dirty.Length);

        using var faultyDiff = new FaultInjectingSparseStream(diffSeed.ToArray());

        using (var parentFile = new DiskImageFile(parentMs, Ownership.None))
        using (var diffFile = new DiskImageFile(faultyDiff, Ownership.None))
        using (var disk = new Disk([diffFile, parentFile], Ownership.None))
        {
            // Inject I/O failure when writing the payload to the dirty hole.
            faultyDiff.FailWritePredicate = (pos, _) => pos >= holePos && pos < holePos + blockSize;

            var full = new byte[blockSize];
            full.AsSpan().Fill(0xE1);
            disk.Content.Position = 0;
            Assert.Throws<IOException>(() => disk.Content.Write(full, 0, full.Length));

            // BAT must still be NotPresent (0); reading Block 0 must still return original parent 0x5A.
            Assert.Equal(0UL, ReadRawBatEntry(faultyDiff, batOffset, 0) & 7UL);
            disk.Content.Position = 0;
            AssertAllBytesEqual(disk.Content.ReadExactly(blockSize), 0x5A);

            // Independent reopen before retry must also see unmodified inherited parent data.
            using (var reopenMs = new MemoryStream(faultyDiff.ToArray(), writable: false))
            using (var reopenParent = new DiskImageFile(parentMs, Ownership.None))
            using (var reopenDiff = new DiskImageFile(reopenMs, Ownership.None))
            using (var reopenDisk = new Disk([reopenDiff, reopenParent], Ownership.None))
            {
                reopenDisk.Content.Position = 0;
                AssertAllBytesEqual(reopenDisk.Content.ReadExactly(blockSize), 0x5A);
            }

            // Clear fault and retry on the same open Disk; retry must succeed and reuse the released hole.
            faultyDiff.FailWritePredicate = null;
            disk.Content.Position = 0;
            disk.Content.Write(full, 0, full.Length);
            disk.Content.Flush();
        }

        var committed = ReadRawBatEntry(faultyDiff, batOffset, 0);
        Assert.Equal(6UL, committed & 7UL);
        Assert.Equal((ulong)(holePos / Sizes.OneMiB), committed >> 20);

        using (var reopenMs = new MemoryStream(faultyDiff.ToArray(), writable: false))
        using (var parentFile = new DiskImageFile(parentMs, Ownership.None))
        using (var diffFile = new DiskImageFile(reopenMs, Ownership.None))
        using (var disk = new Disk([diffFile, parentFile], Ownership.None))
        {
            disk.Content.Position = 0;
            AssertAllBytesEqual(disk.Content.ReadExactly(blockSize), 0xE1);
        }
    }

    [Fact]
    public async Task FailedBatAndBitmapWritesInvalidateCachedStateSoSameInstanceRetrySucceedsAsync()
    {
        const int blockSize = (int)(2 * Sizes.OneMiB);
        using var parentMs = CreateFilledDynamicParent(0x5A);
        using var diffSeed = CreateDifferencingStream(parentMs);
        var batOffset = GetBatOffset(diffSeed);

        using var faultyDiff = new FaultInjectingSparseStream(diffSeed.ToArray());

        using (var parentFile = new DiskImageFile(parentMs, Ownership.None))
        using (var diffFile = new DiskImageFile(faultyDiff, Ownership.None))
        using (var disk = new Disk([diffFile, parentFile], Ownership.None))
        {
            // Step 1: Establish Block 0 as PartiallyPresent (7) with first 4 KiB written.
            var firstPatch = new byte[4096];
            firstPatch.AsSpan().Fill(0x21);
            disk.Content.Position = 0;
            disk.Content.Write(firstPatch, 0, firstPatch.Length);

            var sbBatEntry = ReadRawBatEntry(faultyDiff, batOffset, 2048);
            var sbPos = (long)((sbBatEntry >> 20) & 0xFFFFFFFFFFFUL) * Sizes.OneMiB;
            Assert.Equal(7UL, ReadRawBatEntry(faultyDiff, batOffset, 0) & 7UL);

            // Step 2: Fail Sector Bitmap write on a 7 -> 7 partial write to offset +4096.
            faultyDiff.FailWritePredicate = (pos, _) => pos >= sbPos && pos < sbPos + Sizes.OneMiB;
            var secondPatch = new byte[4096];
            secondPatch.AsSpan().Fill(0x22);
            disk.Content.Position = 4096;
            Assert.Throws<IOException>(() => disk.Content.Write(secondPatch, 0, secondPatch.Length));

            // Clear bitmap fault and retry on the SAME open Disk: must NOT skip writing the bitmap!
            faultyDiff.FailWritePredicate = null;
            disk.Content.Position = 4096;
            disk.Content.Write(secondPatch, 0, secondPatch.Length);

            using (var reopenMs = new MemoryStream(faultyDiff.ToArray(), writable: false))
            using (var rp = new DiskImageFile(parentMs, Ownership.None))
            using (var rd = new DiskImageFile(reopenMs, Ownership.None))
            using (var rdisk = new Disk([rd, rp], Ownership.None))
            {
                rdisk.Content.Position = 0;
                AssertAllBytesEqual(rdisk.Content.ReadExactly(4096), 0x21);
                AssertAllBytesEqual(rdisk.Content.ReadExactly(4096), 0x22);
                AssertAllBytesEqual(rdisk.Content.ReadExactly(4096), 0x5A);
            }

            // Step 3: Fail BAT write during 7 -> 6 full-block promotion (async path).
            faultyDiff.FailWritePredicate = (pos, _) => pos >= batOffset && pos < batOffset + Sizes.OneMiB;
            var full = new byte[blockSize];
            full.AsSpan().Fill(0x93);
            disk.Content.Position = 0;
            await Assert.ThrowsAsync<IOException>(async () =>
                await disk.Content.WriteAsync(full.AsMemory(), CancellationToken.None));

            // On-disk BAT must still be 7.
            Assert.Equal(7UL, ReadRawBatEntry(faultyDiff, batOffset, 0) & 7UL);

            // Clear BAT fault and retry on the SAME open Disk: reloaded chunk must still see 7 and promote to 6!
            faultyDiff.FailWritePredicate = null;
            disk.Content.Position = 0;
            await disk.Content.WriteAsync(full.AsMemory(), CancellationToken.None);
            disk.Content.Flush();
        }

        Assert.Equal(6UL, ReadRawBatEntry(faultyDiff, batOffset, 0) & 7UL);

        using (var reopenMs = new MemoryStream(faultyDiff.ToArray(), writable: false))
        using (var parentFile = new DiskImageFile(parentMs, Ownership.None))
        using (var diffFile = new DiskImageFile(reopenMs, Ownership.None))
        using (var disk = new Disk([diffFile, parentFile], Ownership.None))
        {
            disk.Content.Position = 0;
            AssertAllBytesEqual(disk.Content.ReadExactly(blockSize), 0x93);
        }
    }

    [Fact]
    public async Task AsyncCancellationBeforeAndAfterPayloadWritePreservesConsistentMetadataAndSupportsRetryAsync()
    {
        const int blockSize = (int)(2 * Sizes.OneMiB);
        using var parentMs = CreateFilledDynamicParent(0x5A);
        using var diffSeed = CreateDifferencingStream(parentMs);
        var batOffset = GetBatOffset(diffSeed);

        using var faultyDiff = new FaultInjectingSparseStream(diffSeed.ToArray());

        using (var parentFile = new DiskImageFile(parentMs, Ownership.None))
        using (var diffFile = new DiskImageFile(faultyDiff, Ownership.None))
        using (var disk = new Disk([diffFile, parentFile], Ownership.None))
        {
            // 1. Pre-cancelled token: throws before any write or allocation.
            using (var preCancelled = new CancellationTokenSource())
            {
                preCancelled.Cancel();
                var patch = new byte[4096];
                patch.AsSpan().Fill(0x71);
                disk.Content.Position = 0;
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                    await disk.Content.WriteAsync(patch.AsMemory(), preCancelled.Token));
                Assert.Equal(0L, disk.Content.Position);
                Assert.Equal(0UL, ReadRawBatEntry(faultyDiff, batOffset, 0));
            }

            // 2. Cancellation arriving right after payload WriteAsync finishes but before BAT publication.
            using (var lateCancel = new CancellationTokenSource())
            {
                var full = new byte[blockSize];
                full.AsSpan().Fill(0x72);
                faultyDiff.OnAsyncWriteComplete = (pos, len) =>
                {
                    if (len == blockSize)
                    {
                        lateCancel.Cancel();
                    }
                };

                disk.Content.Position = 0;
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                    await disk.Content.WriteAsync(full.AsMemory(), lateCancel.Token));

                faultyDiff.OnAsyncWriteComplete = null;

                // BAT was NOT published: Block 0 still inherits parent 0x5A cleanly.
                Assert.Equal(0UL, ReadRawBatEntry(faultyDiff, batOffset, 0) & 7UL);
                disk.Content.Position = 0;
                AssertAllBytesEqual(disk.Content.ReadExactly(blockSize), 0x5A);

                // Retry without cancellation succeeds and publishes State 6.
                disk.Content.Position = 0;
                await disk.Content.WriteAsync(full.AsMemory(), CancellationToken.None);
            }
        }

        Assert.Equal(6UL, ReadRawBatEntry(faultyDiff, batOffset, 0) & 7UL);
        using (var reopenMs = new MemoryStream(faultyDiff.ToArray(), writable: false))
        using (var parentFile = new DiskImageFile(parentMs, Ownership.None))
        using (var diffFile = new DiskImageFile(reopenMs, Ownership.None))
        using (var disk = new Disk([diffFile, parentFile], Ownership.None))
        {
            disk.Content.Position = 0;
            AssertAllBytesEqual(disk.Content.ReadExactly(blockSize), 0x72);
        }
    }

    [Fact]
    public async Task WritesCrossingPayloadBlockBoundariesAndUnalignedAligningStreamWritesWorkSyncAndAsync()
    {
        const int blockSize = (int)(2 * Sizes.OneMiB);
        using var parentMs = CreateFilledDynamicParent(0x5A);
        using var diffMs = CreateDifferencingStream(parentMs);
        var batOffset = GetBatOffset(diffMs);

        // Write 2 MiB + 8 KiB starting at blockSize - 4096:
        //   - Block 0 tail 4 KiB (partial -> State 7)
        //   - Block 1 entire 2 MiB (full block -> State 6)
        //   - Block 2 head 4 KiB (partial -> State 7)
        var crossBuf = new byte[blockSize + 8192];
        crossBuf.AsSpan().Fill(0xC3);

        // Async cross-block write spanning Blocks 4 (partial), 5 (full), 6 (partial).
        var asyncCrossBuf = new byte[blockSize + 8192];
        asyncCrossBuf.AsSpan().Fill(0xC4);

        using (var parentFile = new DiskImageFile(parentMs, Ownership.None))
        using (var diffFile = new DiskImageFile(diffMs, Ownership.None))
        using (var disk = new Disk([diffFile, parentFile], Ownership.None))
        {
            disk.Content.Position = blockSize - 4096;
            disk.Content.Write(crossBuf, 0, crossBuf.Length);

            disk.Content.Position = 5L * blockSize - 4096;
            await disk.Content.WriteAsync(asyncCrossBuf.AsMemory(), CancellationToken.None);

            // Unaligned write through AligningStream (100 bytes at offset 77 inside Block 3).
            var unaligned = new byte[100];
            unaligned.AsSpan().Fill(0xE9);
            disk.Content.Position = 3L * blockSize + 77;
            disk.Content.Write(unaligned, 0, unaligned.Length);

            disk.Content.Flush();
        }

        Assert.Equal(7UL, ReadRawBatEntry(diffMs, batOffset, 0) & 7UL);
        Assert.Equal(6UL, ReadRawBatEntry(diffMs, batOffset, 1) & 7UL);
        Assert.Equal(7UL, ReadRawBatEntry(diffMs, batOffset, 2) & 7UL);
        Assert.Equal(7UL, ReadRawBatEntry(diffMs, batOffset, 3) & 7UL);
        Assert.Equal(7UL, ReadRawBatEntry(diffMs, batOffset, 4) & 7UL);
        Assert.Equal(6UL, ReadRawBatEntry(diffMs, batOffset, 5) & 7UL);
        Assert.Equal(7UL, ReadRawBatEntry(diffMs, batOffset, 6) & 7UL);

        using (var parentFile = new DiskImageFile(parentMs, Ownership.None))
        using (var diffFile = new DiskImageFile(diffMs, Ownership.None))
        using (var disk = new Disk([diffFile, parentFile], Ownership.None))
        {
            VerifyBlockRangePattern(disk.Content, 0, blockSize, blockSize - 4096, blockSize, 0xC3, 0x5A);
            disk.Content.Position = blockSize;
            AssertAllBytesEqual(disk.Content.ReadExactly(blockSize), 0xC3);
            VerifyBlockRangePattern(disk.Content, 2, blockSize, 0, 4096, 0xC3, 0x5A);

            VerifyBlockRangePattern(disk.Content, 4, blockSize, blockSize - 4096, blockSize, 0xC4, 0x5A);
            disk.Content.Position = 5L * blockSize;
            AssertAllBytesEqual(disk.Content.ReadExactly(blockSize), 0xC4);
            VerifyBlockRangePattern(disk.Content, 6, blockSize, 0, 4096, 0xC4, 0x5A);

            disk.Content.Position = 3L * blockSize;
            var sector0 = disk.Content.ReadExactly(512);
            AssertAllBytesEqual(sector0.AsSpan(0, 77), 0x5A);
            AssertAllBytesEqual(sector0.AsSpan(77, 100), 0xE9);
            AssertAllBytesEqual(sector0.AsSpan(177), 0x5A);
        }
    }

    [Fact]
    public async Task DifferencingAndDynamicWritesWith4096ByteLogicalSectorsAsync()
    {
        const int blockSize = (int)(2 * Sizes.OneMiB);
        var geometry4k = Geometry.FromCapacity(32 * Sizes.OneMiB, 4096);

        using var parentMs = new MemoryStream();
        using (var parentDisk = Disk.InitializeDynamic(parentMs, Ownership.None, 32 * Sizes.OneMiB, geometry4k))
        {
            var fill = new byte[blockSize];
            fill.AsSpan().Fill(0x5A);
            for (long off = 0; off < 32 * Sizes.OneMiB; off += blockSize)
            {
                parentDisk.Content.Position = off;
                parentDisk.Content.Write(fill, 0, fill.Length);
            }

            parentDisk.Content.Flush();
        }

        using var diffMs = CreateDifferencingStream(parentMs);
        var batOffset = GetBatOffset(diffMs);

        // Set Block 2 to State 2 (Zero) to test 2 -> 6 on 4Kn.
        WriteRawBatEntry(diffMs, batOffset, 2, 2UL);

        using (var parentFile = new DiskImageFile(parentMs, Ownership.None))
        using (var diffFile = new DiskImageFile(diffMs, Ownership.None))
        using (var disk = new Disk([diffFile, parentFile], Ownership.None))
        {
            Assert.Equal(4096, diffFile.LogicalSectorSize);

            // Partial 4 KiB write to Block 0 -> State 7 (64-byte SB slice for 2 MiB / 4 KiB = 512 sectors).
            var sector4k = new byte[4096];
            sector4k.AsSpan().Fill(0x41);
            disk.Content.Position = 4096; // logical sector 1
            await disk.Content.WriteAsync(sector4k.AsMemory(), CancellationToken.None);

            // Unaligned 512-byte write inside logical sector 2 via AligningStream.
            var subSector = new byte[512];
            subSector.AsSpan().Fill(0x42);
            disk.Content.Position = 8192 + 512;
            disk.Content.Write(subSector, 0, subSector.Length);

            // Partial 4 KiB write to State 2 Block 2 -> State 6 (unwritten must be 0x00, not 0x5A).
            disk.Content.Position = 2L * blockSize;
            disk.Content.Write(sector4k, 0, sector4k.Length);

            // Full-block write to Block 1 -> State 6.
            var full = new byte[blockSize];
            full.AsSpan().Fill(0x43);
            disk.Content.Position = blockSize;
            disk.Content.Write(full, 0, full.Length);

            disk.Content.Flush();
        }

        Assert.Equal(7UL, ReadRawBatEntry(diffMs, batOffset, 0) & 7UL);
        Assert.Equal(6UL, ReadRawBatEntry(diffMs, batOffset, 1) & 7UL);
        Assert.Equal(6UL, ReadRawBatEntry(diffMs, batOffset, 2) & 7UL);

        using (var parentFile = new DiskImageFile(parentMs, Ownership.None))
        using (var diffFile = new DiskImageFile(diffMs, Ownership.None))
        using (var disk = new Disk([diffFile, parentFile], Ownership.None))
        {
            disk.Content.Position = 0;
            AssertAllBytesEqual(disk.Content.ReadExactly(4096), 0x5A);
            AssertAllBytesEqual(disk.Content.ReadExactly(4096), 0x41);

            var sec2 = disk.Content.ReadExactly(4096);
            AssertAllBytesEqual(sec2.AsSpan(0, 512), 0x5A);
            AssertAllBytesEqual(sec2.AsSpan(512, 512), 0x42);
            AssertAllBytesEqual(sec2.AsSpan(1024), 0x5A);

            disk.Content.Position = blockSize;
            AssertAllBytesEqual(disk.Content.ReadExactly(blockSize), 0x43);

            VerifyBlockRangePattern(disk.Content, 2, blockSize, 0, 4096, 0x41, 0x00);
        }
    }

    [Fact]
    public async Task BackingStreamWithoutImplicitZeroExtensionStillProducesZeroedBlocksAndBitmapsAsync()
    {
        const int blockSize = (int)(2 * Sizes.OneMiB);

        // 1. Dynamic disk on a stream whose SetLength fills extended space with 0xEE garbage during runtime allocation.
        using (var nonZeroDyn = new NonZeroExtendingStream(0xEE))
        {
            using (var _ = Disk.InitializeDynamic(nonZeroDyn, Ownership.None, 8 * Sizes.OneMiB))
            {
            }

            nonZeroDyn.FillOnExtend = true;
            using (var disk = new Disk(nonZeroDyn, Ownership.None))
            {
                var patch = new byte[4096];
                patch.AsSpan().Fill(0x51);
                disk.Content.Position = 0;
                disk.Content.Write(patch, 0, patch.Length);
                disk.Content.Flush();
            }

            using (var disk = new Disk(nonZeroDyn, Ownership.None))
            {
                VerifyBlockRangePattern(disk.Content, 0, blockSize, 0, 4096, 0x51, 0x00);
            }
        }

        // 2. Differencing disk allocating a brand-new 1 MiB Sector Bitmap on a non-zero-extending stream.
        using (var parentMs = CreateFilledDynamicParent(0x5A, 8 * Sizes.OneMiB))
        using (var nonZeroDiff = new NonZeroExtendingStream(0xEE))
        {
            using (var parentFile = new DiskImageFile(parentMs, Ownership.None))
            using (var _ = DiskImageFile.InitializeDifferencing(nonZeroDiff, Ownership.None, parentFile, @"C:\TEMP\Base.vhdx", @".\Base.vhdx", DateTime.UtcNow))
            {
            }

            nonZeroDiff.FillOnExtend = true;
            using (var parentFile = new DiskImageFile(parentMs, Ownership.None))
            using (var diffFile = new DiskImageFile(nonZeroDiff, Ownership.None))
            using (var disk = new Disk([diffFile, parentFile], Ownership.None))
            {
                var patch = new byte[4096];
                patch.AsSpan().Fill(0x52);
                disk.Content.Position = 0;
                await disk.Content.WriteAsync(patch.AsMemory(), CancellationToken.None);
                disk.Content.Flush();
            }

            using (var parentFile = new DiskImageFile(parentMs, Ownership.None))
            using (var diffFile = new DiskImageFile(nonZeroDiff, Ownership.None))
            using (var disk = new Disk([diffFile, parentFile], Ownership.None))
            {
                VerifyBlockRangePattern(disk.Content, 0, blockSize, 0, 4096, 0x52, 0x5A);
            }
        }

        // 3. Fixed disk on a pre-populated dirty custom stream: must explicitly zero payload blocks.
        using (var nonZeroFixed = new NonZeroExtendingStream(0xEE) { FillOnExtend = false })
        {
            var dirtyPayload = new byte[8 * Sizes.OneMiB];
            dirtyPayload.AsSpan().Fill(0xEE);
            nonZeroFixed.Write(dirtyPayload, 0, dirtyPayload.Length);
            nonZeroFixed.Position = 0;

            using (var disk = Disk.InitializeFixed(nonZeroFixed, Ownership.None, 8 * Sizes.OneMiB))
            {
                disk.Content.Position = 0;
                AssertAllBytesEqual(disk.Content.ReadExactly(4096), 0x00);
                disk.Content.Position = 4 * Sizes.OneMiB;
                AssertAllBytesEqual(disk.Content.ReadExactly(4096), 0x00);
            }
        }
    }

    [Fact]
    public async Task FixedDiskInitializationPreservesSparseBackingEfficiencyAndZeroesDirtyStreamsAsync()
    {
        const long capacity = 64 * Sizes.OneMiB;

        // 1. Sync InitializeFixed on SparseMemoryStream: must NOT materialize full 64 MiB of zeroes.
        using (var sparse = new SparseMemoryStream())
        {
            using (var disk = Disk.InitializeFixed(sparse, Ownership.None, capacity))
            {
                var storedBytes = sparse.Extents.Sum(e => e.Length);
                Assert.True(storedBytes < 4 * Sizes.OneMiB, $"Expected sparse fixed init < 4 MiB stored, got {storedBytes}");

                disk.Content.Position = 0;
                AssertAllBytesEqual(disk.Content.ReadExactly(4096), 0x00);
                disk.Content.Position = capacity - 4096;
                AssertAllBytesEqual(disk.Content.ReadExactly(4096), 0x00);
            }
        }

        // 2. Async InitializeFixedAsync on SparseMemoryStream: same sparse efficiency guarantee.
        using (var sparseAsync = new SparseMemoryStream())
        {
            using (var disk = await Disk.InitializeFixedAsync(sparseAsync, Ownership.None, capacity, null, CancellationToken.None))
            {
                var storedBytes = sparseAsync.Extents.Sum(e => e.Length);
                Assert.True(storedBytes < 4 * Sizes.OneMiB, $"Expected sparse async fixed init < 4 MiB stored, got {storedBytes}");

                disk.Content.Position = 0;
                AssertAllBytesEqual(disk.Content.ReadExactly(4096), 0x00);
            }
        }

        // 3. Pre-populated dirty SparseMemoryStream: old dirty bytes in [1 MiB .. capacity) must be cleared sparsely.
        using (var dirtySparse = new SparseMemoryStream())
        {
            var garbage = new byte[4096];
            garbage.AsSpan().Fill(0xCC);
            dirtySparse.Position = 2 * Sizes.OneMiB;
            dirtySparse.Write(garbage, 0, garbage.Length);

            using (var disk = Disk.InitializeFixed(dirtySparse, Ownership.None, 8 * Sizes.OneMiB))
            {
                var storedBytes = dirtySparse.Extents.Sum(e => e.Length);
                Assert.True(storedBytes < 4 * Sizes.OneMiB, $"Expected sparse dirty fixed init < 4 MiB stored, got {storedBytes}");

                disk.Content.Position = 0;
                AssertAllBytesEqual(disk.Content.ReadExactly(8 * (int)Sizes.OneMiB), 0x00);
            }
        }
    }

    [Fact]
    public void InvalidReservedBatStatesAndInvalidRetainedOffsetsAreRejected()
    {
        const int blockSize = (int)(2 * Sizes.OneMiB);
        using var parentMs = CreateFilledDynamicParent(0x5A);
        using var diffTemplate = CreateDifferencingStream(parentMs);
        var batOffset = GetBatOffset(diffTemplate);
        var templateBytes = diffTemplate.ToArray();

        // 1. Reserved BAT states 4 and 5 must be rejected on both Read and Write.
        foreach (var badState in new[] { 4UL, 5UL })
        {
            using var ms = new MemoryStream();
            ms.Write(templateBytes, 0, templateBytes.Length);
            WriteRawBatEntry(ms, batOffset, 0, badState);

            using var parentFile = new DiskImageFile(parentMs, Ownership.None);
            using var diffFile = new DiskImageFile(ms, Ownership.None);
            using var disk = new Disk([diffFile, parentFile], Ownership.None);

            Assert.Throws<IOException>(() =>
            {
                disk.Content.Position = 0;
                _ = disk.Content.ReadExactly(512);
            });

            Assert.Throws<IOException>(() =>
            {
                disk.Content.Position = 0;
                disk.Content.Write(new byte[512], 0, 512);
            });
        }

        // 2. Soft-anchored State 3 pointing at Metadata/Log region (offset = 1 MiB = Log region!) must be rejected
        //    BEFORE clearing or overwriting the log/metadata structure.
        using (var ms = new MemoryStream())
        {
            ms.Write(templateBytes, 0, templateBytes.Length);
            WriteRawBatEntry(ms, batOffset, 0, (1UL << 20) | 3UL);

            using var parentFile = new DiskImageFile(parentMs, Ownership.None);
            using var diffFile = new DiskImageFile(ms, Ownership.None);
            using var disk = new Disk([diffFile, parentFile], Ownership.None);

            Assert.Throws<IOException>(() =>
            {
                disk.Content.Position = 0;
                disk.Content.Write(new byte[4096], 0, 4096);
            });
        }

        // 3. Soft-anchored State 1 with FileOffsetMB pointing beyond EOF must be rejected.
        using (var ms = new MemoryStream())
        {
            ms.Write(templateBytes, 0, templateBytes.Length);
            WriteRawBatEntry(ms, batOffset, 0, (128UL << 20) | 1UL);

            using var parentFile = new DiskImageFile(parentMs, Ownership.None);
            using var diffFile = new DiskImageFile(ms, Ownership.None);
            using var disk = new Disk([diffFile, parentFile], Ownership.None);

            Assert.Throws<IOException>(() =>
            {
                disk.Content.Position = 0;
                disk.Content.Write(new byte[4096], 0, 4096);
            });
        }

        // 4. Non-zero FileOffsetMB on State 2 (Zero) must be rejected per MS-VHDX 2.5.1.
        using (var ms = new MemoryStream())
        {
            ms.Write(templateBytes, 0, templateBytes.Length);
            var extraPos = MathUtilities.RoundUp(ms.Length, Sizes.OneMiB);
            ms.SetLength(extraPos + blockSize);
            WriteRawBatEntry(ms, batOffset, 0, ((ulong)(extraPos / Sizes.OneMiB) << 20) | 2UL);

            using var parentFile = new DiskImageFile(parentMs, Ownership.None);
            using var diffFile = new DiskImageFile(ms, Ownership.None);
            using var disk = new Disk([diffFile, parentFile], Ownership.None);

            Assert.Throws<IOException>(() =>
            {
                disk.Content.Position = 0;
                disk.Content.Write(new byte[4096], 0, 4096);
            });
        }
    }

    private static MemoryStream CreateFilledDynamicParent(byte fillByte, long capacity = 32 * Sizes.OneMiB)
    {
        var ms = new MemoryStream();
        using (var disk = Disk.InitializeDynamic(ms, Ownership.None, capacity))
        {
            var block = new byte[2 * Sizes.OneMiB];
            block.AsSpan().Fill(fillByte);
            for (long off = 0; off < capacity; off += block.Length)
            {
                disk.Content.Position = off;
                disk.Content.Write(block, 0, block.Length);
            }

            disk.Content.Flush();
        }

        return ms;
    }

    private static MemoryStream CreateDifferencingStream(MemoryStream parentStream)
    {
        var diffStream = new MemoryStream();
        using var parentFile = new DiskImageFile(parentStream, Ownership.None);
        using var _ = DiskImageFile.InitializeDifferencing(diffStream, Ownership.None, parentFile, @"C:\TEMP\Base.vhdx", @".\Base.vhdx", DateTime.UtcNow);
        return diffStream;
    }

    private static long GetBatOffset(Stream vhdxStream)
    {
        using var file = new DiskImageFile(vhdxStream, Ownership.None);
        foreach (var region in file.Information.RegionTable)
        {
            if (region.Guid == BatRegionGuid)
            {
                return region.FileOffset;
            }
        }

        throw new InvalidOperationException("BAT region not found");
    }

    private static ulong ReadRawBatEntry(Stream vhdxStream, long batOffset, int entryIndex)
    {
        vhdxStream.Position = batOffset + entryIndex * 8L;
        var buf = vhdxStream.ReadExactly(8);
        return EndianUtilities.ToUInt64LittleEndian(buf, 0);
    }

    private static void WriteRawBatEntry(Stream vhdxStream, long batOffset, int entryIndex, ulong rawValue)
    {
        var buf = new byte[8];
        EndianUtilities.WriteBytesLittleEndian(rawValue, buf, 0);
        vhdxStream.Position = batOffset + entryIndex * 8L;
        vhdxStream.Write(buf, 0, buf.Length);
    }

    private static void AssertAllBytesEqual(ReadOnlySpan<byte> actual, byte expected)
    {
        for (var i = 0; i < actual.Length; i++)
        {
            if (actual[i] != expected)
            {
                Assert.Equal(expected, actual[i]);
            }
        }
    }

    private static void VerifyBlockRangePattern(Stream content, int blockIndex, int blockSize, int writtenStart, int writtenEnd, byte writtenByte, byte otherByte)
    {
        content.Position = (long)blockIndex * blockSize;
        var readBuf = content.ReadExactly(blockSize);
        if (writtenStart > 0)
        {
            AssertAllBytesEqual(readBuf.AsSpan(0, writtenStart), otherByte);
        }

        AssertAllBytesEqual(readBuf.AsSpan(writtenStart, writtenEnd - writtenStart), writtenByte);

        if (writtenEnd < blockSize)
        {
            AssertAllBytesEqual(readBuf.AsSpan(writtenEnd, blockSize - writtenEnd), otherByte);
        }
    }

    private sealed class FaultInjectingSparseStream : SparseStream
    {
        private readonly MemoryStream _inner;

        public FaultInjectingSparseStream(byte[] initialBytes)
        {
            _inner = new MemoryStream();
            _inner.Write(initialBytes, 0, initialBytes.Length);
            _inner.Position = 0;
        }

        public Func<long, int, bool>? FailWritePredicate { get; set; }
        public Action<long, int>? OnAsyncWriteComplete { get; set; }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => true;
        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override IEnumerable<StreamExtent> Extents => [new StreamExtent(0, _inner.Length)];

        public byte[] ToArray() => _inner.ToArray();

        public override void Flush() => _inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer)
        {
            var tmp = new byte[buffer.Length];
            var n = _inner.Read(tmp, 0, tmp.Length);
            tmp.AsSpan(0, n).CopyTo(buffer);
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

        public override void SetLength(long value) => _inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (FailWritePredicate != null && FailWritePredicate(_inner.Position, count))
            {
                throw new IOException($"Injected write failure at offset {_inner.Position}, count {count}");
            }

            _inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (FailWritePredicate != null && FailWritePredicate(_inner.Position, buffer.Length))
            {
                throw new IOException($"Injected write failure at offset {_inner.Position}, count {buffer.Length}");
            }

            var tmp = buffer.ToArray();
            _inner.Write(tmp, 0, tmp.Length);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();

            var pos = _inner.Position;
            if (FailWritePredicate != null && FailWritePredicate(pos, buffer.Length))
            {
                throw new IOException($"Injected async write failure at offset {pos}, count {buffer.Length}");
            }

            var tmp = buffer.ToArray();
            _inner.Write(tmp, 0, tmp.Length);
            OnAsyncWriteComplete?.Invoke(pos, buffer.Length);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class NonZeroExtendingStream : Stream
    {
        private readonly MemoryStream _inner = new();
        private readonly byte _fillByte;

        public NonZeroExtendingStream(byte fillByte)
        {
            _fillByte = fillByte;
        }

        public bool FillOnExtend { get; set; }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => true;
        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush() => _inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

        public override void SetLength(long value)
        {
            var oldLen = _inner.Length;
            var oldPos = _inner.Position;
            _inner.SetLength(value);
            if (FillOnExtend && value > oldLen)
            {
                var fill = new byte[64 * Sizes.OneKiB];
                fill.AsSpan().Fill(_fillByte);
                _inner.Position = oldLen;
                var remaining = value - oldLen;
                while (remaining > 0)
                {
                    var step = (int)Math.Min(remaining, fill.Length);
                    _inner.Write(fill, 0, step);
                    remaining -= step;
                }

                _inner.Position = Math.Min(oldPos, value);
            }
        }

        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
