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
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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

    [Fact]
    public void ReplayLogWritableRecoveryOrderingAndDurableFlushDispatch()
    {
        var rawFixture = CreateDirtyExpandableDynamicVhdxBytes(out var activeLogGuid, out var originalFileWriteGuid);

        // 1. Direct SparseStream: verify exact MS-VHDX 2.2.2 / 2.3.3 ordering and Flush(true) vs Flush().
        using (var recorded = new InstrumentedRecoverySparseStream(rawFixture))
        {
            using (var diskImage = new DiskImageFile(recorded, Ownership.None))
            {
                Assert.Equal(Guid.Empty, diskImage.Information.FirstHeader.LogGuid);
                Assert.Equal(Guid.Empty, diskImage.Information.SecondHeader.LogGuid);

                Assert.Equal(0, recorded.OrdinaryFlushCount);
                Assert.Equal(5, recorded.DurableFlushCount);

                // Expected recovery sequence during Initialize():
                // [0] Header write (new FileWriteGuid, active LogGuid preserved)
                // [1] Flush(true)
                // [2] Alternate header write (new FileWriteGuid, active LogGuid preserved)
                // [3] Flush(true)
                // [4..n-6] Replay writes + SetLength
                // [b3] Flush(true)
                // [b3+1] Header write (same new FileWriteGuid, LogGuid == Empty)
                // [b3+2] Flush(true)
                // [b3+3] Alternate header write (same new FileWriteGuid, LogGuid == Empty)
                // [b3+4] Flush(true)
                var events = recorded.Events;
                Assert.True(events.Count >= 10);

                Assert.Equal(RecordedOpKind.HeaderWrite, events[0].Kind);
                Assert.NotEqual(originalFileWriteGuid, events[0].HeaderFileWriteGuid);
                Assert.NotEqual(Guid.Empty, events[0].HeaderFileWriteGuid);
                Assert.Equal(activeLogGuid, events[0].HeaderLogGuid);
                var recoveryFileWriteGuid = events[0].HeaderFileWriteGuid;

                Assert.Equal(RecordedOpKind.FlushDurable, events[1].Kind);

                Assert.Equal(RecordedOpKind.HeaderWrite, events[2].Kind);
                Assert.NotEqual(events[0].Offset, events[2].Offset);
                Assert.Equal(recoveryFileWriteGuid, events[2].HeaderFileWriteGuid);
                Assert.Equal(activeLogGuid, events[2].HeaderLogGuid);

                Assert.Equal(RecordedOpKind.FlushDurable, events[3].Kind);

                var n = events.Count;
                for (var i = 4; i < n - 5; i++)
                {
                    Assert.True(events[i].Kind is RecordedOpKind.DataWrite or RecordedOpKind.SetLength);
                }

                Assert.Equal(RecordedOpKind.FlushDurable, events[n - 5].Kind);

                Assert.Equal(RecordedOpKind.HeaderWrite, events[n - 4].Kind);
                Assert.Equal(recoveryFileWriteGuid, events[n - 4].HeaderFileWriteGuid);
                Assert.Equal(Guid.Empty, events[n - 4].HeaderLogGuid);

                Assert.Equal(RecordedOpKind.FlushDurable, events[n - 3].Kind);

                Assert.Equal(RecordedOpKind.HeaderWrite, events[n - 2].Kind);
                Assert.NotEqual(events[n - 4].Offset, events[n - 2].Offset);
                Assert.Equal(recoveryFileWriteGuid, events[n - 2].HeaderFileWriteGuid);
                Assert.Equal(Guid.Empty, events[n - 2].HeaderLogGuid);

                Assert.Equal(RecordedOpKind.FlushDurable, events[n - 1].Kind);
            }
        }

        // 2. Forwarding through an intervening SparseStream wrapper (Synchronized wrapper): must not bypass or lose Flush(true).
        using (var inner = new InstrumentedRecoverySparseStream(rawFixture))
        using (var wrapped = SparseStream.Synchronized(inner, Ownership.None))
        {
            using (var _ = new DiskImageFile(wrapped, Ownership.None))
            {
            }

            Assert.Equal(5, inner.DurableFlushCount);
        }

        // 3. Plain System.IO.Stream compatibility fallback: receives parameterless Flush() at the same 5 barriers.
        using (var plain = new PlainFallbackRecordingStream(rawFixture))
        {
            using (var _ = new DiskImageFile(plain, Ownership.None))
            {
                Assert.Equal(5, plain.FlushCount);
            }
        }

        // 4. Real FileStream path (exercises FileStream.Flush(flushToDisk: true)).
        var tempPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}_replay.vhdx");
        try
        {
            File.WriteAllBytes(tempPath, rawFixture);
            using (var fs = new FileStream(tempPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            using (var disk = new Disk(fs, Ownership.None))
            {
                disk.Content.Position = 0;
                AssertAllBytesEqual(disk.Content.ReadExactly(4096), 0xE5);
            }

            using (var fs = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.Equal(Guid.Empty, ReadHeaderLogGuid(fs, 64 * Sizes.OneKiB));
                Assert.Equal(Guid.Empty, ReadHeaderLogGuid(fs, 128 * Sizes.OneKiB));
            }
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(0, true)]
    public void ReplayLogInjectedFailuresPreserveRecoveryOnIndependentReopen(int failOnDurableFlushNumber, bool failDuringReplayWrite)
    {
        var rawFixture = CreateDirtyExpandableDynamicVhdxBytes(out var activeLogGuid, out _);

        using var stream = new InstrumentedRecoverySparseStream(rawFixture)
        {
            FailOnDurableFlushNumber = failOnDurableFlushNumber,
            FailOnFirstNonHeaderWrite = failDuringReplayWrite
        };

        Assert.Throws<IOException>(() => new DiskImageFile(stream, Ownership.None));

        // Durable image (bytes as of the last completed Flush(true)) must still carry the active LogGuid
        // whenever failure happened before or during the first clean-header flush (#4).
        var durableSnapshot = stream.GetDurableSnapshot();
        using (var durableCheck = new MemoryStream(durableSnapshot, writable: false))
        {
            GetActiveHeaderAndLogLocation(durableCheck, out _, out _);
            var activeOffset = GetActiveHeaderAndLogLocation(durableCheck, out _, out _);
            Assert.Equal(activeLogGuid, ReadHeaderLogGuid(durableCheck, activeOffset));
        }

        // If failure happened before clearing LogGuid (flushes 1..3 or during replay write), even the live stream
        // must still retain the active LogGuid.
        if (failDuringReplayWrite || failOnDurableFlushNumber <= 3)
        {
            var liveCopy = stream.GetLiveSnapshot();
            using var liveCheck = new MemoryStream(liveCopy, writable: false);
            var liveActiveOffset = GetActiveHeaderAndLogLocation(liveCheck, out _, out _);
            Assert.Equal(activeLogGuid, ReadHeaderLogGuid(liveCheck, liveActiveOffset));
        }

        // Independent reopen from the durable snapshot must complete recovery cleanly and expose replayed payload.
        using (var recoveryMs = new MemoryStream())
        {
            recoveryMs.Write(durableSnapshot, 0, durableSnapshot.Length);
            using (var recoveredDisk = new Disk(recoveryMs, Ownership.None))
            {
                recoveredDisk.Content.Position = 0;
                AssertAllBytesEqual(recoveredDisk.Content.ReadExactly(4096), 0xE5);
                AssertAllBytesEqual(recoveredDisk.Content.ReadExactly(4096), 0x00);
            }

            Assert.Equal(Guid.Empty, ReadHeaderLogGuid(recoveryMs, 64 * Sizes.OneKiB));
            Assert.Equal(Guid.Empty, ReadHeaderLogGuid(recoveryMs, 128 * Sizes.OneKiB));
        }

        // Retry on the live bytes (clearing fault injection) must also open cleanly and expose valid data.
        stream.FailOnDurableFlushNumber = 0;
        stream.FailOnFirstNonHeaderWrite = false;
        using (var retriedDisk = new Disk(stream, Ownership.None))
        {
            retriedDisk.Content.Position = 0;
            AssertAllBytesEqual(retriedDisk.Content.ReadExactly(4096), 0xE5);
            AssertAllBytesEqual(retriedDisk.Content.ReadExactly(4096), 0x00);
        }
    }

    [Fact]
    public async Task ReplayLogExpandsFileViaLastFileOffsetAndAllocatesSubsequentBlocksAsync()
    {
        const int blockSize = (int)(2 * Sizes.OneMiB);
        var rawFixture = CreateDirtyExpandableDynamicVhdxBytes(out _, out _);
        Assert.Equal(4 * Sizes.OneMiB, rawFixture.Length);

        // 1. Read-only recovery: must not alter 4 MiB source, must extend snapshot to 6 MiB,
        //    and reads from unwritten extended sectors [4 KiB .. 2 MiB) must return deterministic zeroes
        //    even when caller supplies dirty non-zero buffers across byte[], Span<byte> and Memory<byte>.
        var roSource = (byte[])rawFixture.Clone();
        using (var roStream = new MemoryStream(roSource, writable: false))
        using (var roFile = new DiskImageFile(roStream, Ownership.None))
        using (var roDisk = new Disk([roFile], Ownership.None))
        {
            var dirtyArray = new byte[8192];
            dirtyArray.AsSpan().Fill(0xFF);
            roDisk.Content.Position = 0;
            Assert.Equal(8192, roDisk.Content.Read(dirtyArray, 0, dirtyArray.Length));
            AssertAllBytesEqual(dirtyArray.AsSpan(0, 4096), 0xE5);
            AssertAllBytesEqual(dirtyArray.AsSpan(4096, 4096), 0x00);

            var dirtySpanBuf = new byte[4096];
            dirtySpanBuf.AsSpan().Fill(0xEE);
            roDisk.Content.Position = blockSize - 4096;
            Assert.Equal(4096, roDisk.Content.Read(dirtySpanBuf.AsSpan()));
            AssertAllBytesEqual(dirtySpanBuf, 0x00);

            var dirtyAsyncBuf = new byte[4096];
            dirtyAsyncBuf.AsSpan().Fill(0xDD);
            roDisk.Content.Position = 16384;
            Assert.Equal(4096, await roDisk.Content.ReadAsync(dirtyAsyncBuf.AsMemory(), CancellationToken.None));
            AssertAllBytesEqual(dirtyAsyncBuf, 0x00);
        }

        Assert.Equal(4 * Sizes.OneMiB, roSource.Length);
        Assert.True(rawFixture.AsSpan().SequenceEqual(roSource));

        // 2. Writable recovery: expands backing stream to 6 MiB and initializes FreeSpaceTable post-replay
        //    so subsequent allocations for Block 1 land at >= 6 MiB without colliding with Block 0 at 4 MiB.
        using var rwStream = new MemoryStream();
        rwStream.Write(rawFixture, 0, rawFixture.Length);

        using (var rwDisk = new Disk(rwStream, Ownership.None))
        {
            Assert.Equal(6 * Sizes.OneMiB, rwStream.Length);

            var block1Patch = new byte[4096];
            block1Patch.AsSpan().Fill(0xF6);
            rwDisk.Content.Position = blockSize;
            rwDisk.Content.Write(block1Patch, 0, block1Patch.Length);
            rwDisk.Content.Flush();
        }

        Assert.Equal(8 * Sizes.OneMiB, rwStream.Length);
        var batOffset = GetBatOffset(rwStream);
        Assert.Equal(4 * Sizes.OneMiB, ReadBlockFileOffset(rwStream, batOffset, 0));
        Assert.Equal(6 * Sizes.OneMiB, ReadBlockFileOffset(rwStream, batOffset, 1));

        using (var reopened = new Disk(rwStream, Ownership.None))
        {
            reopened.Content.Position = 0;
            AssertAllBytesEqual(reopened.Content.ReadExactly(4096), 0xE5);
            AssertAllBytesEqual(reopened.Content.ReadExactly(4096), 0x00);

            reopened.Content.Position = blockSize;
            AssertAllBytesEqual(reopened.Content.ReadExactly(4096), 0xF6);
        }
    }

    [Fact]
    public void ReplayLogEmptyDescriptorSequenceExpandsToLastFileOffset()
    {
        byte[] rawBytes;
        using (var initMs = new MemoryStream())
        {
            using (var _ = Disk.InitializeDynamic(initMs, Ownership.None, 8 * Sizes.OneMiB))
            {
            }

            var activeHeaderOffset = GetActiveHeaderAndLogLocation(initMs, out var logOffset, out var logLength);
            var logGuid = Guid.NewGuid();
            var initialLen = (ulong)initMs.Length;
            var expandedLen = initialLen + (ulong)(2 * Sizes.OneMiB);

            var emptyExpandingEntry = BuildEmptyLogEntry(
                tail: 0,
                sequenceNumber: 1,
                logGuid: logGuid,
                flushedFileOffset: initialLen,
                lastFileOffset: expandedLen);

            WriteCircularLogBytes(initMs, logOffset, logLength, 0, emptyExpandingEntry);
            SetHeaderLogGuid(initMs, activeHeaderOffset, logGuid);
            rawBytes = initMs.ToArray();
        }

        var expectedExpandedLength = rawBytes.Length + 2 * Sizes.OneMiB;

        // Read-only open must succeed without modifying rawBytes.
        var roBytes = (byte[])rawBytes.Clone();
        using (var roMs = new MemoryStream(roBytes, writable: false))
        using (var roFile = new DiskImageFile(roMs, Ownership.None))
        using (var roDisk = new Disk([roFile], Ownership.None))
        {
            Assert.Equal(8 * Sizes.OneMiB, roDisk.Capacity);
        }

        Assert.True(rawBytes.AsSpan().SequenceEqual(roBytes));

        // Writable open must extend the stream to LastFileOffset even though DescriptorCount == 0.
        using var rwMs = new MemoryStream();
        rwMs.Write(rawBytes, 0, rawBytes.Length);
        using (var rwFile = new DiskImageFile(rwMs, Ownership.None))
        {
            Assert.Equal(expectedExpandedLength, rwMs.Length);
            Assert.Equal(Guid.Empty, rwFile.Information.FirstHeader.LogGuid);
            Assert.Equal(Guid.Empty, rwFile.Information.SecondHeader.LogGuid);
        }
    }

    [Fact]
    public void ReplayLogModifiesRegionTableAndUsesLogicalStream()
    {
        byte[] rawBytes;
        using (var initMs = new MemoryStream())
        {
            using (var disk = Disk.InitializeDynamic(initMs, Ownership.None, 8 * Sizes.OneMiB))
            {
                var sector = new byte[4096];
                sector.AsSpan().Fill(0x9A);
                disk.Content.Position = 0;
                disk.Content.Write(sector, 0, sector.Length);
                disk.Content.Flush();
            }

            // Capture the valid first 4 KiB sector of RegionTable 1 at 192 KiB.
            initMs.Position = 192 * Sizes.OneKiB;
            var validRegionSector = initMs.ReadExactly(4096);

            // Corrupt BOTH on-disk RegionTable 1 (192 KiB) and RegionTable 2 (256 KiB),
            // so opening can succeed ONLY if ReadRegionTable() reads the replayed _logicalStream.
            initMs.Position = 192 * Sizes.OneKiB;
            initMs.Write(new byte[4096], 0, 4096);
            initMs.Position = 256 * Sizes.OneKiB;
            initMs.Write(new byte[4096], 0, 4096);

            var activeHeaderOffset = GetActiveHeaderAndLogLocation(initMs, out var logOffset, out var logLength);
            var logGuid = Guid.NewGuid();
            var fileLen = (ulong)initMs.Length;

            var regionReplayEntry = BuildDataDescriptorLogEntry(
                tail: 0,
                sequenceNumber: 1,
                logGuid: logGuid,
                flushedFileOffset: fileLen,
                lastFileOffset: fileLen,
                targetFileOffset: (ulong)(192 * Sizes.OneKiB),
                sectorData: validRegionSector);

            WriteCircularLogBytes(initMs, logOffset, logLength, 0, regionReplayEntry);
            SetHeaderLogGuid(initMs, activeHeaderOffset, logGuid);
            rawBytes = initMs.ToArray();
        }

        // Read-only open (SnapshotStream _logicalStream, corrupt underlying _fileStream).
        var roBytes = (byte[])rawBytes.Clone();
        using (var roMs = new MemoryStream(roBytes, writable: false))
        using (var roFile = new DiskImageFile(roMs, Ownership.None))
        using (var roDisk = new Disk([roFile], Ownership.None))
        {
            roDisk.Content.Position = 0;
            AssertAllBytesEqual(roDisk.Content.ReadExactly(4096), 0x9A);
        }

        Assert.True(rawBytes.AsSpan().SequenceEqual(roBytes));

        // Writable open.
        using var rwMs = new MemoryStream();
        rwMs.Write(rawBytes, 0, rawBytes.Length);
        using (var rwDisk = new Disk(rwMs, Ownership.None))
        {
            rwDisk.Content.Position = 0;
            AssertAllBytesEqual(rwDisk.Content.ReadExactly(4096), 0x9A);
        }
    }

    [Theory]
    [InlineData(0UL, (uint)Sizes.OneMiB, true)]
    [InlineData((ulong)(512 * Sizes.OneKiB), (uint)Sizes.OneMiB, true)]
    [InlineData((ulong)(1536 * Sizes.OneKiB), (uint)Sizes.OneMiB, true)]
    [InlineData((ulong)Sizes.OneMiB, 0u, true)]
    [InlineData((ulong)Sizes.OneMiB, (uint)(512 * Sizes.OneKiB), true)]
    [InlineData((ulong)(64 * Sizes.OneMiB), (uint)Sizes.OneMiB, true)]
    [InlineData(0x8000000000000000UL, (uint)Sizes.OneMiB, true)]
    [InlineData((ulong)(512 * Sizes.OneKiB), (uint)Sizes.OneMiB, false)]
    public void InvalidLogConfigurationRejectedBeforeWritableModification(ulong badLogOffset, uint badLogLength, bool activeLog)
    {
        byte[] templateBytes;
        using (var initMs = new MemoryStream())
        {
            using (var _ = Disk.InitializeDynamic(initMs, Ownership.None, 8 * Sizes.OneMiB))
            {
            }

            var activeHeaderOffset = GetActiveHeaderAndLogLocation(initMs, out _, out _);
            SetHeaderLogGuid(
                initMs,
                activeHeaderOffset,
                activeLog ? Guid.NewGuid() : Guid.Empty,
                logLength: badLogLength,
                logOffset: badLogOffset);
            templateBytes = initMs.ToArray();
        }

        using var instrumented = new InstrumentedRecoverySparseStream(templateBytes);
        Assert.Throws<IOException>(() => new DiskImageFile(instrumented, Ownership.None));
        Assert.Empty(instrumented.Events);

        using var roStream = new MemoryStream(templateBytes, writable: false);
        Assert.Throws<IOException>(() => new DiskImageFile(roStream, Ownership.None));
    }

    [Fact]
    public void LogDescriptorOverlappingLogRegionRejectedBeforeWritableModification()
    {
        byte[] rawBytes;
        using (var initMs = new MemoryStream())
        {
            using (var _ = Disk.InitializeDynamic(initMs, Ownership.None, 8 * Sizes.OneMiB))
            {
            }

            var activeHeaderOffset = GetActiveHeaderAndLogLocation(initMs, out var logOffset, out var logLength);
            var logGuid = Guid.NewGuid();
            var fileLen = (ulong)initMs.Length;

            // Craft a log entry whose descriptor attempts to write inside the log region itself.
            var selfOverlappingEntry = BuildZeroDescriptorLogEntry(
                tail: 0,
                sequenceNumber: 1,
                logGuid: logGuid,
                flushedFileOffset: fileLen,
                lastFileOffset: fileLen,
                targetFileOffset: (ulong)logOffset,
                zeroLength: 4096);

            WriteCircularLogBytes(initMs, logOffset, logLength, 0, selfOverlappingEntry);
            SetHeaderLogGuid(initMs, activeHeaderOffset, logGuid);
            rawBytes = initMs.ToArray();
        }

        using var instrumented = new InstrumentedRecoverySparseStream(rawBytes);
        Assert.Throws<IOException>(() => new DiskImageFile(instrumented, Ownership.None));
        Assert.Empty(instrumented.Events);
    }

    private static byte[] CreateDirtyExpandableDynamicVhdxBytes(out Guid activeLogGuid, out Guid originalFileWriteGuid)
    {
        using var ms = new MemoryStream();
        using (var _ = Disk.InitializeDynamic(ms, Ownership.None, 8 * Sizes.OneMiB))
        {
        }

        // Empty dynamic VHDX is 4 MiB (headers + log + BAT + metadata, 0 blocks allocated).
        var initialLength = ms.Length;
        var expandedLength = initialLength + 2 * Sizes.OneMiB; // Allocate Block 0 at [4 MiB .. 6 MiB)
        var batOffset = GetBatOffset(ms);

        ms.Position = batOffset;
        var batSector = ms.ReadExactly(4096);
        var block0BatEntry = ((ulong)(initialLength / Sizes.OneMiB) << 20) | 6UL;
        EndianUtilities.WriteBytesLittleEndian(block0BatEntry, batSector, 0);

        var activeHeaderOffset = GetActiveHeaderAndLogLocation(ms, out var logOffset, out var logLength);
        ms.Position = activeHeaderOffset + 16;
        originalFileWriteGuid = new Guid(ms.ReadExactly(16));

        activeLogGuid = Guid.NewGuid();

        var entry1 = BuildDataDescriptorLogEntry(
            tail: 0,
            sequenceNumber: 1,
            logGuid: activeLogGuid,
            flushedFileOffset: (ulong)initialLength,
            lastFileOffset: (ulong)expandedLength,
            targetFileOffset: (ulong)batOffset,
            sectorData: batSector);

        var payloadFirstSector = new byte[4096];
        payloadFirstSector.AsSpan().Fill(0xE5);
        var entry2 = BuildDataDescriptorLogEntry(
            tail: 0,
            sequenceNumber: 2,
            logGuid: activeLogGuid,
            flushedFileOffset: (ulong)initialLength,
            lastFileOffset: (ulong)expandedLength,
            targetFileOffset: (ulong)initialLength,
            sectorData: payloadFirstSector);

        WriteCircularLogBytes(ms, logOffset, logLength, 0, entry1);
        WriteCircularLogBytes(ms, logOffset, logLength, 8192, entry2);

        // Synchronize both headers to the pre-crash active LogGuid state so inactive/active ordering is well-defined.
        SetHeaderLogGuid(ms, activeHeaderOffset, activeLogGuid);
        return ms.ToArray();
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

    internal enum RecordedOpKind
    {
        HeaderWrite,
        DataWrite,
        SetLength,
        FlushOrdinary,
        FlushDurable
    }

    internal readonly struct RecordedOp
    {
        public RecordedOp(RecordedOpKind kind, long offset, long length, Guid headerFileWriteGuid = default, Guid headerLogGuid = default)
        {
            Kind = kind;
            Offset = offset;
            Length = length;
            HeaderFileWriteGuid = headerFileWriteGuid;
            HeaderLogGuid = headerLogGuid;
        }

        public RecordedOpKind Kind { get; }
        public long Offset { get; }
        public long Length { get; }
        public Guid HeaderFileWriteGuid { get; }
        public Guid HeaderLogGuid { get; }
    }

    internal sealed class InstrumentedRecoverySparseStream : SparseStream
    {
        private readonly MemoryStream _live;
        private byte[] _durableSnapshot;

        public InstrumentedRecoverySparseStream(byte[] initialBytes)
        {
            _live = new MemoryStream();
            _live.Write(initialBytes, 0, initialBytes.Length);
            _live.Position = 0;
            _durableSnapshot = (byte[])initialBytes.Clone();
        }

        public List<RecordedOp> Events { get; } = [];
        public int OrdinaryFlushCount { get; private set; }
        public int DurableFlushCount { get; private set; }
        public int FailOnDurableFlushNumber { get; set; }
        public bool FailOnFirstNonHeaderWrite { get; set; }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => true;
        public override long Length => _live.Length;

        public override long Position
        {
            get => _live.Position;
            set => _live.Position = value;
        }

        public override IEnumerable<StreamExtent> Extents => [new StreamExtent(0, _live.Length)];

        public byte[] GetDurableSnapshot() => (byte[])_durableSnapshot.Clone();

        public byte[] GetLiveSnapshot() => _live.ToArray();

        public override void Flush()
        {
            OrdinaryFlushCount++;
            Events.Add(new RecordedOp(RecordedOpKind.FlushOrdinary, 0, 0));
            _live.Flush();
        }

        public override void Flush(bool flushToDisk)
        {
            if (!flushToDisk)
            {
                Flush();
                return;
            }

            DurableFlushCount++;
            Events.Add(new RecordedOp(RecordedOpKind.FlushDurable, 0, 0));
            if (FailOnDurableFlushNumber > 0 && DurableFlushCount == FailOnDurableFlushNumber)
            {
                throw new IOException($"Injected durable flush failure #{DurableFlushCount}");
            }

            _live.Flush();
            _durableSnapshot = _live.ToArray();
        }

        public override int Read(byte[] buffer, int offset, int count) => _live.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer)
        {
            var temp = new byte[buffer.Length];
            var read = _live.Read(temp, 0, temp.Length);
            temp.AsSpan(0, read).CopyTo(buffer);
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => _live.Seek(offset, origin);

        public override void SetLength(long value)
        {
            if (FailOnFirstNonHeaderWrite)
            {
                throw new IOException("Injected SetLength failure during replay");
            }

            Events.Add(new RecordedOp(RecordedOpKind.SetLength, 0, value));
            _live.SetLength(value);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            RecordAndValidateWrite(buffer.AsSpan(offset, count));
            _live.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            RecordAndValidateWrite(buffer);
            var temp = buffer.ToArray();
            _live.Write(temp, 0, temp.Length);
        }

        private void RecordAndValidateWrite(ReadOnlySpan<byte> data)
        {
            var pos = _live.Position;
            var isHeaderSlot = (pos == 64 * Sizes.OneKiB || pos == 128 * Sizes.OneKiB) && data.Length == 4096;
            if (isHeaderSlot)
            {
                var fileWriteGuid = EndianUtilities.ToGuidLittleEndian(data.Slice(16, 16));
                var logGuid = EndianUtilities.ToGuidLittleEndian(data.Slice(48, 16));
                Events.Add(new RecordedOp(RecordedOpKind.HeaderWrite, pos, data.Length, fileWriteGuid, logGuid));
            }
            else
            {
                if (FailOnFirstNonHeaderWrite)
                {
                    throw new IOException("Injected non-header write failure during replay");
                }

                Events.Add(new RecordedOp(RecordedOpKind.DataWrite, pos, data.Length));
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _live.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class PlainFallbackRecordingStream : Stream
    {
        private readonly MemoryStream _inner;

        public PlainFallbackRecordingStream(byte[] initialBytes)
        {
            _inner = new MemoryStream();
            _inner.Write(initialBytes, 0, initialBytes.Length);
            _inner.Position = 0;
        }

        public int FlushCount { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => true;
        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush()
        {
            FlushCount++;
            _inner.Flush();
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

        public override void SetLength(long value) => _inner.SetLength(value);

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
