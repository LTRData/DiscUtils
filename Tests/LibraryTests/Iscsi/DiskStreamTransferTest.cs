//
// Copyright (c) 2026, DiscUtils contributors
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
using DiscUtils.Iscsi;
using DiscUtils.Streams;
using Xunit;

namespace LibraryTests.Iscsi;

/// <summary>
/// The content stream of an iSCSI disk (<see cref="Disk.Content"/> over <c>DiskStream</c>) against
/// <see cref="FakeDisk"/>: how reads and writes are cut into READ and WRITE commands by the LUN's MAXIMUM TRANSFER
/// LENGTH (or the fallback when it reports none), and how each command's data is then split by the negotiated
/// MaxBurstLength and MaxRecvDataSegmentLength, which <see cref="FakeTarget"/> enforces. Each scenario runs with the
/// synchronous and the asynchronous stream methods.
/// </summary>
[Collection(nameof(ConnectionUnsolicitedPduTest))]
public sealed class DiskStreamTransferTest : IDisposable
{
    private const byte Read10 = 0x28;
    private const byte Read16 = 0x88;
    private const byte Write10 = 0x2A;
    private const byte Write16 = 0x8A;

    private readonly TimeSpan _originalKeepAliveInterval;

    public DiskStreamTransferTest()
    {
        _originalKeepAliveInterval = Connection.KeepAliveInterval;
        Connection.KeepAliveInterval = Timeout.InfiniteTimeSpan;
    }

    public void Dispose()
    {
        Connection.KeepAliveInterval = _originalKeepAliveInterval;
    }

    /// <summary>
    /// A read or write larger than the LUN's MAXIMUM TRANSFER LENGTH becomes several commands of at most that many
    /// blocks, at consecutive LBAs, each with the matching expected data transfer length. Within a command, the data
    /// goes in several Data-In sequences, or after several R2Ts, of several PDUs each (MaxBurstLength 256 KiB, PDUs of
    /// 64 KiB), and the stream ends up with all of it and its position after it.
    /// </summary>
    [Theory]
    [InlineData(false, 512, 2560u)]
    [InlineData(true, 512, 2560u)]
    [InlineData(false, 4096, 128u)]
    [InlineData(true, 4096, 128u)]
    [InlineData(false, 4096, 1u)]
    [InlineData(true, 4096, 1u)]
    public async Task TransfersAreCutIntoCommandsOfTheLunsMaximumTransferLength(bool useAsync, int blockSize, uint limitBlocks)
    {
        var disk = new FakeDisk(blockSize, 1 << 16) { MaximumTransferLengthBlocks = limitBlocks };
        await WithDisk(new FakeTargetSettings { MaxRecvDataSegmentLength = 64 * 1024 }, disk, async (session, target) =>
        {
            Assert.Equal(256 * 1024, target.MaxBurstLength);
            var stream = session.OpenDisk(0).Content;

            var capacity = disk.BlockCount * blockSize;
            Assert.Equal(new StreamExtent(0, capacity), Assert.Single(stream.Extents));
            Assert.Equal(new StreamExtent(capacity - 1, 1), Assert.Single(stream.GetExtentsInRange(capacity - 1, 2)));
            Assert.Empty(stream.GetExtentsInRange(capacity, 1));
            Assert.Equal(0, stream.Position);

            var start = 3L * blockSize;
            var data = ConnectionTransferTest.Pattern(checked((int)(((3 * limitBlocks) + 5) * blockSize)));
            stream.Position = start;
            await Write(stream, data, useAsync);
            Assert.Equal(start + data.Length, stream.Position);
            AssertCommands(disk, Write10, start / blockSize, data.Length / blockSize, limitBlocks);
            AssertStored(disk, start, data);

            foreach (var write in disk.Transfers.Select(t => t.Write!))
            {
                var r2tBytes = write.Data.Length - write.ImmediateLength;
                Assert.Equal((r2tBytes + target.MaxBurstLength - 1) / target.MaxBurstLength, write.DataOutPdusPerR2T.Count);
                Assert.All(write.DataOutPdusPerR2T, pdus => Assert.InRange(pdus, 1, 4));
            }

            disk.Transfers.Clear();
            stream.Position = start;
            Assert.Equal(data, await ReadFully(stream, data.Length, useAsync));
            Assert.Equal(start + data.Length, stream.Position);
            AssertCommands(disk, Read10, start / blockSize, data.Length / blockSize, limitBlocks);
        });
    }

