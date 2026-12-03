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
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Iscsi;
using Xunit;
using FakeTarget = LibraryTests.Iscsi.ConnectionUnsolicitedPduTest.FakeTarget;

namespace LibraryTests.Iscsi;

/// <summary>
/// Reads and writes of more than one PDU or one sequence, against the in-process target of
/// <see cref="ConnectionUnsolicitedPduTest"/>: where a read ends (RFC 7143 11.7), how the data of a write is split
/// into PDUs the target accepts (13.12), and how much a disk stream moves per command.
/// </summary>
[Collection(nameof(ConnectionUnsolicitedPduTest))]
public sealed class ConnectionTransferTest : IDisposable
{
    private const int BlockSize = 512;

    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30); // only guards against hangs

    private readonly TimeSpan _originalKeepAliveInterval;

    public ConnectionTransferTest()
    {
        _originalKeepAliveInterval = Connection.KeepAliveInterval;
        Connection.KeepAliveInterval = Timeout.InfiniteTimeSpan;
    }

    public void Dispose()
    {
        Connection.KeepAliveInterval = _originalKeepAliveInterval;
    }

    /// <summary>
    /// A read of more than MaxBurstLength arrives in several Data-In sequences, each ending with the F bit. The
    /// command only ends at the Data-In with the status (S bit), or at a separate SCSI Response after the last one
    /// (11.7.1). It used to end at the first F bit: the read came back short and the rest of its PDUs were left for
    /// the next command ("DataSN mismatch").
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task ReadInSeveralSequencesIsReadToItsStatus(bool useAsync, bool statusInLastDataIn)
    {
        using var target = FakeTarget.Start();
        var session = target.Login();
        try
        {
            var expected = Pattern(4 * BlockSize);
            var responder = Respond(target, () =>
            {
                var command = target.ReadPdu();
                Assert.Equal(0x01, command[0] & 0x3F); // SCSI Command
                SendReadData(target, command, expected, sequenceLength: 2 * BlockSize, statusInLastDataIn);
            });

            var buffer = new byte[expected.Length];
            var read = useAsync
                ? session.ReadAsync(0, 0, 4, buffer, CancellationToken.None).AsTask()
                : Task.Run(() => session.Read(0, 0, 4, buffer));

            Assert.Equal(expected.Length, await Bounded(read));
            await Bounded(responder);
            Assert.Equal(expected, buffer);
            await AssertUsable(session, target);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>
    /// No PDU may carry more data than the target declared as its MaxRecvDataSegmentLength (13.12): neither the
    /// immediate data of the command (which used to be FirstBurstLength, 64 KB) nor a Data-Out PDU (which used to be
    /// all the R2T asked for, up to MaxBurstLength). A burst larger than that is sent as several Data-Out PDUs.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteIsSentInPdusTheTargetAccepts(bool useAsync)
    {
        const int targetMaxRecvDataSegmentLength = 8192;

        using var target = FakeTarget.Start();
        var session = target.Login($"MaxRecvDataSegmentLength={targetMaxRecvDataSegmentLength}\0");
        try
        {
            var data = Pattern(64 * BlockSize); // 32 KB: within FirstBurstLength, four times what one PDU may carry
            var received = Array.Empty<byte>();
            var responder = Respond(target, () =>
            {
                var command = target.ReadPdu(out var immediate);
                Assert.Equal(0x01, command[0] & 0x3F); // SCSI Command
                received = ReceiveWriteData(target, command, immediate, data.Length, targetMaxRecvDataSegmentLength);
            });

            var written = useAsync
                ? session.WriteAsync(0, 0, 64, BlockSize, data, CancellationToken.None).AsTask()
                : Task.Run(() => session.Write(0, 0, 64, BlockSize, data));

            await Bounded(responder);
            Assert.Equal(data.Length, await Bounded(written));
            Assert.Equal(data, received);
            await AssertUsable(session, target);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>
    /// A disk stream reads and writes up to the LUN's MAXIMUM TRANSFER LENGTH (Block Limits VPD page, SBC-3 6.6.4) in
    /// one command. It used to split reads at the target's MaxRecvDataSegmentLength (8 KB here, the RFC default; LIO
    /// declares 256 KB) and writes at FirstBurstLength (64 KB), each a round trip. The data of a write still goes in
    /// PDUs the target accepts, after an R2T.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiskStreamMovesUpToTheMaximumTransferLengthPerCommand(bool useAsync)
    {
        const int targetMaxRecvDataSegmentLength = 8192;
        const int maximumTransferLength = 1 << 20;

        using var target = FakeTarget.Start();
        var session = target.Login($"MaxRecvDataSegmentLength={targetMaxRecvDataSegmentLength}\0");
        try
        {
            using var stream = await OpenDiskStream(session, target, command =>
                target.Send(FakeTarget.DataIn(command, 0, 0, BlockLimitsPage(maximumTransferLength / BlockSize), final: true, withStatus: true)));

            var data = Pattern(maximumTransferLength);
            var responder = Respond(target, () =>
            {
                var command = target.ReadPdu();
                AssertCommand(command, 0x28, maximumTransferLength); // READ(10)
                SendReadData(target, command, data, sequenceLength: 256 * 1024);
            });
            var buffer = new byte[data.Length];
            var read = useAsync
                ? stream.ReadAsync(buffer, 0, buffer.Length)
                : Task.Run(() => stream.Read(buffer, 0, buffer.Length));
            Assert.Equal(data.Length, await Bounded(read));
            await Bounded(responder);
            Assert.Equal(data, buffer);

            var received = Array.Empty<byte>();
            responder = Respond(target, () =>
            {
                var command = target.ReadPdu(out var immediate);
                AssertCommand(command, 0x2A, maximumTransferLength); // WRITE(10)
                received = ReceiveWriteData(target, command, immediate, data.Length, targetMaxRecvDataSegmentLength);
            });
            stream.Position = 0;
            await Bounded(useAsync
                ? stream.WriteAsync(data, 0, data.Length)
                : Task.Run(() => stream.Write(data, 0, data.Length)));
            await Bounded(responder);
            Assert.Equal(data, received);
            Assert.False(target.HasPendingData(TimeSpan.FromMilliseconds(100)));
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>
    /// A LUN without a Block Limits page (CHECK CONDITION, or no limit in it) keeps the sizes from before: reads of
    /// the target's MaxRecvDataSegmentLength, writes of FirstBurstLength.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiskStreamWithoutBlockLimitsKeepsThePreviousSizes(bool pageMissing)
    {
        const int targetMaxRecvDataSegmentLength = 8192;
        const int firstBurstLength = 65536; // the default, which DiscUtils proposes and this target accepts

        using var target = FakeTarget.Start();
        var session = target.Login($"MaxRecvDataSegmentLength={targetMaxRecvDataSegmentLength}\0");
        try
        {
            using var stream = await OpenDiskStream(session, target, command => target.Send(pageMissing
                ? FakeTarget.CheckCondition(command, senseKey: 0x05, asc: 0x24, ascq: 0x00) // ILLEGAL REQUEST, INVALID FIELD IN CDB
                : FakeTarget.DataIn(command, 0, 0, BlockLimitsPage(0), final: true, withStatus: true)));

            var data = Pattern(2 * firstBurstLength);
            var responder = Respond(target, () =>
            {
                var command = target.ReadPdu();
                AssertCommand(command, 0x28, targetMaxRecvDataSegmentLength); // READ(10)
                SendReadData(target, command, data.AsSpan(0, targetMaxRecvDataSegmentLength).ToArray(), sequenceLength: targetMaxRecvDataSegmentLength);
            });
            var buffer = new byte[data.Length];
            Assert.Equal(targetMaxRecvDataSegmentLength, await Bounded(Task.Run(() => stream.Read(buffer, 0, buffer.Length))));
            await Bounded(responder);

            var received = new byte[data.Length];
            responder = Respond(target, () =>
            {
                for (var offset = 0; offset < data.Length; offset += firstBurstLength)
                {
                    var command = target.ReadPdu(out var immediate);
                    AssertCommand(command, 0x2A, firstBurstLength); // WRITE(10)
                    ReceiveWriteData(target, command, immediate, firstBurstLength, targetMaxRecvDataSegmentLength).CopyTo(received, offset);
                }
            });
            await Bounded(Task.Run(() => stream.Write(data, 0, data.Length)));
            await Bounded(responder);
            Assert.Equal(data, received);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>
    /// Opens a disk stream on LUN 0 (64 MB of 512 byte blocks), answering READ CAPACITY(16), and the Block Limits
    /// INQUIRY with <paramref name="answerBlockLimits"/>.
    /// </summary>
    private static async Task<DiskStream> OpenDiskStream(Session session, FakeTarget target, Action<byte[]> answerBlockLimits)
    {
        var open = Task.Run(() => new DiskStream(session, 0, FileAccess.ReadWrite));
        await Bounded(Respond(target, () =>
        {
            var command = target.ReadPdu();
            Assert.Equal(0x9E, command[32]); // READ CAPACITY(16)
            var capacity = new byte[32];
            BinaryPrimitives.WriteUInt64BigEndian(capacity, (64 << 20) / BlockSize - 1); // last LBA
            BinaryPrimitives.WriteUInt32BigEndian(capacity.AsSpan(8), BlockSize);
            target.Send(FakeTarget.DataIn(command, 0, 0, capacity, final: true, withStatus: true));

            command = target.ReadPdu();
            Assert.Equal(new byte[] { 0x12, 0x01, 0xB0 }, command.AsSpan(32, 3).ToArray()); // INQUIRY, EVPD, Block Limits
            answerBlockLimits(command);
        }));

        Assert.Same(open, await Task.WhenAny(open, Task.Delay(TestTimeout)));
        return await open;
    }

    private static byte[] BlockLimitsPage(uint maximumTransferBlocks)
    {
        var page = new byte[64];
        page[1] = 0xB0;
        page[3] = 0x3C; // page length
        BinaryPrimitives.WriteUInt32BigEndian(page.AsSpan(8), maximumTransferBlocks);
        return page;
    }

    /// <summary>Checks a SCSI Command PDU carries a READ(10) or WRITE(10) of <paramref name="bytes"/>.</summary>
    private static void AssertCommand(byte[] command, byte opcode, int bytes)
    {
        Assert.Equal(0x01, command[0] & 0x3F); // SCSI Command
        Assert.Equal(opcode, command[32]);
        Assert.Equal(bytes / BlockSize, BinaryPrimitives.ReadUInt16BigEndian(command.AsSpan(32 + 7))); // transfer length in blocks
        Assert.Equal((uint)bytes, ReadUInt32(command, 20)); // expected data transfer length
    }

    /// <summary>
    /// The target's side of a READ: sends <paramref name="data"/> in Data-In sequences of
    /// <paramref name="sequenceLength"/> bytes (one PDU each), each ending with F, and GOOD status in the last Data-In
    /// or in a SCSI Response after it.
    /// </summary>
    private static void SendReadData(FakeTarget target, byte[] command, byte[] data, int sequenceLength, bool statusInLastDataIn = true)
    {
        var dataSN = 0u;
        for (var offset = 0; offset < data.Length; offset += sequenceLength)
        {
            var length = Math.Min(sequenceLength, data.Length - offset);
            var last = offset + length == data.Length;
            target.Send(FakeTarget.DataIn(command, dataSN++, offset, data.AsSpan(offset, length), final: true, withStatus: last && statusInLastDataIn));
        }

        if (!statusInLastDataIn)
        {
            target.Respond(command, 0x21, ScsiStatus.Good);
        }
    }

    /// <summary>
    /// The target's side of a WRITE of <paramref name="length"/> bytes whose command PDU (with
    /// <paramref name="immediate"/> data) was just read: asks for the rest in one R2T, checks that no PDU carries more
    /// than <paramref name="maxDataSegmentLength"/> and that the Data-Out PDUs follow each other, and answers GOOD.
    /// </summary>
    /// <returns>The data that arrived.</returns>
    private static byte[] ReceiveWriteData(FakeTarget target, byte[] command, byte[] immediate, int length, int maxDataSegmentLength)
    {
        var received = new byte[length];
        Assert.InRange(immediate.Length, 1, maxDataSegmentLength);
        immediate.CopyTo(received, 0);

        var offset = immediate.Length;
        if (offset < length)
        {
            target.Send(FakeTarget.ReadyToTransfer(command, r2tSN: 0, ttt: 0x1234, offset, length - offset));
            for (var dataSN = 0u; offset < length; dataSN++)
            {
                var dataOut = target.ReadPdu(out var segment);
                Assert.Equal(0x05, dataOut[0] & 0x3F); // SCSI Data-Out
                Assert.InRange(segment.Length, 1, maxDataSegmentLength);
                Assert.Equal(0x1234u, ReadUInt32(dataOut, 20)); // TTT
                Assert.Equal(dataSN, ReadUInt32(dataOut, 36));
                Assert.Equal((uint)offset, ReadUInt32(dataOut, 40)); // buffer offset
                segment.CopyTo(received, offset);
                offset += segment.Length;
                Assert.Equal(offset == length, (dataOut[1] & 0x80) != 0); // F on the last PDU of the burst
            }
        }

        target.Respond(command, 0x21, ScsiStatus.Good);
        return received;
    }

    /// <summary>
    /// Runs the target's side of a test. If it fails, the initiator is cut off too, so the test reports the
    /// target's assertion instead of waiting for a response that never comes.
    /// </summary>
    private static Task Respond(FakeTarget target, Action respond) => Task.Run(() =>
    {
        try
        {
            respond();
        }
        catch
        {
            target.Disconnect();
            throw;
        }
    });

    private static async Task AssertUsable(Session session, FakeTarget target)
    {
        // The next command and its response: anything the command before it left unread would be taken for these.
        var command = session.ActiveConnection.SendAsync(new ScsiRawCommand(0, new byte[6]), default, default, CancellationToken.None).AsTask();
        target.RespondToCommand(ScsiStatus.Good);
        Assert.Equal(0, await Bounded(command));
    }

    private static async Task Bounded(Task task)
    {
        Assert.Same(task, await Task.WhenAny(task, Task.Delay(TestTimeout)));
        await task;
    }

    private static async Task<int> Bounded(Task<int> task)
    {
        await Bounded((Task)task);
        return await task;
    }

    private static byte[] Pattern(int length)
    {
        var data = new byte[length];
        for (var i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(i * 7 + (i >> 9));
        }

        return data;
    }

    private static uint ReadUInt32(byte[] buffer, int offset) => BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(offset));
}
