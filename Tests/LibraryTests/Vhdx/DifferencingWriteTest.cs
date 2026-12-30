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

    private static MemoryStream CreateParentDiskWithPattern(byte fillByte)
    {
        var parentStream = new MemoryStream();
        using var disk = Disk.InitializeDynamic(parentStream, Ownership.None, DiskCapacity, DefaultBlockSize);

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

    private static Disk OpenDifferencingDisk(MemoryStream parentStream, MemoryStream diffStream)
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

    private static void WriteBatEntry(Stream vhdxStream, long batOffset, int blockIndex, PayloadBlockStatus status, long fileOffsetMB)
    {
        var raw = ((ulong)fileOffsetMB << 20) | ((ulong)status & 0x7UL);
        var buf = new byte[8];
        EndianUtilities.WriteBytesLittleEndian(raw, buf, 0);
        vhdxStream.Position = batOffset + blockIndex * 8L;
        vhdxStream.Write(buf, 0, buf.Length);
    }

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
}
