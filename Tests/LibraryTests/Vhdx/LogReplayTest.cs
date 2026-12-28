//
// Copyright (c) 2017 Bianco Veigel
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
using DiscUtils.Internal;
using DiscUtils.Streams;
using DiscUtils.Vhdx;

namespace LibraryTests.Vhdx;

public class LogReplayTest
{
    private static readonly Guid BatRegionGuid = new("2DC27766-F623-4200-9D64-115E9BFD4A08");

    [Fact]
    public void ReplayLog()
    {
        using var vhdx = Helpers.Helpers.LoadTestDataFileFromGZipFile("Vhdx", "vhdx-log-replay.vhdx.gz");
        using var diskImage = new DiskImageFile(vhdx, Ownership.Dispose);
        using var disk = new Disk([diskImage], Ownership.Dispose);
        Assert.True(disk.IsPartitioned);
        Assert.Equal(2, disk.Partitions.Count);
    }

    [Fact]
    public void ReplayLogWritableClearsLogGuid()
    {
        using var vhdx = Helpers.Helpers.LoadTestDataFileFromGZipFile("Vhdx", "vhdx-log-replay.vhdx.gz");

        var preGuid1 = ReadHeaderLogGuid(vhdx, 64 * Sizes.OneKiB);
        var preGuid2 = ReadHeaderLogGuid(vhdx, 128 * Sizes.OneKiB);
        Assert.True(preGuid1 != Guid.Empty || preGuid2 != Guid.Empty);

        using (var diskImage = new DiskImageFile(vhdx, Ownership.None))
        {
            Assert.Equal(Guid.Empty, diskImage.Information.FirstHeader.LogGuid);
            Assert.Equal(Guid.Empty, diskImage.Information.SecondHeader.LogGuid);
        }

        Assert.Equal(Guid.Empty, ReadHeaderLogGuid(vhdx, 64 * Sizes.OneKiB));
        Assert.Equal(Guid.Empty, ReadHeaderLogGuid(vhdx, 128 * Sizes.OneKiB));

        using (var diskImage = new DiskImageFile(vhdx, Ownership.None))
        using (var disk = new Disk([diskImage], Ownership.None))
        {
            Assert.True(disk.IsPartitioned);
            Assert.Equal(2, disk.Partitions.Count);
        }
    }

    [Fact]
    public void ReplayLogReadOnlyDoesNotModifyStream()
    {
        byte[] rawBytes;
        using (var vhdx = Helpers.Helpers.LoadTestDataFileFromGZipFile("Vhdx", "vhdx-log-replay.vhdx.gz"))
        using (var tmp = new MemoryStream())
        {
            vhdx.CopyTo(tmp);
            rawBytes = tmp.ToArray();
        }

        var originalBytes = (byte[])rawBytes.Clone();

        using (var readOnlyStream = new MemoryStream(rawBytes, writable: false))
        using (var diskImage = new DiskImageFile(readOnlyStream, Ownership.None))
        using (var disk = new Disk([diskImage], Ownership.None))
        {
            var activeEntries = diskImage.Information.ActiveLogSequence.ToArray();
            Assert.Equal(2, activeEntries.Length);
            Assert.Equal(80117443871106390L, activeEntries[0].SequenceNumber);
            Assert.Equal(80117443871106391L, activeEntries[1].SequenceNumber);
            Assert.Equal(20480, activeEntries[1].Tail);

            Assert.True(disk.IsPartitioned);
            Assert.Equal(2, disk.Partitions.Count);
        }

        Assert.True(originalBytes.AsSpan().SequenceEqual(rawBytes));
    }

