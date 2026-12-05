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
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Iscsi;
using Xunit;

namespace LibraryTests.Iscsi;

/// <summary>
/// The data transfer of a SCSI command (RFC 7143 11.4, 11.7, 11.8, 13.12) against <see cref="FakeTarget"/>: reads in
/// one or several Data-In sequences, writes answering one or several R2Ts with one or several Data-Out PDUs each, the
/// limits each side declared, invalid R2Ts and Data-In, and a target that ends a command early or with an error. Each
/// scenario runs through both <see cref="Session.Read"/>/<see cref="Session.Write"/> and their asynchronous
/// counterparts, which share <c>CommandTransfer</c> but do their own I/O.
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
    /// A read arrives in one or several Data-In sequences (each ending with the F bit, here exactly MaxBurstLength
    /// bytes, so that a sequence count that is not reset at each F bit fails) of one or several PDUs. The command only
    /// ends at the Data-In with the status (S bit), or at a separate SCSI Response after the last one (11.7.1, 11.7.3).
    /// It used to end at the first F bit: the read came back short and the rest of its PDUs were left for the next
    /// command ("DataSN mismatch").
    /// </summary>
    [Theory]
    [InlineData(false, 1, 1, true)]
    [InlineData(false, 1, 1, false)]
    [InlineData(false, 3, 1, true)]
    [InlineData(false, 1, 3, false)]
    [InlineData(false, 3, 3, true)]
    [InlineData(false, 3, 3, false)]
    [InlineData(true, 1, 1, true)]
    [InlineData(true, 1, 1, false)]
    [InlineData(true, 3, 1, true)]
    [InlineData(true, 1, 3, false)]
    [InlineData(true, 3, 3, true)]
    [InlineData(true, 3, 3, false)]
    public async Task ReadIsReadToItsStatusWhateverItsSequences(bool useAsync, int sequences, int pdusPerSequence, bool statusInLastDataIn)
    {
        const int pduLength = 2 * BlockSize;

        using var target = FakeTarget.Start();
        var session = target.Login(new FakeTargetSettings { MaxBurstLength = pdusPerSequence * pduLength });
        try
        {
            Assert.Equal(pdusPerSequence * pduLength, target.MaxBurstLength);
            var expected = Pattern(sequences * pdusPerSequence * pduLength);
            var server = target.Run(() =>
            {
                var command = target.ReadCommand();
                Assert.Equal(expected.Length, command.ExpectedDataTransferLength);
                target.SendReadData(command, expected, segmentLength: pduLength, sequenceLength: pdusPerSequence * pduLength, statusInLastDataIn);
            });

            var buffer = new byte[expected.Length];
            Assert.Equal(expected.Length, await Bounded(Read(session, useAsync, 0, expected.Length / BlockSize, buffer)));
            await Bounded(server);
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
    /// A write is sent as the target asks: immediate data (up to FirstBurstLength and the target's
    /// MaxRecvDataSegmentLength), then for each R2T a sequence of Data-Out PDUs of at most the target's
    /// MaxRecvDataSegmentLength, numbered from DataSN 0 for every R2T, at consecutive offsets, with the F bit on the
    /// last one (11.7.1, 11.7.5, 11.8, 13.12). The asynchronous path used to number DataSN across R2Ts.
    /// </summary>
    [Theory]
    [InlineData(false, 1, 1, true)]
    [InlineData(false, 1, 3, true)]
    [InlineData(false, 3, 1, true)]
    [InlineData(false, 3, 3, true)]
    [InlineData(false, 3, 3, false)]
    [InlineData(true, 1, 1, true)]
    [InlineData(true, 1, 3, true)]
    [InlineData(true, 3, 1, true)]
    [InlineData(true, 3, 3, true)]
    [InlineData(true, 3, 3, false)]
    public async Task WriteAnswersEachR2TWithASequenceOfDataOutPdus(bool useAsync, int r2ts, int pdusPerR2T, bool immediateData)
    {
        const int targetMaxRecvDataSegmentLength = 4096;

        using var target = FakeTarget.Start();
        var session = target.Login(new FakeTargetSettings
        {
            MaxRecvDataSegmentLength = targetMaxRecvDataSegmentLength,
            Proposals = immediateData ? [] : ["ImmediateData=No"],
        });
        try
        {
            if (!immediateData)
            {
                // AND with No: the proposal decides, and DiscUtils gives the optional answer no (RFC 7143 6.2.2).
                Assert.False(target.InitiatorAnswers.ContainsKey("ImmediateData"));
                Assert.False(session.ImmediateData);
            }

            var r2tLength = pdusPerR2T * targetMaxRecvDataSegmentLength;
            var immediateLength = immediateData ? targetMaxRecvDataSegmentLength : 0;
            var data = Pattern(immediateLength + (r2ts * r2tLength));

            FakeWrite? received = null;
            var server = target.Run(() =>
            {
                var command = target.ReadCommand();
                Assert.Equal(data.Length, command.ExpectedDataTransferLength);
                Assert.Equal(immediateLength, command.ImmediateData.Length);
                received = target.ReceiveWriteData(command, r2tLength);
            });

            Assert.Equal(data.Length, await Bounded(Write(session, useAsync, 0, data)));
            await Bounded(server);
            Assert.NotNull(received);
            Assert.Equal(data, received.Data);
            Assert.Equal(r2ts, received.DataOutPdusPerR2T.Count);
            Assert.All(received.DataOutPdusPerR2T, pdus => Assert.Equal(pdusPerR2T, pdus));
            await AssertUsable(session, target);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>
    /// MaxRecvDataSegmentLength is declared by each receiver for itself (13.12). The target's small declaration limits
    /// the PDUs DiscUtils sends, and nothing else: DiscUtils still declares its own (larger) one and accepts Data-In
    /// PDUs up to it. DiscUtils used to overwrite its own declaration with the target's.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MaxRecvDataSegmentLengthIsDeclaredPerDirection(bool useAsync)
    {
        const int targetMaxRecvDataSegmentLength = 1024;
        const int dataInSegmentLength = 64 * 1024;

        using var target = FakeTarget.Start();
        var session = target.Login(new FakeTargetSettings { MaxRecvDataSegmentLength = targetMaxRecvDataSegmentLength });
        try
        {
            Assert.Equal("8388608", target.InitiatorKeys["MaxRecvDataSegmentLength"]);

            var expected = Pattern(2 * dataInSegmentLength);
            var server = target.Run(() =>
            {
                var command = target.ReadCommand();
                target.SendReadData(command, expected, segmentLength: dataInSegmentLength, sequenceLength: expected.Length, statusInLastDataIn: true);
            });

            var buffer = new byte[expected.Length];
            Assert.Equal(expected.Length, await Bounded(Read(session, useAsync, 0, expected.Length / BlockSize, buffer)));
            await Bounded(server);
            Assert.Equal(expected, buffer);

            await AssertWrittenInPdusOfAtMost(session, target, useAsync, targetMaxRecvDataSegmentLength, length: 8 * BlockSize);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>
    /// A target that declares no MaxRecvDataSegmentLength accepts 8192 bytes per PDU, the default (13.12), even when it
    /// sends TargetRecvDataSegmentLength: that is an iSER key (RFC 7145 6.4), which DiscUtils answers NotUnderstood
    /// and no longer proposes. DiscUtils used to keep its own 8 MiB declaration as the target's limit, and to take
    /// TargetRecvDataSegmentLength (which it proposed itself) instead.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task UndeclaredMaxRecvDataSegmentLengthMeans8192(bool useAsync, bool targetSendsIserKey)
    {
        using var target = FakeTarget.Start();
        var session = target.Login(new FakeTargetSettings
        {
            MaxRecvDataSegmentLength = null,
            Proposals = targetSendsIserKey ? ["TargetRecvDataSegmentLength=262144"] : [],
        });
        try
        {
            Assert.False(target.InitiatorKeys.ContainsKey("TargetRecvDataSegmentLength"));
            if (targetSendsIserKey)
            {
                Assert.Equal("NotUnderstood", target.InitiatorAnswers["TargetRecvDataSegmentLength"]);
            }

            await AssertWrittenInPdusOfAtMost(session, target, useAsync, FakeTarget.DefaultMaxRecvDataSegmentLength, length: 64 * 1024);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>The ways an R2T can be wrong (RFC 7143 11.8), each after the immediate data of a 16 KiB write.</summary>
    public enum BadR2T
    {
        /// <summary>Asks for data already sent (offset 0, the immediate data).</summary>
        OffsetNotNext,

        /// <summary>Skips data (DataSequenceInOrder=Yes).</summary>
        OffsetGap,

        /// <summary>Asks for no data (11.8.4).</summary>
        ZeroLength,

        /// <summary>Asks for more than MaxBurstLength (11.8.4), though not more than the command has left.</summary>
        LongerThanMaxBurstLength,

        /// <summary>Asks for more than the command has left (within MaxBurstLength): this used to send nothing,
        /// forever.</summary>
        BeyondTheData,

        /// <summary>Does not start at R2TSN 0 (11.8.2).</summary>
        WrongR2TSN,

        /// <summary>Carries the reserved Target Transfer Tag (11.8.5).</summary>
        ReservedTargetTransferTag,

        /// <summary>Belongs to another task.</summary>
        OtherTaskTag,

        /// <summary>Asks a read for data to write.</summary>
        ForARead,
    }

    /// <summary>
    /// An R2T outside what the command and the negotiated session allow (MaxBurstLength 8 KiB here) is a protocol error:
    /// the connection is faulted (it may be out of step), the command fails for the right reason instead of hanging,
    /// and the next command fails at once.
    /// </summary>
    [Theory]
    [InlineData(false, BadR2T.OffsetNotNext, "buffer offset 0, expected 4096")]
    [InlineData(false, BadR2T.OffsetGap, "buffer offset 4608, expected 4096")]
    [InlineData(false, BadR2T.ZeroLength, "for 0 bytes")]
    [InlineData(false, BadR2T.LongerThanMaxBurstLength, "must be from 1 to MaxBurstLength (8192)")]
    [InlineData(false, BadR2T.BeyondTheData, "beyond the 16384 bytes")]
    [InlineData(false, BadR2T.WrongR2TSN, "R2TSN 1, expected 0")]
    [InlineData(false, BadR2T.ReservedTargetTransferTag, "reserved Target Transfer Tag")]
    [InlineData(false, BadR2T.OtherTaskTag, "Initiator Task Tag")]
    [InlineData(false, BadR2T.ForARead, "no data left to send")]
    [InlineData(true, BadR2T.OffsetNotNext, "buffer offset 0, expected 4096")]
    [InlineData(true, BadR2T.OffsetGap, "buffer offset 4608, expected 4096")]
    [InlineData(true, BadR2T.ZeroLength, "for 0 bytes")]
    [InlineData(true, BadR2T.LongerThanMaxBurstLength, "must be from 1 to MaxBurstLength (8192)")]
    [InlineData(true, BadR2T.BeyondTheData, "beyond the 16384 bytes")]
    [InlineData(true, BadR2T.WrongR2TSN, "R2TSN 1, expected 0")]
    [InlineData(true, BadR2T.ReservedTargetTransferTag, "reserved Target Transfer Tag")]
    [InlineData(true, BadR2T.OtherTaskTag, "Initiator Task Tag")]
    [InlineData(true, BadR2T.ForARead, "no data left to send")]
    public async Task InvalidR2TFaultsTheConnection(bool useAsync, BadR2T bad, string reason)
    {
        using var target = FakeTarget.Start();
        var session = target.Login(new FakeTargetSettings { MaxRecvDataSegmentLength = 4096, MaxBurstLength = 8192 });
        try
        {
            Assert.Equal(8192, target.MaxBurstLength);
            var data = Pattern(16 * 1024);
            var server = target.Run(() =>
            {
                var command = target.ReadCommand();
                var next = command.ImmediateData.Length;
                Assert.Equal(bad == BadR2T.ForARead ? 0 : 4096, next);
                var header = command.Header;
                var r2t = bad switch
                {
                    BadR2T.OffsetNotNext => FakeTarget.ReadyToTransfer(header, 0, 0x10, 0, 4096),
                    BadR2T.OffsetGap => FakeTarget.ReadyToTransfer(header, 0, 0x10, next + BlockSize, 4096),
                    BadR2T.ZeroLength => FakeTarget.ReadyToTransfer(header, 0, 0x10, next, 0),
                    BadR2T.LongerThanMaxBurstLength => FakeTarget.ReadyToTransfer(header, 0, 0x10, next, 8192 + BlockSize),
                    BadR2T.BeyondTheData => FakeTarget.ReadyToTransfer(header, 0, 0x10, next, 4096 + BlockSize),
                    BadR2T.WrongR2TSN => FakeTarget.ReadyToTransfer(header, 1, 0x10, next, 4096),
                    BadR2T.ReservedTargetTransferTag => FakeTarget.ReadyToTransfer(header, 0, FakeTarget.Reserved, next, 4096),
                    BadR2T.OtherTaskTag => OtherTask(FakeTarget.ReadyToTransfer(header, 0, 0x10, next, 4096)),
                    BadR2T.ForARead => FakeTarget.ReadyToTransfer(header, 0, 0x10, 0, 4096),
                    _ => throw new ArgumentOutOfRangeException(nameof(bad)),
                };

                if (bad == BadR2T.BeyondTheData)
                {
                    // Two valid R2Ts first, so that the third, for more than the 4096 bytes left, fits MaxBurstLength.
                    target.Send(FakeTarget.ReadyToTransfer(header, 0, 0x10, next, 4096));
                    target.ReadPdu();
                    target.Send(FakeTarget.ReadyToTransfer(header, 1, 0x11, next + 4096, 4096));
                    target.ReadPdu();
                    r2t = FakeTarget.ReadyToTransfer(header, 2, 0x12, next + 8192, 4096 + BlockSize);
                }

                target.Send(r2t);
            });

            var transfer = bad == BadR2T.ForARead
                ? Read(session, useAsync, 0, data.Length / BlockSize, new byte[data.Length])
                : Write(session, useAsync, 0, data);
            await Bounded(server);
            var error = await Assert.ThrowsAsync<InvalidProtocolException>(() => Bounded(transfer));
            Assert.Contains("R2T", error.Message);
            Assert.Contains(reason, error.Message);
            AssertFaulted(session);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>The ways Data-In can be wrong (RFC 7143 11.7), on a 4 KiB read with MaxBurstLength 1 KiB.</summary>
    public enum BadDataIn
    {
        /// <summary>DataSN does not start at 0 (11.7.5).</summary>
        DataSNGap,

        /// <summary>Skips data (DataPDUInOrder=Yes, 11.7.6).</summary>
        OffsetGap,

        /// <summary>More data than the command expects, in sequences within MaxBurstLength.</summary>
        BeyondTheData,

        /// <summary>Two PDUs in a sequence that together exceed MaxBurstLength (11.7.1).</summary>
        SequenceLongerThanMaxBurstLength,

        /// <summary>The S bit without the F bit (11.7.3).</summary>
        StatusWithoutFinal,

        /// <summary>An error status, which needs a SCSI Response with sense data (11.7.3).</summary>
        ErrorStatus,

        /// <summary>Belongs to another task.</summary>
        OtherTaskTag,

        /// <summary>Data-In PDUs without data or status, without end. Legal one by one (11.7.7); DiscUtils gives up after
        /// 16 in a row, a resource-protection policy, so the error is not a protocol error.</summary>
        EmptyWithoutEnd,

        /// <summary>Data for a write.</summary>
        ForAWrite,
    }

    /// <summary>
    /// Data-In outside what the command and the negotiated session allow is a protocol error that faults the
    /// connection, for the right reason, instead of being copied wherever its buffer offset points or waited for
    /// forever.
    /// </summary>
    [Theory]
    [InlineData(false, BadDataIn.DataSNGap, "DataSN mismatch: received 1, expected 0")]
    [InlineData(false, BadDataIn.OffsetGap, "buffer offset 512, expected 0")]
    [InlineData(false, BadDataIn.BeyondTheData, "beyond the 4096 bytes")]
    [InlineData(false, BadDataIn.SequenceLongerThanMaxBurstLength, "sequence of more than MaxBurstLength (1024)")]
    [InlineData(false, BadDataIn.StatusWithoutFinal, "S bit but not the F bit")]
    [InlineData(false, BadDataIn.ErrorStatus, "status CheckCondition in a Data-In")]
    [InlineData(false, BadDataIn.OtherTaskTag, "Initiator Task Tag")]
    [InlineData(false, BadDataIn.EmptyWithoutEnd, "a DiscUtils limit")]
    [InlineData(false, BadDataIn.ForAWrite, "does not read data")]
    [InlineData(true, BadDataIn.DataSNGap, "DataSN mismatch: received 1, expected 0")]
    [InlineData(true, BadDataIn.OffsetGap, "buffer offset 512, expected 0")]
    [InlineData(true, BadDataIn.BeyondTheData, "beyond the 4096 bytes")]
    [InlineData(true, BadDataIn.SequenceLongerThanMaxBurstLength, "sequence of more than MaxBurstLength (1024)")]
    [InlineData(true, BadDataIn.StatusWithoutFinal, "S bit but not the F bit")]
    [InlineData(true, BadDataIn.ErrorStatus, "status CheckCondition in a Data-In")]
    [InlineData(true, BadDataIn.OtherTaskTag, "Initiator Task Tag")]
    [InlineData(true, BadDataIn.EmptyWithoutEnd, "a DiscUtils limit")]
    [InlineData(true, BadDataIn.ForAWrite, "does not read data")]
    public async Task InvalidDataInFaultsTheConnection(bool useAsync, BadDataIn bad, string reason)
    {
        using var target = FakeTarget.Start();
        var session = target.Login(new FakeTargetSettings { MaxBurstLength = 1024 });
        try
        {
            Assert.Equal(1024, target.MaxBurstLength);
            const int length = 8 * BlockSize;
            var data = Pattern(2 * length);
            var server = target.Run(() =>
            {
                var command = target.ReadCommand();
                var header = command.Header;
                switch (bad)
                {
                    case BadDataIn.DataSNGap:
                        target.Send(FakeTarget.DataIn(header, 1, 0, data.AsSpan(0, 1024), final: true, withStatus: false));
                        break;

                    case BadDataIn.OffsetGap:
                        target.Send(FakeTarget.DataIn(header, 0, BlockSize, data.AsSpan(0, 1024), final: true, withStatus: false));
                        break;

                    case BadDataIn.BeyondTheData:
                        for (var i = 0u; i < 4; i++)
                        {
                            target.Send(FakeTarget.DataIn(header, i, (int)i * 1024, data.AsSpan((int)i * 1024, 1024), final: true, withStatus: false));
                        }

                        target.Send(FakeTarget.DataIn(header, 4, length, data.AsSpan(length, BlockSize), final: true, withStatus: false));
                        break;

                    case BadDataIn.SequenceLongerThanMaxBurstLength:
                        target.Send(FakeTarget.DataIn(header, 0, 0, data.AsSpan(0, 768), final: false, withStatus: false));
                        target.Send(FakeTarget.DataIn(header, 1, 768, data.AsSpan(768, 768), final: true, withStatus: false));
                        break;

                    case BadDataIn.StatusWithoutFinal:
                        target.Send(FakeTarget.DataIn(header, 0, 0, data.AsSpan(0, 1024), final: false, withStatus: true));
                        break;

                    case BadDataIn.ErrorStatus:
                        target.Send(FakeTarget.DataIn(header, 0, 0, data.AsSpan(0, 1024), final: true, withStatus: true, ScsiStatus.CheckCondition));
                        break;

                    case BadDataIn.OtherTaskTag:
                        target.Send(OtherTask(FakeTarget.DataIn(header, 0, 0, data.AsSpan(0, 1024), final: true, withStatus: false)));
                        break;

                    case BadDataIn.EmptyWithoutEnd:
                        for (var i = 0u; i < 17; i++)
                        {
                            target.Send(FakeTarget.DataIn(header, i, 0, [], final: true, withStatus: false));
                        }

                        break;

                    case BadDataIn.ForAWrite:
                        target.Send(FakeTarget.DataIn(header, 0, 0, data.AsSpan(0, 1024), final: true, withStatus: false));
                        break;

                    default:
                        throw new ArgumentOutOfRangeException(nameof(bad));
                }
            });

            var transfer = bad == BadDataIn.ForAWrite
                ? Write(session, useAsync, 0, data.AsSpan(0, BlockSize).ToArray())
                : Read(session, useAsync, 0, length / BlockSize, new byte[length]);
            await Bounded(server);
            var error = await Assert.ThrowsAnyAsync<IscsiException>(() => Bounded(transfer));
            Assert.Equal(bad == BadDataIn.EmptyWithoutEnd ? typeof(IscsiException) : typeof(InvalidProtocolException), error.GetType());
            Assert.Contains(reason, error.Message);
            AssertFaulted(session);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>
    /// The status of a read can come in a SCSI Response after Data-In that had no status (11.7.3): tgt sends Data-In
    /// with stale data and then CHECK CONDITION with a UNIT ATTENTION (29h/00h) for the first command after a login.
    /// The command was not carried out, so it is sent once more (a new task: new Initiator Task Tag and CmdSN) and the
    /// data of the second attempt is returned; a second UNIT ATTENTION is reported. The connection stays usable.
    /// DiscUtils used to take the stale data as the result.
    /// </summary>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task ReadEndedByUnitAttentionIsSentOnceMore(bool useAsync, int unitAttentions)
    {
        using var target = FakeTarget.Start();
        var session = target.Login();
        try
        {
            var expected = Pattern(4 * BlockSize);
            var server = target.Run(() =>
            {
                var first = target.ReadCommand();
                target.Send(FakeTarget.DataIn(first.Header, 0, 0, new byte[expected.Length], final: true, withStatus: false));
                target.RespondCheckCondition(first, senseKey: 0x06, asc: 0x29, ascq: 0x00);

                var second = target.ReadCommand();
                Assert.Equal(first.Cdb.ToArray(), second.Cdb.ToArray());
                Assert.NotEqual(first.InitiatorTaskTag, second.InitiatorTaskTag);
                Assert.Equal(first.CommandSequenceNumber + 1, second.CommandSequenceNumber);
                if (unitAttentions == 1)
                {
                    target.SendReadData(second, expected, segmentLength: expected.Length, sequenceLength: expected.Length, statusInLastDataIn: true);
                }
                else
                {
                    target.RespondCheckCondition(second, senseKey: 0x06, asc: 0x29, ascq: 0x00);
                }
            });

            var buffer = new byte[expected.Length];
            var read = Read(session, useAsync, 0, expected.Length / BlockSize, buffer);
            if (unitAttentions == 1)
            {
                Assert.Equal(expected.Length, await Bounded(read));
                Assert.Equal(expected, buffer);
            }
            else
            {
                var error = await Assert.ThrowsAsync<ScsiCommandException>(() => Bounded(read));
                Assert.Equal(ScsiSenseKey.UnitAttention, error.GetSenseData().SenseKey);
            }

            await Bounded(server);
            await AssertUsable(session, target);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>
    /// A target may end a write before asking for all its data, with an error status, once the data it asked for has
    /// arrived (11.4.2): here a write-protected medium (DATA PROTECT, 27h/00h) right after the command, or after the
    /// first R2T. That is the command's result, not an unexpected PDU, and the connection stays usable.
    /// </summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    public async Task WriteEndedEarlyWithAnErrorReportsIt(bool useAsync, int r2tsBeforeTheError)
    {
        using var target = FakeTarget.Start();
        var session = target.Login(new FakeTargetSettings { MaxRecvDataSegmentLength = 4096 });
        try
        {
            var data = Pattern(32 * 1024);
            var server = target.Run(() =>
            {
                var command = target.ReadCommand();
                target.ReceiveWriteData(command, r2tLength: 4096, stopAfter: command.ImmediateData.Length + (r2tsBeforeTheError * 4096), respond: false);
                target.RespondCheckCondition(command, senseKey: 0x07, asc: 0x27, ascq: 0x00);
            });

            var error = await Assert.ThrowsAsync<ScsiCommandException>(() => Bounded(Write(session, useAsync, 0, data)));
            Assert.Equal(ScsiStatus.CheckCondition, error.Status);
            Assert.Equal(ScsiSenseKey.DataProtect, error.GetSenseData().SenseKey);
            await Bounded(server);
            await AssertUsable(session, target);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>
    /// A write ended early by a UNIT ATTENTION was not carried out, so it is sent once more, all of it, and succeeds.
    /// </summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    public async Task WriteEndedEarlyByUnitAttentionIsSentOnceMore(bool useAsync, int r2tsBeforeTheError)
    {
        using var target = FakeTarget.Start();
        var session = target.Login(new FakeTargetSettings { MaxRecvDataSegmentLength = 4096 });
        try
        {
            var data = Pattern(32 * 1024);
            FakeWrite? received = null;
            var server = target.Run(() =>
            {
                var first = target.ReadCommand();
                target.ReceiveWriteData(first, r2tLength: 4096, stopAfter: first.ImmediateData.Length + (r2tsBeforeTheError * 4096), respond: false);
                target.RespondCheckCondition(first, senseKey: 0x06, asc: 0x29, ascq: 0x00);

                var second = target.ReadCommand();
                Assert.NotEqual(first.InitiatorTaskTag, second.InitiatorTaskTag);
                received = target.ReceiveWriteData(second, r2tLength: 8192);
            });

            Assert.Equal(data.Length, await Bounded(Write(session, useAsync, 0, data)));
            await Bounded(server);
            Assert.NotNull(received);
            Assert.Equal(data, received.Data);
            await AssertUsable(session, target);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>
    /// GOOD status before all the data of a block write was asked for means only part of it was written, whether the
    /// target reports the residual underflow RFC 7143 requires for it (11.4.5.2) or not: an error, not a short count a
    /// caller writing whole blocks would misplace the rest after. The target has ended the command, so the connection
    /// stays usable. (Residuals as such are covered by <see cref="CommandCompletionTest"/>.)
    /// </summary>
    [Theory]
    [InlineData(false, 0, true)]
    [InlineData(false, 1, false)]
    [InlineData(true, 0, false)]
    [InlineData(true, 1, true)]
    public async Task WriteEndedEarlyWithGoodStatusIsAnError(bool useAsync, int r2tsBeforeTheStatus, bool withUnderflow)
    {
        using var target = FakeTarget.Start();
        var session = target.Login(new FakeTargetSettings { MaxRecvDataSegmentLength = 4096 });
        try
        {
            var data = Pattern(16 * 1024);
            var received = 4096 * (1 + r2tsBeforeTheStatus);
            var server = target.Run(() =>
            {
                var command = target.ReadCommand();
                target.ReceiveWriteData(command, r2tLength: 4096, stopAfter: received, respond: false);
                target.Respond(command.Header, 0x21, ScsiStatus.Good, withUnderflow ? FakeTarget.Underflow : (byte)0, withUnderflow ? (uint)(data.Length - received) : 0);
            });

            var error = await Assert.ThrowsAsync<IscsiException>(() => Bounded(Write(session, useAsync, 0, data)));
            Assert.Contains($"write of 16384 bytes with good status after receiving {received}", error.Message);
            await Bounded(server);
            await AssertUsable(session, target);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>
    /// A command with data both to and from the target would be bidirectional, which needs an AHS DiscUtils does not
    /// send (11.3.4): it is refused before anything is sent, and the connection stays usable.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BidirectionalCommandIsRefusedBeforeItIsSent(bool useAsync)
    {
        using var target = FakeTarget.Start();
        var session = target.Login();
        try
        {
            var command = new ScsiRawCommand(0, new byte[] { 0x3B, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
            if (useAsync)
            {
                await Assert.ThrowsAsync<NotSupportedException>(() => session.ActiveConnection.SendAsync(command, new byte[512], new byte[512], CancellationToken.None).AsTask());
            }
            else
            {
                Assert.Throws<NotSupportedException>(() => session.RawCommand(0, new byte[10], new byte[512], new byte[512]));
            }

            await AssertUsable(session, target);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>
    /// A NOP-In ping between two R2Ts of a write (a target may send one at any time) is answered, and the write goes on
    /// with the next R2T.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PingBetweenR2TsIsAnsweredAndTheWriteGoesOn(bool useAsync)
    {
        using var target = FakeTarget.Start();
        var session = target.Login(new FakeTargetSettings { MaxRecvDataSegmentLength = 4096 });
        try
        {
            var data = Pattern(12 * 1024);
            var received = new byte[data.Length];
            var server = target.Run(() =>
            {
                var command = target.ReadCommand();
                command.ImmediateData.CopyTo(received, 0);
                for (var r2tSN = 0u; r2tSN < 2; r2tSN++)
                {
                    var offset = 4096 * (int)(r2tSN + 1);
                    target.Send(FakeTarget.ReadyToTransfer(command.Header, r2tSN, 0x20 + r2tSN, offset, 4096));
                    var dataOut = target.ReadPdu(out var segment);
                    Assert.Equal(0x05, dataOut[0] & 0x3F);
                    Assert.Equal((uint)offset, FakeTarget.ReadUInt32(dataOut, 40));
                    segment.CopyTo(received, offset);

                    if (r2tSN == 0)
                    {
                        target.Send(FakeTarget.NopIn(itt: FakeTarget.Reserved, ttt: 0xBEEF, lun: 0));
                        var nopOut = target.ReadPdu();
                        Assert.Equal(0x00, nopOut[0] & 0x3F);
                        Assert.Equal(0xBEEFu, FakeTarget.ReadUInt32(nopOut, 20));
                    }
                }

                target.Respond(command.Header, 0x21, ScsiStatus.Good);
            });

            Assert.Equal(data.Length, await Bounded(Write(session, useAsync, 0, data)));
            await Bounded(server);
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
    /// Cancelling a write after its first R2T leaves the target expecting the rest: the command fails as cancelled and
    /// the connection is faulted, so that no later command takes this one's PDUs for its own.
    /// </summary>
    [Fact]
    public async Task CancellingAWriteBetweenR2TsFaultsTheConnection()
    {
        using var target = FakeTarget.Start();
        var session = target.Login(new FakeTargetSettings { MaxRecvDataSegmentLength = 4096 });
        try
        {
            using var cancel = new CancellationTokenSource();
            var server = target.Run(() =>
            {
                var command = target.ReadCommand();
                target.Send(FakeTarget.ReadyToTransfer(command.Header, 0, 0x30, 4096, 4096));
                target.ReadPdu(); // the Data-Out; no second R2T follows
                cancel.Cancel();
            });

            var write = session.WriteAsync(0, 0, 24, BlockSize, Pattern(12 * 1024), cancel.Token).AsTask();
            await Bounded(server);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Bounded(write));
            AssertFaulted(session);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>
    /// A SCSI Response with an iSCSI response other than Command Completed at Target (11.4.3) ends the command
    /// unsuccessfully; as the target has ended it, the connection stays usable.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TargetFailureResponseEndsTheCommand(bool useAsync)
    {
        using var target = FakeTarget.Start();
        var session = target.Login();
        try
        {
            var server = target.Run(() =>
            {
                var command = target.ReadCommand();
                var response = new byte[48];
                response[0] = 0x21;
                response[1] = 0x80;
                response[2] = 0x01; // Target Failure
                Array.Copy(command.Header, 16, response, 16, 4);
                Array.Copy(command.Header, 28, response, 24, 4);
                target.Send(response);
            });

            var error = await Assert.ThrowsAsync<IscsiException>(() => Bounded(Read(session, useAsync, 0, 1, new byte[BlockSize])));
            Assert.Contains("Target Failure", error.Message);
            await Bounded(server);
            await AssertUsable(session, target);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    private static async Task AssertWrittenInPdusOfAtMost(Session session, FakeTarget target, bool useAsync, int pduLength, int length)
    {
        Assert.Equal(pduLength, target.TargetMaxRecvDataSegmentLength); // what ReceiveWriteData enforces
        var data = Pattern(length);
        FakeWrite? received = null;
        var server = target.Run(() =>
        {
            var command = target.ReadCommand();
            Assert.Equal(Math.Min(length, pduLength), command.ImmediateData.Length);
            received = target.ReceiveWriteData(command, r2tLength: target.MaxBurstLength);
        });

        Assert.Equal(data.Length, await Bounded(Write(session, useAsync, 0, data)));
        await Bounded(server);
        Assert.NotNull(received);
        Assert.Equal(data, received.Data);
    }

    internal static Task<int> Read(Session session, bool useAsync, long block, int blocks, byte[] buffer) => useAsync
        ? session.ReadAsync(0, block, blocks, buffer, CancellationToken.None).AsTask()
        : Task.Run(() => session.Read(0, block, blocks, buffer));

    internal static Task<int> Write(Session session, bool useAsync, long block, byte[] data) => useAsync
        ? session.WriteAsync(0, block, data.Length / BlockSize, BlockSize, data, CancellationToken.None).AsTask()
        : Task.Run(() => session.Write(0, block, data.Length / BlockSize, BlockSize, data));

    /// <summary>The next command and its response work: a command before it left nothing unread.</summary>
    internal static async Task AssertUsable(Session session, FakeTarget target)
    {
        var command = session.ActiveConnection.SendAsync(new ScsiRawCommand(0, new byte[6]), default, default, CancellationToken.None).AsTask();
        target.RespondToCommand(ScsiStatus.Good);
        Assert.Equal(0, await Bounded(command));
    }

    /// <summary>The connection was faulted: the next command fails at once, without sending anything.</summary>
    internal static void AssertFaulted(Session session)
    {
        var command = Task.Run(() => session.ActiveConnection.Send(new ScsiRawCommand(0, new byte[6]), default, default));
        Assert.True(Task.WaitAny([command], TestTimeout) == 0, "The command was sent: the connection was not faulted");
        var error = Assert.IsAssignableFrom<IscsiException>(command.Exception?.InnerException);
        Assert.Contains("can no longer be used", error.Message);
    }

    internal static async Task Bounded(Task task)
    {
        Assert.Same(task, await Task.WhenAny(task, Task.Delay(TestTimeout)));
        await task;
    }

    internal static async Task<int> Bounded(Task<int> task)
    {
        await Bounded((Task)task);
        return await task;
    }

    /// <summary>The same PDU for an Initiator Task Tag no command has.</summary>
    private static byte[] OtherTask(byte[] pdu)
    {
        pdu[16] ^= 0x80;
        return pdu;
    }

    internal static byte[] Pattern(int length)
    {
        var data = new byte[length];
        for (var i = 0; i < data.Length; i++)
        {
            data[i] = (byte)((i * 7) + (i >> 9));
        }

        return data;
    }
}
