//
// Copyright (c) 2008-2013, Kenneth Bell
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
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Streams;
using DiscUtils.Vhdx;

namespace LibraryTests.Vhdx;

public class DifferencingWriteTest
{
    private const int DefaultBlockSize = (int)(2 * Sizes.OneMiB);
    private const int DefaultSectorSize = 512;
    private const long DiskCapacity = 8 * Sizes.OneMiB;

    [Theory]
    [InlineData(PayloadBlockStatus.Undefined, false)]
    [InlineData(PayloadBlockStatus.Zero, false)]
    [InlineData(PayloadBlockStatus.Unmapped, false)]
    [InlineData(PayloadBlockStatus.Undefined, true)]
    [InlineData(PayloadBlockStatus.Zero, true)]
    [InlineData(PayloadBlockStatus.Unmapped, true)]
    public void DifferencingWriteToLocallyZeroedBlockTransitionsToFullyPresentWithoutLeakingParent(
        PayloadBlockStatus initialStatus,
        bool useSpanOverload)
    {
        using var parentStream = CreateParentDiskWithPattern(0xAA);
        using var diffStream = CreateDifferencingDisk(parentStream);

        var batOffset = GetBatOffset(diffStream);
        WriteBatEntry(diffStream, batOffset, blockIndex: 0, initialStatus, fileOffsetMB: 0);

        using (var disk = OpenDifferencingDisk(parentStream, diffStream))
        {
            // Before writing, locally-owned states 1/2/3 shadow the parent with zeroes.
            var beforeBuf = new byte[4096];
            beforeBuf.AsSpan().Fill(0xFF);
            disk.Content.Position = 0;
            disk.Content.ReadExactly(beforeBuf, 0, beforeBuf.Length);
            AssertAllBytesEqual(beforeBuf, 0x00);

            var patch = new byte[DefaultSectorSize];
            patch.AsSpan().Fill(0x55);
            disk.Content.Position = 0;
            if (useSpanOverload)
            {
                disk.Content.Write(patch.AsSpan());
            }
            else
            {
                disk.Content.Write(patch, 0, patch.Length);
            }

            disk.Content.Flush();
        }

        Assert.Equal(PayloadBlockStatus.FullyPresent, ReadBatStatus(diffStream, batOffset, blockIndex: 0));
        Assert.Equal(0UL, ReadRawBatEntry(diffStream, batOffset, entryIndex: 2048));

        using (var reopened = OpenDifferencingDisk(parentStream, diffStream))
        {
            var blockBuf = new byte[DefaultBlockSize];
            reopened.Content.Position = 0;
            reopened.Content.ReadExactly(blockBuf, 0, blockBuf.Length);

            AssertAllBytesEqual(blockBuf.AsSpan(0, DefaultSectorSize), 0x55);
            AssertAllBytesEqual(blockBuf.AsSpan(DefaultSectorSize), 0x00);

            // Unmodified block 1 still inherits parent data.
            var block1Sector = new byte[DefaultSectorSize];
            reopened.Content.Position = DefaultBlockSize;
            reopened.Content.ReadExactly(block1Sector, 0, block1Sector.Length);
            AssertAllBytesEqual(block1Sector, 0xAA);
        }
    }

    [Theory]
    [InlineData(PayloadBlockStatus.Undefined)]
    [InlineData(PayloadBlockStatus.Zero)]
    [InlineData(PayloadBlockStatus.Unmapped)]
    public async Task DifferencingWriteToLocallyZeroedBlockTransitionsToFullyPresentWithoutLeakingParentAsync(
        PayloadBlockStatus initialStatus)
    {
        using var parentStream = CreateParentDiskWithPattern(0xAA);
        using var diffStream = CreateDifferencingDisk(parentStream);

        var batOffset = GetBatOffset(diffStream);
        WriteBatEntry(diffStream, batOffset, blockIndex: 0, initialStatus, fileOffsetMB: 0);

        using (var disk = OpenDifferencingDisk(parentStream, diffStream))
        {
            var patch = new byte[DefaultSectorSize];
            patch.AsSpan().Fill(0x55);
            disk.Content.Position = 0;
            await disk.Content.WriteAsync(patch.AsMemory(), CancellationToken.None);
            disk.Content.Flush();
        }

        Assert.Equal(PayloadBlockStatus.FullyPresent, ReadBatStatus(diffStream, batOffset, blockIndex: 0));
        Assert.Equal(0UL, ReadRawBatEntry(diffStream, batOffset, entryIndex: 2048));

        using (var reopened = OpenDifferencingDisk(parentStream, diffStream))
        {
            var blockBuf = new byte[DefaultBlockSize];
            reopened.Content.Position = 0;
            await reopened.Content.ReadExactlyAsync(blockBuf.AsMemory(), CancellationToken.None);

            AssertAllBytesEqual(blockBuf.AsSpan(0, DefaultSectorSize), 0x55);
            AssertAllBytesEqual(blockBuf.AsSpan(DefaultSectorSize), 0x00);
        }
    }