    [Fact]
    public void ActiveLogSequenceExcludesObsoleteEntriesPrecedingTail()
    {
        const int blockSize = (int)(2 * Sizes.OneMiB);
        using var ms = new MemoryStream();
        using (var disk = Disk.InitializeDynamic(ms, Ownership.None, 8 * Sizes.OneMiB))
        {
            var block0 = new byte[4096];
            block0.AsSpan().Fill(0xAA);
            disk.Content.Position = 0;
            disk.Content.Write(block0, 0, block0.Length);

            var block1 = new byte[4096];
            block1.AsSpan().Fill(0x22);
            disk.Content.Position = blockSize;
            disk.Content.Write(block1, 0, block1.Length);
            disk.Content.Flush();
        }

        var batOffset = GetBatOffset(ms);
        var block0FileOffset = ReadBlockFileOffset(ms, batOffset, 0);
        var block1FileOffset = ReadBlockFileOffset(ms, batOffset, 1);
        var activeHeaderOffset = GetActiveHeaderAndLogLocation(ms, out var logOffset, out var logLength);
        var logGuid = Guid.NewGuid();
        var fileLen = (ulong)ms.Length;

        // Entry at 0 (Seq=10, Tail=0): obsolete entry that zeroes Block 0's first 4 KiB.
        // If erroneously replayed, Block 0 would read back 0x00 instead of its persisted 0xAA.
        var obsoleteEntry = BuildZeroDescriptorLogEntry(
            tail: 0,
            sequenceNumber: 10,
            logGuid: logGuid,
            flushedFileOffset: fileLen,
            lastFileOffset: fileLen,
            targetFileOffset: (ulong)block0FileOffset,
            zeroLength: 4096);

        // Entry at 4096 (Seq=11, Tail=0): active tail entry writing 0xBB to Block 1's first 4 KiB.
        var block1NewSector = new byte[4096];
        block1NewSector.AsSpan().Fill(0xBB);
        var activeTailEntry = BuildDataDescriptorLogEntry(
            tail: 0,
            sequenceNumber: 11,
            logGuid: logGuid,
            flushedFileOffset: fileLen,
            lastFileOffset: fileLen,
            targetFileOffset: (ulong)block1FileOffset,
            sectorData: block1NewSector);

        // Entry at 12288 (Seq=12, Tail=4096): active head entry advancing Tail to 4096 and writing 0xCC to Block 1 + 4096.
        var block1SecondSector = new byte[4096];
        block1SecondSector.AsSpan().Fill(0xCC);
        var activeHeadEntry = BuildDataDescriptorLogEntry(
            tail: 4096,
            sequenceNumber: 12,
            logGuid: logGuid,
            flushedFileOffset: fileLen,
            lastFileOffset: fileLen,
            targetFileOffset: (ulong)(block1FileOffset + 4096),
            sectorData: block1SecondSector);

        WriteCircularLogBytes(ms, logOffset, logLength, 0, obsoleteEntry);
        WriteCircularLogBytes(ms, logOffset, logLength, 4096, activeTailEntry);
        WriteCircularLogBytes(ms, logOffset, logLength, 12288, activeHeadEntry);
        SetHeaderLogGuid(ms, activeHeaderOffset, logGuid);

        using (var disk = new Disk(ms, Ownership.None))
        {
            disk.Content.Position = 0;
            AssertAllBytesEqual(disk.Content.ReadExactly(4096), 0xAA);

            disk.Content.Position = blockSize;
            AssertAllBytesEqual(disk.Content.ReadExactly(4096), 0xBB);
            AssertAllBytesEqual(disk.Content.ReadExactly(4096), 0xCC);
        }
    }

