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
using System.IO;
using System.Threading;
using System.Threading.Tasks;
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
                disk.Content.Position = (long)b * blockSize;
                var readBuf = disk.Content.ReadExactly(blockSize);
                var expectedWritten = (byte)(0x10 * b);

                for (var i = 0; i < 4096; i++)
                {
                    Assert.Equal(expectedWritten, readBuf[i]);
                }

                for (var i = 4096; i < blockSize; i++)
                {
                    Assert.Equal(0x00, readBuf[i]);
                }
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
    public async Task PartialWriteToNotPresentBlockClearsDirtySectorBitmapSliceAsync()
    {
        const int blockSize = (int)(2 * Sizes.OneMiB);
        using var parentMs = CreateFilledDynamicParent(0x5A);
        using var diffMs = CreateDifferencingStream(parentMs);

        var batOffset = GetBatOffset(diffMs);
        var sbPos = MathUtilities.RoundUp(diffMs.Length, Sizes.OneMiB);
        var holePos = sbPos + Sizes.OneMiB;
        diffMs.SetLength(holePos + blockSize);

        // Simulate vhdmp.sys 1 MiB Sector Bitmap initialized with 0xFF and a dirty free payload block hole.
        var dirtySb = new byte[Sizes.OneMiB];
        dirtySb.AsSpan().Fill(0xFF);
        diffMs.Position = sbPos;
        diffMs.Write(dirtySb, 0, dirtySb.Length);

        var dirtyHole = new byte[blockSize];
        dirtyHole.AsSpan().Fill(0xCD);
        diffMs.Position = holePos;
        diffMs.Write(dirtyHole, 0, dirtyHole.Length);

        WriteRawBatEntry(diffMs, batOffset, 2048, ((ulong)(sbPos / Sizes.OneMiB) << 20) | 6UL);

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
        Assert.Equal(7UL, ReadRawBatEntry(diffMs, batOffset, 6) & 7UL);

        foreach (var b in new[] { 0, 6 })
        {
            diffMs.Position = sbPos + b * 512L;
            var sbSlice = diffMs.ReadExactly(512);
            Assert.Equal(0xFF, sbSlice[0]);
            for (var i = 1; i < 512; i++)
            {
                Assert.Equal(0x00, sbSlice[i]);
            }
        }

        using (var parentFile = new DiskImageFile(parentMs, Ownership.None))
        using (var diffFile = new DiskImageFile(diffMs, Ownership.None))
        using (var disk = new Disk([diffFile, parentFile], Ownership.None))
        {
            VerifyBlockRangePattern(disk.Content, 0, blockSize, 0, 4096, 0x77, 0x5A);
            VerifyBlockRangePattern(disk.Content, 6, blockSize, 0, 4096, 0x77, 0x5A);
        }
    }

    [Fact]
    public void FullBlockWriteToNotPresentBlockTransitionsDirectlyToFullyPresent()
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
    }

    [Fact]
    public async Task FullBlockWriteToPartiallyPresentBlockPromotesToFullyPresentAsync()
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

    private static void VerifyBlockRangePattern(Stream content, int blockIndex, int blockSize, int writtenStart, int writtenEnd, byte writtenByte, byte otherByte)
    {
        content.Position = (long)blockIndex * blockSize;
        var readBuf = content.ReadExactly(blockSize);
        for (var i = 0; i < blockSize; i++)
        {
            var expected = (i >= writtenStart && i < writtenEnd) ? writtenByte : otherByte;
            Assert.Equal(expected, readBuf[i]);
        }
    }
}