    [Theory]
    [InlineData(PayloadBlockStatus.Undefined, false)]
    [InlineData(PayloadBlockStatus.Zero, false)]
    [InlineData(PayloadBlockStatus.Unmapped, false)]
    [InlineData(PayloadBlockStatus.Undefined, true)]
    [InlineData(PayloadBlockStatus.Zero, true)]
    [InlineData(PayloadBlockStatus.Unmapped, true)]
    public async Task DifferencingWriteToSoftAnchoredLocallyZeroedBlockZeroesStaleBackingDataAsync(
        PayloadBlockStatus initialStatus,
        bool isAsync)
    {
        using var parentStream = CreateParentDiskWithPattern(0xAA);
        using var diffStream = CreateDifferencingDisk(parentStream);

        // Simulate a vhdmp.sys soft-anchored block: FileOffsetMB != 0 with stale non-zero bytes in backing storage.
        var preallocatedOffset = MathUtilities.RoundUp(diffStream.Length, Sizes.OneMiB);
        diffStream.SetLength(preallocatedOffset + DefaultBlockSize);
        var dirtyBlock = new byte[DefaultBlockSize];
        dirtyBlock.AsSpan().Fill(0xCC);
        diffStream.Position = preallocatedOffset;
        diffStream.Write(dirtyBlock, 0, dirtyBlock.Length);

        var batOffset = GetBatOffset(diffStream);
        WriteBatEntry(diffStream, batOffset, blockIndex: 0, initialStatus, fileOffsetMB: preallocatedOffset / Sizes.OneMiB);

        using (var disk = OpenDifferencingDisk(parentStream, diffStream))
        {
            var patch = new byte[DefaultSectorSize];
            patch.AsSpan().Fill(0x33);
            disk.Content.Position = 0;
            if (isAsync)
            {
                await disk.Content.WriteAsync(patch.AsMemory(), CancellationToken.None);
            }
            else
            {
                disk.Content.Write(patch, 0, patch.Length);
            }

            disk.Content.Flush();
        }

        Assert.Equal(PayloadBlockStatus.FullyPresent, ReadBatStatus(diffStream, batOffset, blockIndex: 0));
        Assert.Equal(preallocatedOffset / Sizes.OneMiB, ReadBatFileOffsetMB(diffStream, batOffset, blockIndex: 0));

        using (var reopened = OpenDifferencingDisk(parentStream, diffStream))
        {
            var blockBuf = new byte[DefaultBlockSize];
            reopened.Content.Position = 0;
            reopened.Content.ReadExactly(blockBuf, 0, blockBuf.Length);

            AssertAllBytesEqual(blockBuf.AsSpan(0, DefaultSectorSize), 0x33);
            AssertAllBytesEqual(blockBuf.AsSpan(DefaultSectorSize), 0x00);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DifferencingWriteToNotPresentBlockStillTransitionsToPartiallyPresentAsync(bool isAsync)
    {
        using var parentStream = CreateParentDiskWithPattern(0xAA);
        using var diffStream = CreateDifferencingDisk(parentStream);

        var batOffset = GetBatOffset(diffStream);
        Assert.Equal(PayloadBlockStatus.NotPresent, ReadBatStatus(diffStream, batOffset, blockIndex: 0));

        using (var disk = OpenDifferencingDisk(parentStream, diffStream))
        {
            var patch = new byte[DefaultSectorSize];
            patch.AsSpan().Fill(0x77);
            disk.Content.Position = 0;
            if (isAsync)
            {
                await disk.Content.WriteAsync(patch.AsMemory(), CancellationToken.None);
            }
            else
            {
                disk.Content.Write(patch, 0, patch.Length);
            }

            disk.Content.Flush();
        }

        Assert.Equal(PayloadBlockStatus.PartiallyPresent, ReadBatStatus(diffStream, batOffset, blockIndex: 0));

        using (var reopened = OpenDifferencingDisk(parentStream, diffStream))
        {
            var blockBuf = new byte[DefaultBlockSize];
            reopened.Content.Position = 0;
            reopened.Content.ReadExactly(blockBuf, 0, blockBuf.Length);

            AssertAllBytesEqual(blockBuf.AsSpan(0, DefaultSectorSize), 0x77);
            AssertAllBytesEqual(blockBuf.AsSpan(DefaultSectorSize), 0xAA);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DifferencingWriteNotPresentToPartiallyPresentClearsDirtySectorBitmapSliceAsync(bool isAsync)
    {
        using var parentStream = CreateParentDiskWithPattern(0xAA);
        using var diffStream = CreateDifferencingDisk(parentStream);

        // Pre-allocate a dirty 1 MiB sector bitmap filled with 0xFF (as vhdmp.sys can leave for non-7 blocks)
        // and also mark block 1 as PartiallyPresent with a backing block filled with 0xBB so we can verify
        // clearing block 0's bitmap slice does not disturb neighboring block 1.
        var sbOffset = MathUtilities.RoundUp(diffStream.Length, Sizes.OneMiB);
        var block1Offset = sbOffset + Sizes.OneMiB;
        diffStream.SetLength(block1Offset + DefaultBlockSize);

        var dirtyBitmap = new byte[(int)Sizes.OneMiB];
        dirtyBitmap.AsSpan().Fill(0xFF);
        diffStream.Position = sbOffset;
        diffStream.Write(dirtyBitmap, 0, dirtyBitmap.Length);

        var block1Payload = new byte[DefaultBlockSize];
        block1Payload.AsSpan().Fill(0xBB);
        diffStream.Position = block1Offset;
        diffStream.Write(block1Payload, 0, block1Payload.Length);

        var batOffset = GetBatOffset(diffStream);
        WriteRawBatEntry(diffStream, batOffset, entryIndex: 2048, ((ulong)(sbOffset / Sizes.OneMiB) << 20) | Chunk.SectorBitmapPresent);
        WriteBatEntry(diffStream, batOffset, blockIndex: 1, PayloadBlockStatus.PartiallyPresent, fileOffsetMB: block1Offset / Sizes.OneMiB);
        Assert.Equal(PayloadBlockStatus.NotPresent, ReadBatStatus(diffStream, batOffset, blockIndex: 0));

        using (var disk = OpenDifferencingDisk(parentStream, diffStream))
        {
            var patch = new byte[DefaultSectorSize];
            patch.AsSpan().Fill(0x66);
            disk.Content.Position = 0;
            if (isAsync)
            {
                await disk.Content.WriteAsync(patch.AsMemory(), CancellationToken.None);
            }
            else
            {
                disk.Content.Write(patch, 0, patch.Length);
            }

            disk.Content.Flush();
        }

        Assert.Equal(PayloadBlockStatus.PartiallyPresent, ReadBatStatus(diffStream, batOffset, blockIndex: 0));

        using (var reopened = OpenDifferencingDisk(parentStream, diffStream))
        {
            var block0Buf = new byte[DefaultBlockSize];
            reopened.Content.Position = 0;
            reopened.Content.ReadExactly(block0Buf, 0, block0Buf.Length);

            AssertAllBytesEqual(block0Buf.AsSpan(0, DefaultSectorSize), 0x66);
            AssertAllBytesEqual(block0Buf.AsSpan(DefaultSectorSize), 0xAA);

            // Neighboring block 1 must remain completely intact (0xBB).
            var block1Sector = new byte[DefaultSectorSize];
            reopened.Content.Position = DefaultBlockSize;
            reopened.Content.ReadExactly(block1Sector, 0, block1Sector.Length);
            AssertAllBytesEqual(block1Sector, 0xBB);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DifferencingWriteZeroesNonZeroExtendingBackingStreamOnExtensionAsync(bool isAsync)
    {
        using var parentStream = CreateParentDiskWithPattern(0xAA);
        using var initialDiff = CreateDifferencingDisk(parentStream);

        var batOffset = GetBatOffset(initialDiff);
        WriteBatEntry(initialDiff, batOffset, blockIndex: 0, PayloadBlockStatus.Zero, fileOffsetMB: 0);

        using var rawNonZeroStream = new NonZeroExtendingStream(initialDiff.ToArray(), extensionFillByte: 0xDE);
        using var diffStream = SparseStream.FromStream(rawNonZeroStream, Ownership.None);

        using (var disk = OpenDifferencingDisk(parentStream, diffStream))
        {
            // 1. Write to Zero (2) block 0 (FileOffsetMB == 0) -> extends stream and transitions to FullyPresent (6).
            var patch0 = new byte[DefaultSectorSize];
            patch0.AsSpan().Fill(0x44);
            disk.Content.Position = 0;
            if (isAsync)
            {
                await disk.Content.WriteAsync(patch0.AsMemory(), CancellationToken.None);
            }
            else
            {
                disk.Content.Write(patch0, 0, patch0.Length);
            }

            // 2. Write to NotPresent (0) block 1 -> extends stream for new 1 MiB sector bitmap and transitions to PartiallyPresent (7).
            var patch1 = new byte[DefaultSectorSize];
            patch1.AsSpan().Fill(0x88);
            disk.Content.Position = DefaultBlockSize;
            if (isAsync)
            {
                await disk.Content.WriteAsync(patch1.AsMemory(), CancellationToken.None);
            }
            else
            {
                disk.Content.Write(patch1, 0, patch1.Length);
            }

            disk.Content.Flush();
        }

        Assert.Equal(PayloadBlockStatus.FullyPresent, ReadBatStatus(diffStream, batOffset, blockIndex: 0));
        Assert.Equal(PayloadBlockStatus.PartiallyPresent, ReadBatStatus(diffStream, batOffset, blockIndex: 1));

        using (var reopened = OpenDifferencingDisk(parentStream, diffStream))
        {
            var block0Buf = new byte[DefaultBlockSize];
            reopened.Content.Position = 0;
            reopened.Content.ReadExactly(block0Buf, 0, block0Buf.Length);
            AssertAllBytesEqual(block0Buf.AsSpan(0, DefaultSectorSize), 0x44);
            AssertAllBytesEqual(block0Buf.AsSpan(DefaultSectorSize), 0x00);

            var block1Buf = new byte[DefaultBlockSize];
            reopened.Content.Position = DefaultBlockSize;
            reopened.Content.ReadExactly(block1Buf, 0, block1Buf.Length);
            AssertAllBytesEqual(block1Buf.AsSpan(0, DefaultSectorSize), 0x88);
            AssertAllBytesEqual(block1Buf.AsSpan(DefaultSectorSize), 0xAA);
        }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task DynamicPartialWriteInitializesWholeBlock(bool reuse, int path)
    {
        using var initial = new MemoryStream();
        using (var disk = Disk.InitializeDynamic(initial, Ownership.None, DiskCapacity))
        {
            disk.Content.WriteByte(0x71);
        }

        using var stream = new NonZeroExtendingStream(initial.ToArray(), 0xDE);
        var expectedLength = stream.Length + DefaultBlockSize;
        if (reuse)
        {
            stream.SetLength(expectedLength);
        }

        var patch = new byte[DefaultSectorSize];
        patch.AsSpan().Fill(0x42);
        using (var disk = new Disk(stream, Ownership.None))
        {
            var before = stream.BytesWritten;
            disk.Content.Position = DefaultBlockSize + DefaultSectorSize;
            if (path == 0)
            {
                disk.Content.Write(patch, 0, patch.Length);
            }
            else if (path == 1)
            {
                disk.Content.Write(patch.AsSpan());
            }
            else
            {
                await disk.Content.WriteAsync(patch.AsMemory(), CancellationToken.None);
            }

            // One bounded payload initialization, one BAT entry, one sector.
            Assert.Equal(DefaultBlockSize + 8 + DefaultSectorSize, stream.BytesWritten - before);
        }

        Assert.Equal(expectedLength, stream.Length);
        using var reopened = new Disk(stream, Ownership.None);
        Assert.Equal(0x71, reopened.Content.ReadByte());
        reopened.Content.Position = DefaultBlockSize;
        var block = reopened.Content.ReadExactly(DefaultBlockSize);
        AssertAllBytesEqual(block.AsSpan(0, DefaultSectorSize), 0);
        AssertAllBytesEqual(block.AsSpan(DefaultSectorSize, DefaultSectorSize), 0x42);
        AssertAllBytesEqual(block.AsSpan(2 * DefaultSectorSize), 0);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FixedCreationInitializesEveryPayload(bool asyncIo, bool layer)
    {
        const long capacity = (3 * Sizes.OneMiB) + DefaultSectorSize;
        using var stream = new NonZeroExtendingStream([], 0xDE);
        stream.SetLength(5 * Sizes.OneMiB);
        if (layer)
        {
            using var image = asyncIo
                ? await DiskImageFile.InitializeFixedAsync(stream, Ownership.None, capacity, null, default)
                : DiskImageFile.InitializeFixed(stream, Ownership.None, capacity);
        }
        else
        {
            using var disk = asyncIo
                ? await Disk.InitializeFixedAsync(stream, Ownership.None, capacity, null, default)
                : Disk.InitializeFixed(stream, Ownership.None, capacity);
        }

        var bat = GetBatOffset(stream);
        for (var i = 0; i < 4; ++i)
        {
            Assert.Equal(PayloadBlockStatus.FullyPresent, ReadBatStatus(stream, bat, i));
        }

        using var reopened = new Disk(stream, Ownership.None);
        Assert.Equal(capacity, reopened.Capacity);
        AssertAllBytesEqual(reopened.Content.ReadExactly((int)capacity), 0);
        var length = stream.Length;
        reopened.Content.Position = capacity - 1;
        reopened.Content.WriteByte(0x75);
        Assert.Equal(length, stream.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewImagesDiscardDirtyBat(bool asyncIo)
    {
        using var parent = new NonZeroExtendingStream([], 0xDE);
        parent.SetLength(6 * Sizes.OneMiB);
        using var image = asyncIo
            ? await DiskImageFile.InitializeDynamicAsync(parent, Ownership.None, DiskCapacity, null, null, default)
            : DiskImageFile.InitializeDynamic(parent, Ownership.None, DiskCapacity);
        Assert.Equal(PayloadBlockStatus.NotPresent, ReadBatStatus(parent, GetBatOffset(parent), 0));

        using var child = new NonZeroExtendingStream([], 0xDE);
        using var diff = asyncIo
            ? await DiskImageFile.InitializeDifferencingAsync(child, Ownership.None, image, @"C:\p.vhdx", "p.vhdx", DateTime.UtcNow, default)
            : DiskImageFile.InitializeDifferencing(child, Ownership.None, image, @"C:\p.vhdx", "p.vhdx", DateTime.UtcNow);
        child.Position = GetBatOffset(child);
        AssertAllBytesEqual(child.ReadExactly((int)Sizes.OneMiB), 0);
    }

    [Fact]
    public void FixedSparseImageSpansBatBatchesWithoutMaterializingPayload()
    {
        const long capacity = (9 * Sizes.OneGiB) + DefaultSectorSize;
        using var stream = new SparseMemoryStream();
        stream.Position = 8 * Sizes.OneGiB;
        stream.WriteByte(0x55);
        stream.SetLength(0);
        using (var disk = Disk.InitializeFixed(stream, Ownership.None, capacity))
        {
            Assert.Equal(0, disk.Content.ReadByte());
            disk.Content.Position = (8 * Sizes.OneGiB) - (4 * Sizes.OneMiB);
            Assert.Equal(0, disk.Content.ReadByte());
            disk.Content.Position = capacity - 1;
            disk.Content.WriteByte(0x73);
        }

        Assert.True(stream.Extents.Sum(e => e.Length) < Sizes.OneMiB);
        var bat = GetBatOffset(stream);
        Assert.Equal(PayloadBlockStatus.NotPresent, ReadBatStatus(stream, bat, 4096));
        Assert.Equal(PayloadBlockStatus.FullyPresent, ReadBatStatus(stream, bat, 9218));
        using var reopened = new Disk(stream, Ownership.None);
        reopened.Content.Position = capacity - 1;
        Assert.Equal(0x73, reopened.Content.ReadByte());
        Assert.Equal(1, Assert.Single(reopened.Content.GetExtentsInRange(capacity - 1, 512)).Length);
    }

    [Theory]
    [InlineData(PayloadBlockStatus.FullyPresent, 0)]
    [InlineData(PayloadBlockStatus.FullyPresent, 6)]
    [InlineData(PayloadBlockStatus.Zero, 2)]
    [InlineData(PayloadBlockStatus.Unmapped, 5)]
    [InlineData(PayloadBlockStatus.Undefined, 1)]
    [InlineData(PayloadBlockStatus.PartiallyPresent, 4)]
    public void WritableOpenRejectsInvalidOwnership(PayloadBlockStatus status, int offset)
    {
        using var stream = new MemoryStream();
        using (Disk.InitializeDynamic(stream, Ownership.None, DiskCapacity))
        {
        }

        stream.SetLength(7 * Sizes.OneMiB);
        var bat = GetBatOffset(stream);
        WriteBatEntry(stream, bat, 0, PayloadBlockStatus.FullyPresent, 4);
        WriteBatEntry(stream, bat, 1, status, offset);
        var before = stream.ToArray();
        Assert.Throws<IOException>(() => new DiskImageFile(stream, Ownership.None));
        Assert.True(before.AsSpan().SequenceEqual(stream.ToArray()));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(7)]
    public void ChildRequiresValidNonOverlappingBitmap(int bitmap)
    {
        using var parent = CreateParentDiskWithPattern(0xAB);
        using var stream = CreateDifferencingDisk(parent);
        stream.SetLength(7 * Sizes.OneMiB);
        var bat = GetBatOffset(stream);
        WriteBatEntry(stream, bat, 0, PayloadBlockStatus.PartiallyPresent, 4);
        if (bitmap != 0)
        {
            WriteRawBatEntry(stream, bat, 2048, ((ulong)bitmap << 20) | 6);
        }

        Assert.Throws<IOException>(() => new DiskImageFile(stream, Ownership.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LastSectorOfShortFinalBatChunk(bool child)
    {
        const long capacity = 254 * Sizes.OneGiB;
        using var parent = new SparseMemoryStream();
        using var stream = new SparseMemoryStream();
        using (var image = DiskImageFile.InitializeDynamic(parent, Ownership.None, capacity))
        {
            using var layer = child
                ? DiskImageFile.InitializeDifferencing(stream, Ownership.None, image, @"C:\p.vhdx", "p.vhdx", DateTime.UtcNow)
                : DiskImageFile.InitializeDynamic(stream, Ownership.None, capacity);
        }

        using (var disk = child ? OpenDifferencingDisk(parent, stream) : new Disk(stream, Ownership.None))
        {
            disk.Content.Position = capacity - DefaultSectorSize;
            var sector = new byte[DefaultSectorSize];
            sector[DefaultSectorSize - 1] = 0x7B;
            await disk.Content.WriteAsync(sector.AsMemory(), default);
        }

        Assert.True(stream.Extents.Sum(e => e.Length) < (2 * Sizes.OneMiB));
        using var reopened = child ? OpenDifferencingDisk(parent, stream) : new Disk(stream, Ownership.None);
        reopened.Content.Position = capacity - 2;
        Assert.Equal(0, reopened.Content.ReadByte());
        Assert.Equal(0x7B, reopened.Content.ReadByte());
    }

    [Fact]
    public void LargeFixedOpenScansBatOnceAndWritesUseCachedChunk()
    {
        using var stream = new SparseMemoryStream();
        using (Disk.InitializeFixed(stream, Ownership.None, 254 * Sizes.OneGiB))
        {
        }

        using var counting = new CountingStream(stream);
        using var disk = new Disk(counting, Ownership.None);
        Assert.InRange(counting.BytesRead, 2 * Sizes.OneMiB, 3 * Sizes.OneMiB);
        var before = counting.BytesRead;
        var sector = new byte[DefaultSectorSize];
        for (var i = 0; i < 128; ++i)
        {
            disk.Content.Write(sector, 0, sector.Length);
        }

        Assert.InRange(counting.BytesRead - before, 1, 64 * Sizes.OneKiB);
    }

    [Fact]
    public void ReservedAbsentOffsetIsNeverUsedForWrites()
    {
        using var stream = new MemoryStream();
        using (Disk.InitializeDynamic(stream, Ownership.None, DiskCapacity))
        {
        }

        WriteBatEntry(stream, GetBatOffset(stream), 0, PayloadBlockStatus.NotPresent, 2);
        Assert.Throws<IOException>(() => new DiskImageFile(stream, Ownership.None));
        using var readOnly = new MemoryStream(stream.ToArray(), writable: false);
        using var disk = new Disk(readOnly, Ownership.None);
        Assert.Equal(0, disk.Content.ReadByte());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PrivateInitializationFailureReusesSpace(bool child, bool cancel)
    {
        using var parent = CreateParentDiskWithPattern(0xAB);
        using var initial = child ? CreateDifferencingDisk(parent) : new MemoryStream();
        if (!child)
        {
            using var image = DiskImageFile.InitializeDynamic(initial, Ownership.None, DiskCapacity);
        }

        using var stream = new NonZeroExtendingStream(initial.ToArray(), 0xDE);
        var bat = GetBatOffset(stream);
        var length = stream.Length + DefaultBlockSize + (child ? Sizes.OneMiB : 0);
        using var source = new CancellationTokenSource();
        using (var disk = child ? OpenDifferencingDisk(parent, stream) : new Disk(stream, Ownership.None))
        {
            stream.FailAt = stream.Length + (child ? DefaultBlockSize : 0) + (64 * Sizes.OneKiB);
            stream.Cancel = cancel ? source : null;
            var sector = new byte[DefaultSectorSize];
            sector[0] = 0x77;
            if (cancel)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await disk.Content.WriteAsync(sector.AsMemory(), source.Token));
            }
            else
            {
                Assert.Throws<IOException>(() => disk.Content.Write(sector, 0, sector.Length));
            }

            Assert.Equal(0UL, ReadRawBatEntry(stream, bat, 0));
            disk.Content.Position = 0;
            Assert.Equal(child ? 0xAB : 0, disk.Content.ReadByte());
            disk.Content.Position = 0;
            disk.Content.Write(sector, 0, sector.Length);
            Assert.Equal(length, stream.Length);
        }

        using var reopened = child ? OpenDifferencingDisk(parent, stream) : new Disk(stream, Ownership.None);
        Assert.Equal(0x77, reopened.Content.ReadByte());
        reopened.Content.Position = DefaultSectorSize;
        Assert.Equal(child ? 0xAB : 0, reopened.Content.ReadByte());
    }

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(false, true, 8)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 1)]
    public async Task UncertainMetadataWriteRequiresReopen(bool bitmap, bool cancel, int persisted)
    {
        using var parent = CreateParentDiskWithPattern(0xAA);
        using var initial = CreateDifferencingDisk(parent);
        using var stream = new NonZeroExtendingStream(initial.ToArray(), 0xDE);
        var bat = GetBatOffset(stream);
        using var source = new CancellationTokenSource();
        using (var disk = OpenDifferencingDisk(parent, stream))
        {
            disk.Content.WriteByte(0x66);
            var position = bitmap ? DefaultSectorSize : DefaultBlockSize;
            disk.Content.Position = position;
            stream.FailAt = bitmap ? ReadBatFileOffsetMB(stream, bat, 2048) * Sizes.OneMiB : bat + 8;
            stream.Cancel = cancel ? source : null;
            stream.PersistBytes = persisted;
            var sector = new byte[DefaultSectorSize];
            sector[0] = 0x77;
            if (cancel)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await disk.Content.WriteAsync(sector.AsMemory(), source.Token));
            }
            else
            {
                Assert.Throws<IOException>(() => disk.Content.Write(sector.AsSpan()));
            }

            disk.Content.Position = position;
            Assert.Throws<IOException>(() => disk.Content.ReadByte());
            Assert.Throws<IOException>(() => disk.Content.Write(sector, 0, sector.Length));
        }

        using var reopened = OpenDifferencingDisk(parent, stream);
        Assert.Equal(0x66, reopened.Content.ReadByte());
        reopened.Content.Position = bitmap ? DefaultSectorSize : DefaultBlockSize;
        Assert.Equal(bitmap && persisted != 0 ? 0x77 : 0xAA, reopened.Content.ReadByte());
        reopened.Content.Position = DefaultBlockSize;
        reopened.Content.WriteByte(0x5C);
        reopened.Content.Position = 0;
        Assert.Equal(0x66, reopened.Content.ReadByte());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PrematureEofFailsWithinSectorRun(bool partial, bool inherited)
    {
        using var parent = CreateParentDiskWithPattern(0xAB);
        using var initial = CreateDifferencingDisk(parent);
        var child = partial || inherited;
        using var stream = new NonZeroExtendingStream(child ? initial.ToArray() : [], 0xDE);
        using var layer = child
            ? new DiskImageFile(stream, Ownership.None)
            : DiskImageFile.InitializeDynamic(stream, Ownership.None, DiskCapacity);
        using var source = new NonZeroExtendingStream(new byte[DefaultSectorSize * 2], 0);
        using var view = layer.OpenContent(SparseStream.FromStream(source, Ownership.None), Ownership.Dispose);
        var content = Assert.IsType<ContentStream>(Assert.IsType<AligningStream>(view).WrappedStream);
        var payload = stream.Length;
        var buffer = new byte[DefaultSectorSize];
        if (partial || !inherited)
        {
            buffer[0] = 0x77;
            content.Write(buffer, 0, buffer.Length);
        }

        var position = partial && inherited ? DefaultSectorSize : 0;
        var failing = inherited ? source : stream;
        foreach (var prefix in new[] { 0, 17 })
        {
            content.Position = position;
            var end = (inherited ? position : payload) + prefix;
            failing.StopReadingAt(end);
            Assert.Throws<EndOfStreamException>(() => content.Read(buffer, 0, buffer.Length));
            failing.StopReadingAt(end);
            Assert.Throws<EndOfStreamException>(() => content.Read(buffer.AsSpan()));
            failing.StopReadingAt(end);
            await Assert.ThrowsAsync<EndOfStreamException>(async () => Assert.Equal(buffer.Length, await content.ReadAsync(buffer.AsMemory(), default)));
            Assert.Equal(position, content.Position);
        }

        failing.StopReadingAt(long.MaxValue);
        Assert.Equal(buffer.Length, content.Read(buffer, 0, buffer.Length));
        Assert.Equal(inherited ? 0 : 0x77, buffer[0]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task FlushFailureInvalidatesAllViews(int path)
    {
        using var stream = new NonZeroExtendingStream([], 0xDE);
        using var layer = DiskImageFile.InitializeDynamic(stream, Ownership.None, DiskCapacity);
        using var first = layer.OpenContent(null, Ownership.None);
        using var second = layer.OpenContent(null, Ownership.None);
        first.WriteByte(0x77);
        Assert.Equal(0x77, second.ReadByte());
        stream.FailFlush = true;
        switch (path)
        {
            case 0:
                Assert.Throws<IOException>(() => first.Flush());
                break;
            case 1:
                Assert.Throws<IOException>(() => first.Flush(flushToDisk: true));
                break;
            case 2:
                await Assert.ThrowsAsync<IOException>(() => first.FlushAsync());
                Assert.True(stream.AsyncFlushCalled);
                break;
            case 3:
                Assert.Throws<IOException>(() => layer.Flush());
                break;
            default:
                Assert.Throws<IOException>(() => layer.Dispose());
                break;
        }

        Assert.Throws<IOException>(() => second.ReadByte());
        Assert.Throws<IOException>(() => first.WriteByte(0x22));
        using var reopened = new Disk(stream, Ownership.None);
        Assert.Equal(0x77, reopened.Content.ReadByte());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResizeFailureAfterExtensionRequiresReopen(bool asyncIo)
    {
        using var stream = new NonZeroExtendingStream([], 0xDE);
        using var layer = DiskImageFile.InitializeDynamic(stream, Ownership.None, DiskCapacity);
        using var first = layer.OpenContent(null, Ownership.None);
        using var second = layer.OpenContent(null, Ownership.None);
        first.WriteByte(0x77);
        var length = stream.Length;
        first.Position = DefaultBlockSize;
        stream.FailAfterResize = true;
        var sector = new byte[DefaultSectorSize];
        if (asyncIo)
        {
            await Assert.ThrowsAsync<IOException>(async () => await first.WriteAsync(sector.AsMemory(), default));
        }
        else
        {
            Assert.Throws<IOException>(() => first.Write(sector, 0, sector.Length));
        }

        Assert.Equal(length + DefaultBlockSize, stream.Length);
        Assert.Throws<IOException>(() => second.ReadByte());
        Assert.Throws<IOException>(() => first.WriteByte(0x22));
        using var reopened = new Disk(stream, Ownership.None);
        Assert.Equal(0x77, reopened.Content.ReadByte());
        reopened.Content.Position = DefaultBlockSize;
        Assert.Equal(0, reopened.Content.ReadByte());
        reopened.Content.WriteByte(0x22);
        Assert.Equal(length + DefaultBlockSize, stream.Length);
        reopened.Content.Position = DefaultBlockSize;
        Assert.Equal(0, reopened.Content.ReadByte());
        Assert.Equal(0x22, reopened.Content.ReadByte());
    }

    [Fact]
    public void LayerViewsShareAllocationUpdates()
    {
        using var stream = new MemoryStream();
        using var layer = DiskImageFile.InitializeDynamic(stream, Ownership.None, DiskCapacity);
        using var first = layer.OpenContent(null, Ownership.None);
        using var second = layer.OpenContent(null, Ownership.None);
        Assert.Equal(0, first.ReadByte());
        second.WriteByte(0x33);
        first.Position = 0;
        Assert.Equal(0x33, first.ReadByte());
        first.Position = DefaultBlockSize;
        first.WriteByte(0x55);
        using var reopened = new Disk(stream, Ownership.None);
        Assert.Equal(0x33, reopened.Content.ReadByte());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstChildPayloadFailurePreservesInheritance(bool asyncIo)
    {
        using var parent = CreateParentDiskWithPattern(0xAA);
        using var initial = CreateDifferencingDisk(parent);
        using var stream = new NonZeroExtendingStream(initial.ToArray(), 0xDE);
        var sector = new byte[DefaultSectorSize];
        using (var disk = OpenDifferencingDisk(parent, stream))
        {
            stream.FailAt = stream.Length;
            stream.PersistBytes = 17;
            if (asyncIo)
            {
                await Assert.ThrowsAsync<IOException>(async () => await disk.Content.WriteAsync(sector.AsMemory(), default));
            }
            else
            {
                Assert.Throws<IOException>(() => disk.Content.Write(sector, 0, sector.Length));
            }

            disk.Content.Position = 0;
            Assert.Equal(0xAA, disk.Content.ReadByte());
            disk.Content.Position = DefaultSectorSize;
            disk.Content.WriteByte(0x33);
        }

        using var reopened = OpenDifferencingDisk(parent, stream);
        Assert.Equal(0xAA, reopened.Content.ReadByte());
        reopened.Content.Position = DefaultSectorSize;
        Assert.Equal(0x33, reopened.Content.ReadByte());
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(513L)]
    [InlineData((64L << 40) + 512)]
    public async Task InvalidCapacityRejectedBeforeWriting(long capacity)
    {
        using var stream = new MemoryStream();
        stream.WriteByte(0x71);
        Assert.Throws<ArgumentOutOfRangeException>(() => Disk.InitializeFixed(stream, Ownership.None, capacity));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await Disk.InitializeDynamicAsync(stream, Ownership.None, capacity, null, null, default));
        Assert.Equal(new byte[] { 0x71 }, stream.ToArray());
    }

    [Fact]
    public void FailedFirstPayloadPublicationLeavesValidChildBitmap()
    {
        using var parent = CreateParentDiskWithPattern(0xAA);
        using var initial = CreateDifferencingDisk(parent);
        using var stream = new NonZeroExtendingStream(initial.ToArray(), 0xDE);
        var bat = GetBatOffset(stream);
        using (var disk = OpenDifferencingDisk(parent, stream))
        {
            stream.FailAt = bat;
            Assert.Throws<IOException>(() => disk.Content.WriteByte(0x33));
        }

        Assert.Equal(0UL, ReadRawBatEntry(stream, bat, 0));
        Assert.Equal(PayloadBlockStatus.FullyPresent, ReadBatStatus(stream, bat, 2048));
        var length = stream.Length;
        using var reopened = OpenDifferencingDisk(parent, stream);
        Assert.Equal(0xAA, reopened.Content.ReadByte());
        reopened.Content.Position = 0;
        reopened.Content.WriteByte(0x22);
        Assert.Equal(length, stream.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParentLocatorOffsetsCanExceedSixteenBits(bool asyncIo)
    {
        // Each UTF-16 value fits a ushort byte length, while the last key and
        // value start beyond 64 KiB. No host paths are opened.
        var absolute = @"C:\" + new string('a', 32700);
        const string relative = "parent.vhdx";
        using var parent = new SparseMemoryStream();
        using var image = DiskImageFile.InitializeDynamic(parent, Ownership.None, DiskCapacity);
        using var stream = new SparseMemoryStream();
        using (var child = asyncIo
            ? await DiskImageFile.InitializeDifferencingAsync(stream, Ownership.None, image, absolute, relative, DateTime.UtcNow, default)
            : DiskImageFile.InitializeDifferencing(stream, Ownership.None, image, absolute, relative, DateTime.UtcNow))
        {
            Assert.True(child.NeedsParent);
        }

        using var reopened = new DiskImageFile(stream, Ownership.None);
        var entries = reopened.Information.ParentLocatorEntries;
        Assert.Equal(absolute, entries["absolute_win32_path"]);
        Assert.Equal(relative, entries["relative_path"]);
        using var metadata = reopened.OpenRegion(new Guid("8b7ca206-4790-4b9a-b8fe-575f050f886e"));
        var table = metadata.ReadExactly(64 * Sizes.OneKiB);
        var count = EndianUtilities.ToUInt16LittleEndian(table, 10);
        AssertAllBytesEqual(table.AsSpan(32 + (count * 32)), 0);
    }

    private static MemoryStream CreateParentDiskWithPattern(byte fillByte)
    {
        var parentStream = new MemoryStream();
        using var disk = Disk.InitializeDynamic(parentStream, Ownership.None, DiskCapacity, geometry: null, blockSize: DefaultBlockSize);

        var data = new byte[DefaultBlockSize];
        data.AsSpan().Fill(fillByte);

        for (var offset = 0L; offset < DiskCapacity; offset += DefaultBlockSize)
        {
            disk.Content.Position = offset;
            disk.Content.Write(data, 0, data.Length);
        }

        disk.Content.Flush();
        return parentStream;
    }

    private static MemoryStream CreateDifferencingDisk(MemoryStream parentStream)
    {
        var diffStream = new MemoryStream();
        using var parentImage = new DiskImageFile(parentStream, Ownership.None);
        using var _ = DiskImageFile.InitializeDifferencing(
            diffStream,
            Ownership.None,
            parentImage,
            parentAbsolutePath: @"C:\parent.vhdx",
            parentRelativePath: "parent.vhdx",
            parentModificationTimeUtc: DateTime.UtcNow);
        return diffStream;
    }

    private static Disk OpenDifferencingDisk(Stream parentStream, Stream diffStream)
    {
        var parentFile = new DiskImageFile(parentStream, Ownership.None);
        var diffFile = new DiskImageFile(diffStream, Ownership.None);
        return new Disk([diffFile, parentFile], Ownership.Dispose);
    }

    private static long GetBatOffset(Stream vhdxStream)
    {
        var batGuid = new Guid("2dc27766-f623-4200-9d64-115e9bfd4a08");
        vhdxStream.Position = 192 * Sizes.OneKiB;
        var table = vhdxStream.ReadExactly(64 * Sizes.OneKiB);
        var entryCount = EndianUtilities.ToUInt32LittleEndian(table, 8);
        for (var i = 0; i < entryCount; i++)
        {
            var entryOffset = 16 + i * 32;
            var guid = EndianUtilities.ToGuidLittleEndian(table, entryOffset);
            if (guid == batGuid)
            {
                return (long)EndianUtilities.ToUInt64LittleEndian(table, entryOffset + 16);
            }
        }

        throw new InvalidOperationException("BAT region not found in VHDX region table.");
    }

    private static void WriteRawBatEntry(Stream vhdxStream, long batOffset, int entryIndex, ulong raw)
    {
        var buf = new byte[8];
        EndianUtilities.WriteBytesLittleEndian(raw, buf, 0);
        vhdxStream.Position = batOffset + entryIndex * 8L;
        vhdxStream.Write(buf, 0, buf.Length);
    }

    private static void WriteBatEntry(Stream vhdxStream, long batOffset, int blockIndex, PayloadBlockStatus status, long fileOffsetMB)
        => WriteRawBatEntry(vhdxStream, batOffset, blockIndex, ((ulong)fileOffsetMB << 20) | ((ulong)status & 0x7UL));

    private static ulong ReadRawBatEntry(Stream vhdxStream, long batOffset, int entryIndex)
    {
        vhdxStream.Position = batOffset + entryIndex * 8L;
        return EndianUtilities.ToUInt64LittleEndian(vhdxStream.ReadExactly(8), 0);
    }

    private static PayloadBlockStatus ReadBatStatus(Stream vhdxStream, long batOffset, int blockIndex)
        => (PayloadBlockStatus)(ReadRawBatEntry(vhdxStream, batOffset, blockIndex) & 0x7UL);

    private static long ReadBatFileOffsetMB(Stream vhdxStream, long batOffset, int blockIndex)
        => (long)(ReadRawBatEntry(vhdxStream, batOffset, blockIndex) >> 20);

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

    private sealed class CountingStream(Stream source) : SubStream(source, 0, source.Length)
    {
        public long BytesRead { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = base.Read(buffer, offset, count);
            BytesRead += read;
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            var read = base.Read(buffer);
            BytesRead += read;
            return read;
        }
    }

    private sealed class NonZeroExtendingStream : Stream
    {
        private readonly MemoryStream _inner;
        private readonly byte _extensionFillByte;

        public NonZeroExtendingStream(byte[] initialBytes, byte extensionFillByte)
        {
            _inner = new MemoryStream();
            _inner.Write(initialBytes, 0, initialBytes.Length);
            _inner.Position = 0;
            _extensionFillByte = extensionFillByte;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public bool AsyncFlushCalled { get; private set; }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            AsyncFlushCalled = true;
            return base.FlushAsync(cancellationToken);
        }

        public bool FailFlush { get; set; }
        public bool FailAfterResize { get; set; }
        private long _end = long.MaxValue;
        private bool _returnedEof;

        public void StopReadingAt(long end)
        {
            _end = end;
            _returnedEof = false;
        }

        public override void Flush()
        {
            if (FailFlush)
            {
                FailFlush = false;
                throw new IOException("Injected flush failure");
            }

            _inner.Flush();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            // Bound the negative control even if the caller retries from the same sector.
            if (_returnedEof)
            {
                throw new InvalidOperationException("Retried after EOF");
            }

            if (Position >= _end)
            {
                _returnedEof = true;
                return 0;
            }

            return _inner.Read(buffer, offset, (int)Math.Min(count, _end - Position));
        }

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

        public override void SetLength(long value)
        {
            var oldLength = _inner.Length;
            _inner.SetLength(value);
            if (value > oldLength)
            {
                var savedPos = _inner.Position;
                var fill = new byte[(int)Math.Min(64 * Sizes.OneKiB, value - oldLength)];
                fill.AsSpan().Fill(_extensionFillByte);
                _inner.Position = oldLength;
                var remaining = value - oldLength;
                while (remaining > 0)
                {
                    var toWrite = (int)Math.Min(remaining, fill.Length);
                    _inner.Write(fill, 0, toWrite);
                    remaining -= toWrite;
                }

                _inner.Position = savedPos;
                if (FailAfterResize)
                {
                    FailAfterResize = false;
                    throw new IOException("Injected resize failure");
                }
            }
        }

        public long BytesWritten { get; private set; }
        public long FailAt { get; set; } = -1;
        public int PersistBytes { get; set; }
        public CancellationTokenSource? Cancel { get; set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (FailAt >= Position && FailAt - Position < count)
            {
                var prefix = (int)(FailAt - Position);
                FailAt = -1;
                _inner.Write(buffer, offset, Math.Min(prefix + PersistBytes, count));
                Cancel?.Cancel();
                Cancel?.Token.ThrowIfCancellationRequested();
                throw new IOException("Injected persistence failure");
            }

            _inner.Write(buffer, offset, count);
            BytesWritten += count;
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
}