    [Fact]
    public void ActiveLogSequenceHandlesCircularWraparoundAcrossLogEnd()
    {
        using var ms = new MemoryStream();
        using (var disk = Disk.InitializeDynamic(ms, Ownership.None, 8 * Sizes.OneMiB))
        {
            var initial = new byte[4096];
            initial.AsSpan().Fill(0x11);
            disk.Content.Position = 0;
            disk.Content.Write(initial, 0, initial.Length);
            disk.Content.Flush();
        }

        var batOffset = GetBatOffset(ms);
        var block0FileOffset = ReadBlockFileOffset(ms, batOffset, 0);
        var activeHeaderOffset = GetActiveHeaderAndLogLocation(ms, out var logOffset, out var logLength);
        var logGuid = Guid.NewGuid();
        var fileLen = (ulong)ms.Length;

        // Place an 8 KiB entry at logLength - 4096 so its 4 KiB header sector is at the end of the log
        // and its 4 KiB data sector wraps around to log-relative offset 0.
        var tailOffset = (uint)(logLength - 4096);
        var sectorA = new byte[4096];
        sectorA.AsSpan().Fill(0xD1);
        var wrappedTailEntry = BuildDataDescriptorLogEntry(
            tail: tailOffset,
            sequenceNumber: 20,
            logGuid: logGuid,
            flushedFileOffset: fileLen,
            lastFileOffset: fileLen,
            targetFileOffset: (ulong)block0FileOffset,
            sectorData: sectorA);

        // Next entry at log-relative offset 4096 (Seq=21, Tail=logLength-4096).
        var sectorB = new byte[4096];
        sectorB.AsSpan().Fill(0xD2);
        var wrappedHeadEntry = BuildDataDescriptorLogEntry(
            tail: tailOffset,
            sequenceNumber: 21,
            logGuid: logGuid,
            flushedFileOffset: fileLen,
            lastFileOffset: fileLen,
            targetFileOffset: (ulong)(block0FileOffset + 4096),
            sectorData: sectorB);

        // Stale older entry from the same LogGuid at offset 12288 that must be ignored.
        var staleOldEntry = BuildZeroDescriptorLogEntry(
            tail: 12288,
            sequenceNumber: 5,
            logGuid: logGuid,
            flushedFileOffset: fileLen,
            lastFileOffset: fileLen,
            targetFileOffset: (ulong)block0FileOffset,
            zeroLength: 4096);

        WriteCircularLogBytes(ms, logOffset, logLength, tailOffset, wrappedTailEntry);
        WriteCircularLogBytes(ms, logOffset, logLength, 4096, wrappedHeadEntry);
        WriteCircularLogBytes(ms, logOffset, logLength, 12288, staleOldEntry);
        SetHeaderLogGuid(ms, activeHeaderOffset, logGuid);

        using (var disk = new Disk(ms, Ownership.None))
        {
            disk.Content.Position = 0;
            AssertAllBytesEqual(disk.Content.ReadExactly(4096), 0xD1);
            AssertAllBytesEqual(disk.Content.ReadExactly(4096), 0xD2);
        }
    }

    [Fact]
    public void RegionTableFallbackToSecondCopy()
    {
        using var ms = new MemoryStream();
        using (var disk = Disk.InitializeDynamic(ms, Ownership.None, 8 * Sizes.OneMiB))
        {
            var sector = new byte[512];
            sector.AsSpan().Fill(0x3C);
            disk.Content.Position = 0;
            disk.Content.Write(sector, 0, sector.Length);
            disk.Content.Flush();
        }

        // Corrupt RegionTable 1 checksum at 192 KiB + 4; open should fall back to RegionTable 2 at 256 KiB.
        ms.Position = 192 * Sizes.OneKiB + 4;
        ms.WriteByte(0xFF);
        ms.WriteByte(0xFF);

        using (var disk = new Disk(ms, Ownership.None))
        {
            disk.Content.Position = 0;
            AssertAllBytesEqual(disk.Content.ReadExactly(512), 0x3C);
        }

        // Corrupt RegionTable 2 checksum at 256 KiB + 4 as well; open must now fail.
        ms.Position = 256 * Sizes.OneKiB + 4;
        ms.WriteByte(0xFF);
        ms.WriteByte(0xFF);

        Assert.Throws<IOException>(() => new DiskImageFile(ms, Ownership.None));
    }

    internal static Guid ReadHeaderLogGuid(Stream stream, long headerOffset)
    {
        stream.Position = headerOffset + 48;
        return new Guid(stream.ReadExactly(16));
    }

    internal static long GetBatOffset(Stream vhdxStream)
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