    /// <summary>
    /// DiscUtils proposes MaxBurstLength 8 MiB; the outcome is the smaller of that and the target's value (RFC 7143
    /// 13.13). It bounds Data-In sequences and R2Ts, not commands: a 4 MiB write is one command either way, sent after
    /// one R2T when the target accepts 8 MiB, or after 16 when it keeps 256 KiB.
    /// </summary>
    [Theory]
    [InlineData(false, 16 << 20, 8 << 20)]
    [InlineData(true, 16 << 20, 8 << 20)]
    [InlineData(false, 256 * 1024, 256 * 1024)]
    [InlineData(true, 256 * 1024, 256 * 1024)]
    public async Task MaxBurstLengthBoundsSequencesNotCommands(bool useAsync, int targetMaxBurstLength, int expectedMaxBurstLength)
    {
        var disk = new FakeDisk(512, 1 << 16) { MaximumTransferLengthBlocks = 8192 };
        await WithDisk(new FakeTargetSettings { MaxBurstLength = targetMaxBurstLength }, disk, async (session, target) =>
        {
            Assert.Equal("8388608", target.InitiatorKeys["MaxBurstLength"]);
            Assert.Equal(expectedMaxBurstLength, target.MaxBurstLength);
            Assert.Equal(expectedMaxBurstLength, session.MaxBurstLength);

            var stream = session.OpenDisk(0).Content;
            var data = ConnectionTransferTest.Pattern(4 << 20);
            await Write(stream, data, useAsync);
            var write = Assert.Single(disk.Transfers).Write!;
            Assert.Equal(65536, write.ImmediateLength);
            Assert.Equal(((4 << 20) - 65536 + expectedMaxBurstLength - 1) / expectedMaxBurstLength, write.DataOutPdusPerR2T.Count);

            disk.Transfers.Clear();
            stream.Position = 0;
            Assert.Equal(data, await ReadFully(stream, data.Length, useAsync));
            Assert.Single(disk.Transfers);
        });
    }

    /// <summary>
    /// FirstBurstLength must not exceed MaxBurstLength (13.14). A conforming target that answers DiscUtils' 8 MiB with
    /// 32 KiB proposes FirstBurstLength 32 KiB along with it (as <see cref="FakeTarget"/> does by default), DiscUtils
    /// answers by the result function, and the immediate data follows.
    /// </summary>
    [Fact]
    public async Task SmallerMaxBurstLengthComesWithASmallerFirstBurstLength()
    {
        var disk = new FakeDisk(512, 1 << 16);
        await WithDisk(new FakeTargetSettings { MaxBurstLength = 32768 }, disk, async (session, target) =>
        {
            Assert.Equal("32768", target.InitiatorAnswers["FirstBurstLength"]);
            Assert.Equal(32768, session.MaxBurstLength);
            Assert.Equal(32768, session.FirstBurstLength);

            var stream = session.OpenDisk(0).Content;
            await Write(stream, ConnectionTransferTest.Pattern(256 * 1024), useAsync: true);
            Assert.Equal(32768, disk.Transfers.Single().Write!.ImmediateLength);
        });
    }

    /// <summary>
    /// Interoperability policy, not conforming negotiation: a target that answers a MaxBurstLength below FirstBurstLength
    /// but leaves FirstBurstLength as it is breaks 13.14. DiscUtils does not check this integrity rule (an initiator
    /// may, 6.2) and logs in, but keeps its unsolicited data within MaxBurstLength as well as FirstBurstLength.
    /// </summary>
    [Fact]
    public async Task InteroperabilityPolicy_FirstBurstLengthLeftAboveMaxBurstLength()
    {
        var disk = new FakeDisk(512, 1 << 16);
        await WithDisk(new FakeTargetSettings { MaxBurstLength = 32768, LeaveFirstBurstLengthAboveMaxBurstLength = true }, disk, async (session, target) =>
        {
            Assert.Equal(65536, session.FirstBurstLength);
            Assert.Equal(32768, session.MaxBurstLength);

            var stream = session.OpenDisk(0).Content;
            await Write(stream, ConnectionTransferTest.Pattern(256 * 1024), useAsync: true);
            Assert.Equal(32768, disk.Transfers.Single().Write!.ImmediateLength);
        });
    }