    internal static long ReadBlockFileOffset(Stream vhdxStream, long batOffset, int entryIndex)
    {
        vhdxStream.Position = batOffset + entryIndex * 8L;
        var entry = EndianUtilities.ToUInt64LittleEndian(vhdxStream.ReadExactly(8), 0);
        return (long)((entry >> 20) & 0xFFFFFFFFFFFUL) * Sizes.OneMiB;
    }

    internal static void AssertAllBytesEqual(ReadOnlySpan<byte> actual, byte expected)
    {
        for (var i = 0; i < actual.Length; i++)
        {
            if (actual[i] != expected)
            {
                Assert.Equal(expected, actual[i]);
            }
        }
    }

    internal static long GetActiveHeaderAndLogLocation(Stream stream, out long logOffset, out uint logLength)
    {
        stream.Position = 64 * Sizes.OneKiB + 8;
        var seq1 = EndianUtilities.ToUInt64LittleEndian(stream.ReadExactly(8), 0);

        stream.Position = 128 * Sizes.OneKiB + 8;
        var seq2 = EndianUtilities.ToUInt64LittleEndian(stream.ReadExactly(8), 0);

        var activeOffset = seq2 > seq1 ? 128 * Sizes.OneKiB : 64 * Sizes.OneKiB;
        stream.Position = activeOffset + 68;
        var locBytes = stream.ReadExactly(12);
        logLength = EndianUtilities.ToUInt32LittleEndian(locBytes, 0);
        logOffset = (long)EndianUtilities.ToUInt64LittleEndian(locBytes, 4);
        return activeOffset;
    }

    internal static void SetHeaderLogGuid(Stream stream, long headerOffset, Guid logGuid, uint? logLength = null, ulong? logOffset = null)
    {
        stream.Position = headerOffset;
        var headerBytes = stream.ReadExactly(4096);
        EndianUtilities.WriteBytesLittleEndian(logGuid, headerBytes, 48);
        if (logLength.HasValue)
        {
            EndianUtilities.WriteBytesLittleEndian(logLength.Value, headerBytes, 68);
        }

        if (logOffset.HasValue)
        {
            EndianUtilities.WriteBytesLittleEndian(logOffset.Value, headerBytes, 72);
        }

        EndianUtilities.WriteBytesLittleEndian(0u, headerBytes, 4);
        var crc = Crc32LittleEndian.Compute(Crc32Algorithm.Castagnoli, headerBytes, 0, 4096);
        EndianUtilities.WriteBytesLittleEndian(crc, headerBytes, 4);

        stream.Position = headerOffset;
        stream.Write(headerBytes, 0, headerBytes.Length);
    }

    internal static void WriteCircularLogBytes(Stream stream, long logOffset, uint logLength, uint relativeOffset, byte[] entryBytes)
    {
        var remaining = entryBytes.Length;
        var srcOffset = 0;
        var curRel = (long)(relativeOffset % logLength);

        while (remaining > 0)
        {
            var chunk = (int)Math.Min(remaining, logLength - curRel);
            stream.Position = logOffset + curRel;
            stream.Write(entryBytes, srcOffset, chunk);
            srcOffset += chunk;
            remaining -= chunk;
            curRel = 0;
        }
    }

    internal static byte[] BuildEmptyLogEntry(
        uint tail,
        ulong sequenceNumber,
        Guid logGuid,
        ulong flushedFileOffset,
        ulong lastFileOffset)
    {
        var entry = new byte[4096];
        WriteLogEntryHeader(entry, 4096, tail, sequenceNumber, 0, logGuid, flushedFileOffset, lastFileOffset);
        FinalizeLogEntryChecksum(entry);
        return entry;
    }

    internal static byte[] BuildZeroDescriptorLogEntry(
        uint tail,
        ulong sequenceNumber,
        Guid logGuid,
        ulong flushedFileOffset,
        ulong lastFileOffset,
        ulong targetFileOffset,
        ulong zeroLength)
    {
        var entry = new byte[4096];
        WriteLogEntryHeader(entry, 4096, tail, sequenceNumber, 1, logGuid, flushedFileOffset, lastFileOffset);

        EndianUtilities.WriteBytesLittleEndian(0x6F72657Au, entry, 64);
        EndianUtilities.WriteBytesLittleEndian(zeroLength, entry, 64 + 8);
        EndianUtilities.WriteBytesLittleEndian(targetFileOffset, entry, 64 + 16);
        EndianUtilities.WriteBytesLittleEndian(sequenceNumber, entry, 64 + 24);

        FinalizeLogEntryChecksum(entry);
        return entry;
    }

    internal static byte[] BuildDataDescriptorLogEntry(
        uint tail,
        ulong sequenceNumber,
        Guid logGuid,
        ulong flushedFileOffset,
        ulong lastFileOffset,
        ulong targetFileOffset,
        byte[] sectorData)
    {
        if (sectorData.Length != 4096)
        {
            throw new ArgumentException("Data descriptor payload must be 4096 bytes.", nameof(sectorData));
        }

        var entry = new byte[8192];
        WriteLogEntryHeader(entry, 8192, tail, sequenceNumber, 1, logGuid, flushedFileOffset, lastFileOffset);

        var trailing = EndianUtilities.ToUInt32LittleEndian(sectorData, 4092);
        var leading = EndianUtilities.ToUInt64LittleEndian(sectorData, 0);

        EndianUtilities.WriteBytesLittleEndian(0x63736564u, entry, 64);
        EndianUtilities.WriteBytesLittleEndian(trailing, entry, 64 + 4);
        EndianUtilities.WriteBytesLittleEndian(leading, entry, 64 + 8);
        EndianUtilities.WriteBytesLittleEndian(targetFileOffset, entry, 64 + 16);
        EndianUtilities.WriteBytesLittleEndian(sequenceNumber, entry, 64 + 24);

        // Data sector at offset 4096
        EndianUtilities.WriteBytesLittleEndian(0x61746164u, entry, 4096);
        EndianUtilities.WriteBytesLittleEndian((uint)((sequenceNumber >> 32) & 0xFFFFFFFF), entry, 4096 + 4);
        System.Buffer.BlockCopy(sectorData, 8, entry, 4096 + 8, 4084);
        EndianUtilities.WriteBytesLittleEndian((uint)(sequenceNumber & 0xFFFFFFFF), entry, 4096 + 4092);

        FinalizeLogEntryChecksum(entry);
        return entry;
    }

    private static void WriteLogEntryHeader(
        byte[] buffer,
        uint entryLength,
        uint tail,
        ulong sequenceNumber,
        uint descriptorCount,
        Guid logGuid,
        ulong flushedFileOffset,
        ulong lastFileOffset)
    {
        EndianUtilities.WriteBytesLittleEndian(0x65676F6Cu, buffer, 0);
        EndianUtilities.WriteBytesLittleEndian(0u, buffer, 4);
        EndianUtilities.WriteBytesLittleEndian(entryLength, buffer, 8);
        EndianUtilities.WriteBytesLittleEndian(tail, buffer, 12);
        EndianUtilities.WriteBytesLittleEndian(sequenceNumber, buffer, 16);
        EndianUtilities.WriteBytesLittleEndian(descriptorCount, buffer, 24);
        EndianUtilities.WriteBytesLittleEndian(0u, buffer, 28);
        EndianUtilities.WriteBytesLittleEndian(logGuid, buffer, 32);
        EndianUtilities.WriteBytesLittleEndian(flushedFileOffset, buffer, 48);
        EndianUtilities.WriteBytesLittleEndian(lastFileOffset, buffer, 56);
    }

    private static void FinalizeLogEntryChecksum(byte[] entry)
    {
        EndianUtilities.WriteBytesLittleEndian(0u, entry, 4);
        var crc = Crc32LittleEndian.Compute(Crc32Algorithm.Castagnoli, entry, 0, entry.Length);
        EndianUtilities.WriteBytesLittleEndian(crc, entry, 4);
    }
}