    /// <summary>
    /// A READ or WRITE that the target completes with good status but without all its blocks (the second of two
    /// commands here) fails through <c>Disk.Content</c>, whether the target signals the residual or not, and even when
    /// every Data-Out PDU was sent. The position does not move for the failed call: a read keeps what the first command
    /// returned, a write stays where it started (the first command's blocks are on the disk, the failed one's not all).
    /// The connection stays usable, and repeating the call succeeds.
    /// </summary>
    [Theory]
    [InlineData(false, FakeShortTransfer.ReadHalfWithUnderflow)]
    [InlineData(true, FakeShortTransfer.ReadHalfWithUnderflow)]
    [InlineData(false, FakeShortTransfer.ReadHalfWithoutResidual)]
    [InlineData(true, FakeShortTransfer.ReadHalfWithoutResidual)]
    [InlineData(false, FakeShortTransfer.WriteAllThenUnderflow)]
    [InlineData(true, FakeShortTransfer.WriteAllThenUnderflow)]
    [InlineData(false, FakeShortTransfer.WriteHalfWithUnderflow)]
    [InlineData(true, FakeShortTransfer.WriteHalfWithUnderflow)]
    public async Task IncompleteBlockTransfersFailWithoutMovingThePosition(bool useAsync, FakeShortTransfer shortTransfer)
    {
        const int start = 64 * 512;
        const int length = 1024 * 512; // two commands of 512 blocks
        var disk = new FakeDisk(512, 1 << 16) { MaximumTransferLengthBlocks = 512, ShortTransferAt = 1, ShortTransfer = shortTransfer };
        await WithDisk(new FakeTargetSettings(), disk, async (session, target) =>
        {
            var stream = session.OpenDisk(0).Content;
            stream.Position = start;
            if (shortTransfer is FakeShortTransfer.ReadHalfWithUnderflow or FakeShortTransfer.ReadHalfWithoutResidual)
            {
                var buffer = new byte[length];
                Assert.Equal(length / 2, await Read(stream, buffer, useAsync));
                Assert.Equal(start + (length / 2), stream.Position);

                var error = await Assert.ThrowsAsync<IscsiException>(() => Read(stream, buffer, useAsync));
                Assert.Contains("not all of the blocks were read", error.Message);
                Assert.Equal(start + (length / 2), stream.Position);

                disk.ShortTransferAt = null;
                var rest = new byte[length / 2];
                Assert.Equal(length / 2, await Read(stream, rest, useAsync));
                Assert.Equal(Enumerable.Range((start + (length / 2)) / 512, 512).SelectMany(i => disk.ReadBlock(i)).ToArray(), rest);
                Assert.Equal(start + length, stream.Position);
            }
            else
            {
                var data = ConnectionTransferTest.Pattern(length);
                var error = await Assert.ThrowsAsync<IscsiException>(() => Write(stream, data, useAsync));
                Assert.Contains("not all of the blocks were written", error.Message);
                Assert.Equal(start, stream.Position);
                AssertStored(disk, start, data.AsSpan(0, length / 2).ToArray());
                Assert.All(disk.Transfers, t => Assert.Equal(512, t.Blocks));

                disk.ShortTransferAt = null;
                await Write(stream, data, useAsync);
                Assert.Equal(start + length, stream.Position);
                AssertStored(disk, start, data);
            }
        });
    }

    /// <summary>
    /// When the LUN reports no MAXIMUM TRANSFER LENGTH (it does not support the page, reports 0, or the page is not
    /// usable), commands carry the DiscUtils default of 256 KiB, whatever the iSCSI PDU and burst sizes: those used to
    /// be the command size.
    /// </summary>
    [Theory]
    [InlineData(false, 512, FakeBlockLimits.NotSupported)]
    [InlineData(true, 512, FakeBlockLimits.NotSupported)]
    [InlineData(false, 4096, FakeBlockLimits.NoLimitReported)]
    [InlineData(true, 4096, FakeBlockLimits.NoLimitReported)]
    [InlineData(false, 512, FakeBlockLimits.OtherPageCode)]
    [InlineData(true, 4096, FakeBlockLimits.PageLengthTooShort)]
    [InlineData(false, 4096, FakeBlockLimits.Truncated)]
    [InlineData(true, 512, FakeBlockLimits.OtherDeviceType)]
    public async Task WithoutAReportedLimitCommandsAre256KiB(bool useAsync, int blockSize, FakeBlockLimits blockLimits)
    {
        var disk = new FakeDisk(blockSize, 1 << 16) { BlockLimits = blockLimits };
        await WithDisk(new FakeTargetSettings { MaxRecvDataSegmentLength = 8192 }, disk, async (session, target) =>
        {
            var stream = session.OpenDisk(0).Content;
            var data = ConnectionTransferTest.Pattern(1 << 20);
            await Write(stream, data, useAsync);
            AssertCommands(disk, Write10, 0, data.Length / blockSize, (uint)(256 * 1024 / blockSize));
            AssertStored(disk, 0, data);

            disk.Transfers.Clear();
            stream.Position = 0;
            Assert.Equal(data, await ReadFully(stream, data.Length, useAsync));
            AssertCommands(disk, Read10, 0, data.Length / blockSize, (uint)(256 * 1024 / blockSize));
        });
    }

    /// <summary>
    /// A failure of the Block Limits INQUIRY other than an unsupported page (here NOT READY) says nothing about the
    /// limit, so it is reported instead of being taken as "no limit"; the session stays usable.
    /// </summary>
    [Fact]
    public async Task BlockLimitsQueryFailingOtherwiseIsReported()
    {
        var disk = new FakeDisk(512, 1 << 16) { BlockLimits = FakeBlockLimits.NotReady };
        await WithDisk(new FakeTargetSettings(), disk, (session, target) =>
        {
            var error = Assert.Throws<ScsiCommandException>(() => session.OpenDisk(0).Content);
            Assert.Equal(ScsiSenseKey.NotReady, error.GetSenseData().SenseKey);
            Assert.Equal(1L << 16, session.GetCapacity(0).LogicalBlockCount);
            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// A LUN limit above 16 MiB is capped there: a 20 MiB write is a 16 MiB and a 4 MiB command, both READ(10)/WRITE(10)
    /// (32768 blocks of 512 bytes is within their 65535).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LimitsAboveTheCapAreCapped(bool useAsync)
    {
        var disk = new FakeDisk(512, 1 << 17) { MaximumTransferLengthBlocks = 1 << 20 };
        await WithDisk(new FakeTargetSettings(), disk, async (session, target) =>
        {
            var stream = session.OpenDisk(0).Content;
            var data = ConnectionTransferTest.Pattern(20 << 20);
            await Write(stream, data, useAsync);
            Assert.Equal(new[] { 32768, 8192 }, disk.Transfers.Select(t => t.Blocks));
            Assert.All(disk.Transfers, t => Assert.Equal(Write10, t.OperationCode));
            AssertStored(disk, 0, data);

            disk.Transfers.Clear();
            stream.Position = 0;
            Assert.Equal(data, await ReadFully(stream, data.Length, useAsync));
            Assert.Equal(new[] { 32768, 8192 }, disk.Transfers.Select(t => t.Blocks));
        });
    }

    /// <summary>
    /// Blocks at or beyond LBA 2^32 can only be addressed with READ(16)/WRITE(16); a transfer that ends there uses them
    /// too, one below stays with READ(10)/WRITE(10). LUNs of more than 2 TiB (512-byte blocks) or 16 TiB (4096-byte
    /// blocks) have such LBAs.
    /// </summary>
    [Theory]
    [InlineData(false, 512)]
    [InlineData(true, 512)]
    [InlineData(false, 4096)]
    [InlineData(true, 4096)]
    public async Task LargeLbasUseSixteenByteCommands(bool useAsync, int blockSize)
    {
        const long blocks = (1L << 32) + 64;
        var disk = new FakeDisk(blockSize, blocks);
        await WithDisk(new FakeTargetSettings(), disk, async (session, target) =>
        {
            var stream = session.OpenDisk(0).Content;
            Assert.Equal(blocks * blockSize, stream.Length);

            foreach (var (lba, opcodeRead, opcodeWrite) in new[] { (100L, Read10, Write10), ((1L << 32) - 4, Read16, Write16), ((1L << 32) + 8, Read16, Write16) })
            {
                disk.Transfers.Clear();
                stream.Position = lba * blockSize;
                var expected = Enumerable.Range(0, 8).SelectMany(i => disk.ReadBlock(lba + i)).ToArray();
                Assert.Equal(expected, await ReadFully(stream, expected.Length, useAsync));
                var read = Assert.Single(disk.Transfers);
                Assert.Equal((opcodeRead, lba, 8), (read.OperationCode, read.LogicalBlockAddress, read.Blocks));

                disk.Transfers.Clear();
                var data = ConnectionTransferTest.Pattern(8 * blockSize);
                stream.Position = lba * blockSize;
                await Write(stream, data, useAsync);
                var write = Assert.Single(disk.Transfers);
                Assert.Equal((opcodeWrite, lba, 8), (write.OperationCode, write.LogicalBlockAddress, write.Blocks));
                AssertStored(disk, lba * blockSize, data);
            }
        });
    }

    /// <summary>
    /// The stream's end: a read there returns 0 without a command; a read across it returns only what is before it; a
    /// write across it fails before sending anything; the position follows what was transferred.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheEndOfTheStreamBoundsReadsAndWrites(bool useAsync)
    {
        var disk = new FakeDisk(512, 1024);
        await WithDisk(new FakeTargetSettings(), disk, async (session, target) =>
        {
            var stream = session.OpenDisk(0).Content;
            var buffer = new byte[64 * 1024];

            stream.Position = stream.Length;
            Assert.Equal(0, await Read(stream, buffer, useAsync));
            Assert.Equal(stream.Length, stream.Position);
            Assert.Empty(disk.Transfers);

            stream.Position = stream.Length - 4096;
            Assert.Equal(4096, await Read(stream, buffer, useAsync));
            Assert.Equal(stream.Length, stream.Position);
            Assert.Equal(Enumerable.Range(1016, 8).SelectMany(i => disk.ReadBlock(i)).ToArray(), buffer.AsSpan(0, 4096).ToArray());

            disk.Transfers.Clear();
            stream.Position = stream.Length - 4096;
            await Assert.ThrowsAsync<IOException>(() => Write(stream, new byte[8192], useAsync));
            Assert.Empty(disk.Transfers);
        });
    }

    private static async Task WithDisk(FakeTargetSettings settings, FakeDisk disk, Func<Session, FakeTarget, Task> test)
    {
        using var target = FakeTarget.Start();
        var session = target.Login(settings);
        var server = target.Run(() => disk.Serve(target));
        try
        {
            await test(session, target);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
            await ConnectionTransferTest.Bounded(server); // the target's own checks
        }
    }

    /// <summary>
    /// The commands of one transfer: <paramref name="opcode"/> each, at consecutive LBAs from
    /// <paramref name="firstBlock"/>, <paramref name="limitBlocks"/> blocks each except a shorter last one, covering
    /// <paramref name="totalBlocks"/>.
    /// </summary>
    private static void AssertCommands(FakeDisk disk, byte opcode, long firstBlock, long totalBlocks, uint limitBlocks)
    {
        var next = firstBlock;
        foreach (var transfer in disk.Transfers)
        {
            Assert.Equal(opcode, transfer.OperationCode);
            Assert.Equal(next, transfer.LogicalBlockAddress);
            var remaining = firstBlock + totalBlocks - next;
            Assert.Equal(Math.Min(remaining, limitBlocks), transfer.Blocks);
            next += transfer.Blocks;
        }

        Assert.Equal(firstBlock + totalBlocks, next);
    }

    private static void AssertStored(FakeDisk disk, long offset, byte[] data)
    {
        var firstBlock = offset / disk.BlockSize;
        var stored = Enumerable.Range(0, data.Length / disk.BlockSize).SelectMany(i => disk.ReadBlock(firstBlock + i)).ToArray();
        Assert.Equal(data, stored);
    }

    private static Task Write(SparseStream stream, byte[] data, bool useAsync)
    {
        if (useAsync)
        {
            return stream.WriteAsync(data.AsMemory(), CancellationToken.None).AsTask();
        }

        return Task.Run(() => stream.Write(data, 0, data.Length));
    }

    private static Task<int> Read(SparseStream stream, byte[] buffer, bool useAsync) => useAsync
        ? stream.ReadAsync(buffer.AsMemory(), CancellationToken.None).AsTask()
        : Task.Run(() => stream.Read(buffer, 0, buffer.Length));

    /// <summary>Reads <paramref name="length"/> bytes, as many calls as it takes: each returns at most one command.</summary>
    private static async Task<byte[]> ReadFully(SparseStream stream, int length, bool useAsync)
    {
        var data = new byte[length];
        var done = 0;
        while (done < length)
        {
            var chunk = new byte[length - done];
            var read = await Read(stream, chunk, useAsync);
            Assert.InRange(read, 1, chunk.Length);
            chunk.AsSpan(0, read).CopyTo(data.AsSpan(done));
            done += read;
        }

        return data;
    }
}
