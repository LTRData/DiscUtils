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
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Iscsi;
using Xunit;
using static LibraryTests.Iscsi.ConnectionTransferTest;

namespace LibraryTests.Iscsi;

/// <summary>
/// How a command ends (RFC 7143 11.4.5, 11.4.7, 11.7.3, 7.7) against <see cref="FakeTarget"/>: the residual a target
/// reports with good status, in a SCSI Response or in the Data-In with the status, for generic commands (which may
/// legitimately transfer less, as INQUIRY does) and for block reads and writes (which must transfer everything); and
/// the sense data of CHECK CONDITION, missing, malformed, or in formats DiscUtils does or does not interpret. Each
/// outcome is one of: a result, a failed command on a connection that stays usable, or a format error that terminates
/// the connection. Each scenario runs sync and async.
/// </summary>
[Collection(nameof(ConnectionUnsolicitedPduTest))]
public sealed class CommandCompletionTest : IDisposable
{
    private const int GenericLength = 255; // INQUIRY's allocation length below
    private const int GenericShort = 36;   // a standard INQUIRY data length
    private const int BlockLength = 8 * 512;
    private const int BlockShort = 4 * 512;

    private readonly TimeSpan _originalKeepAliveInterval;

    public CommandCompletionTest()
    {
        _originalKeepAliveInterval = Connection.KeepAliveInterval;
        Connection.KeepAliveInterval = Timeout.InfiniteTimeSpan;
    }

    public void Dispose()
    {
        Connection.KeepAliveInterval = _originalKeepAliveInterval;
    }

    /// <summary>How a read ends with good status.</summary>
    public enum ReadEnd
    {
        /// <summary>All the data, no residual.</summary>
        Complete,

        /// <summary>Less data, with the matching residual underflow (11.4.5.2): a legitimate short transfer.</summary>
        ShortWithUnderflow,

        /// <summary>Less data without the underflow RFC 7143 requires: tolerated for generic commands (7.10).</summary>
        ShortWithoutResidual,

        /// <summary>All the data, with a residual overflow: the target had more.</summary>
        CompleteWithOverflow,

        /// <summary>An underflow claiming more data than was received: a format error.</summary>
        UnderflowTooSmallForTheData,

        /// <summary>An underflow claiming less data than was received: a format error.</summary>
        UnderflowTooLargeForTheData,

        /// <summary>The U bit with a Residual Count of 0, which would mean no residual: a format error.</summary>
        UnderflowOfZero,

        /// <summary>The O bit with a Residual Count of 0: a format error.</summary>
        OverflowOfZero,

        /// <summary>An underflow larger than the command: a format error.</summary>
        UnderflowBeyondTheCommand,

        /// <summary>An overflow although not all the data came: a format error.</summary>
        OverflowWithShortData,

        /// <summary>Both the O and the U bit: a format error (11.4.1).</summary>
        OverflowAndUnderflow,
    }

    public static IEnumerable<object[]> ReadEnds() =>
        from ReadEnd end in Enum.GetValues(typeof(ReadEnd))
        from block in new[] { false, true }
        from statusInDataIn in new[] { false, true }
        from useAsync in new[] { false, true }
        select new object[] { end, block, statusInDataIn, useAsync };

    /// <summary>
    /// A read ended with good status, the status and residual coming in the last Data-In (S bit) or in a SCSI Response.
    /// A generic read (INQUIRY, 255 bytes) returns what the target presented: fewer bytes are legitimate. A block read
    /// (8 blocks, the read <c>Disk.Content</c> uses) must get all of them without a residual, or it fails without
    /// breaking the connection. A residual that
    /// contradicts the data is a format error, which terminates the connection (7.7). DiscUtils used to ignore
    /// residuals and return whatever arrived.
    /// </summary>
    [Theory]
    [MemberData(nameof(ReadEnds))]
    public async Task ReadEndingWithGoodStatus(ReadEnd end, bool block, bool statusInDataIn, bool useAsync)
    {
        using var target = FakeTarget.Start();
        var session = target.Login();
        try
        {
            var length = block ? BlockLength : GenericLength;
            var shortLength = block ? BlockShort : GenericShort;
            var (sent, flags, residual) = end switch
            {
                ReadEnd.Complete => (length, (byte)0, 0u),
                ReadEnd.ShortWithUnderflow => (shortLength, FakeTarget.Underflow, (uint)(length - shortLength)),
                ReadEnd.ShortWithoutResidual => (shortLength, (byte)0, 0u),
                ReadEnd.CompleteWithOverflow => (length, FakeTarget.Overflow, 100u),
                ReadEnd.UnderflowTooSmallForTheData => (shortLength, FakeTarget.Underflow, (uint)(length - shortLength - 1)),
                ReadEnd.UnderflowTooLargeForTheData => (shortLength, FakeTarget.Underflow, (uint)(length - shortLength + 1)),
                ReadEnd.UnderflowOfZero => (length, FakeTarget.Underflow, 0u),
                ReadEnd.OverflowOfZero => (length, FakeTarget.Overflow, 0u),
                ReadEnd.UnderflowBeyondTheCommand => (0, FakeTarget.Underflow, (uint)(length + 1)),
                ReadEnd.OverflowWithShortData => (shortLength, FakeTarget.Overflow, 10u),
                ReadEnd.OverflowAndUnderflow => (length, (byte)(FakeTarget.Overflow | FakeTarget.Underflow), 1u),
                _ => throw new ArgumentOutOfRangeException(nameof(end)),
            };

            var data = Pattern(length);
            var server = target.Run(() =>
            {
                var command = target.ReadCommand();
                Assert.Equal(length, command.ExpectedDataTransferLength);
                if (sent > 0)
                {
                    target.Send(FakeTarget.DataIn(command.Header, 0, 0, data.AsSpan(0, sent), final: true, withStatus: statusInDataIn, residualFlags: statusInDataIn ? flags : (byte)0, residualCount: statusInDataIn ? residual : 0));
                }
                else if (statusInDataIn)
                {
                    target.Send(FakeTarget.DataIn(command.Header, 0, 0, [], final: true, withStatus: true, residualFlags: flags, residualCount: residual));
                }

                if (!statusInDataIn)
                {
                    target.Respond(command.Header, 0x21, ScsiStatus.Good, flags, residual);
                }
            });

            var buffer = new byte[length];
            var read = block
                ? BlockRead(session, useAsync, length / 512, buffer)
                : GenericRead(session, useAsync, buffer);
            await Bounded(server);

            switch (end)
            {
                case ReadEnd.Complete:
                case ReadEnd.ShortWithUnderflow or ReadEnd.ShortWithoutResidual or ReadEnd.CompleteWithOverflow when !block:
                    Assert.Equal(sent, await Bounded(read));
                    Assert.Equal(data.AsSpan(0, sent).ToArray(), buffer.AsSpan(0, sent).ToArray());
                    await AssertUsable(session, target);
                    break;

                case ReadEnd.ShortWithUnderflow or ReadEnd.ShortWithoutResidual or ReadEnd.CompleteWithOverflow:
                    var incomplete = await Assert.ThrowsAsync<IscsiException>(() => Bounded(read));
                    Assert.Contains($"read of {length} bytes with good status after sending {sent}", incomplete.Message);
                    Assert.Contains(end == ReadEnd.CompleteWithOverflow ? "had more data than the blocks requested" : "not all of the blocks were read", incomplete.Message);
                    await AssertUsable(session, target);
                    break;

                default:
                    var formatError = await Assert.ThrowsAsync<InvalidProtocolException>(() => Bounded(read));
                    Assert.Contains("format error", formatError.Message);
                    AssertFaulted(session);
                    break;
            }
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>How a 16 KiB write ends with good status (status always in a SCSI Response).</summary>
    public enum WriteEnd
    {
        /// <summary>All the data asked for and received, no residual.</summary>
        Complete,

        /// <summary>All the data received, but an underflow: the target used less of it.</summary>
        AllDataThenUnderflow,

        /// <summary>All the data received, but an overflow: the command needed more.</summary>
        AllDataThenOverflow,

        /// <summary>Half the data asked for, with the matching underflow.</summary>
        HalfWithUnderflow,

        /// <summary>Half the data asked for, without the underflow RFC 7143 requires (tolerated for generic
        /// commands).</summary>
        HalfWithoutResidual,

        /// <summary>Half the data asked for, but an underflow claiming three quarters used: a format error.</summary>
        UnderflowBeyondWhatWasAskedFor,
    }

    public static IEnumerable<object[]> WriteEnds() =>
        from WriteEnd end in Enum.GetValues(typeof(WriteEnd))
        from block in new[] { false, true }
        from useAsync in new[] { false, true }
        select new object[] { end, block, useAsync };

    /// <summary>
    /// A write ended with good status. A generic write returns the bytes the target used. A block write must have all
    /// its data asked for and used, so every residual fails it, even after every Data-Out PDU was sent. A residual that
    /// claims more than was asked for is a format error.
    /// </summary>
    [Theory]
    [MemberData(nameof(WriteEnds))]
    public async Task WriteEndingWithGoodStatus(WriteEnd end, bool block, bool useAsync)
    {
        const int length = 16 * 1024;

        using var target = FakeTarget.Start();
        var session = target.Login(new FakeTargetSettings { MaxRecvDataSegmentLength = 4096 });
        try
        {
            var (askedFor, flags, residual, used) = end switch
            {
                WriteEnd.Complete => (length, (byte)0, 0u, length),
                WriteEnd.AllDataThenUnderflow => (length, FakeTarget.Underflow, 4096u, length - 4096),
                WriteEnd.AllDataThenOverflow => (length, FakeTarget.Overflow, 512u, length),
                WriteEnd.HalfWithUnderflow => (length / 2, FakeTarget.Underflow, (uint)(length / 2), length / 2),
                WriteEnd.HalfWithoutResidual => (length / 2, (byte)0, 0u, length / 2),
                WriteEnd.UnderflowBeyondWhatWasAskedFor => (length / 2, FakeTarget.Underflow, (uint)(length / 4), 0),
                _ => throw new ArgumentOutOfRangeException(nameof(end)),
            };

            var data = Pattern(length);
            var server = target.Run(() =>
            {
                var command = target.ReadCommand();
                target.ReceiveWriteData(command, r2tLength: 4096, stopAfter: askedFor, respond: false);
                target.Respond(command.Header, 0x21, ScsiStatus.Good, flags, residual);
            });

            var write = block ? Write(session, useAsync, 0, data) : GenericWrite(session, useAsync, data);
            await Bounded(server);

            if (end == WriteEnd.UnderflowBeyondWhatWasAskedFor)
            {
                var formatError = await Assert.ThrowsAsync<InvalidProtocolException>(() => Bounded(write));
                Assert.Contains("format error", formatError.Message);
                AssertFaulted(session);
                return;
            }

            if (block && end != WriteEnd.Complete)
            {
                var incomplete = await Assert.ThrowsAsync<IscsiException>(() => Bounded(write));
                Assert.Contains($"write of {length} bytes with good status after receiving {askedFor}", incomplete.Message);
                Assert.Contains(end == WriteEnd.AllDataThenOverflow ? "needed more data than the blocks given" : "not all of the blocks were written", incomplete.Message);
            }
            else
            {
                Assert.Equal(used, await Bounded(write));
            }

            await AssertUsable(session, target);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>What comes with CHECK CONDITION as its data segment (SenseLength, sense data).</summary>
    public enum SenseData
    {
        /// <summary>No data segment: the format error RFC 7143 7.7 names.</summary>
        NoDataSegment,

        /// <summary>A SenseLength of 0: no sense data either.</summary>
        ZeroSenseLength,

        /// <summary>A SenseLength beyond the data segment: inconsistent fields.</summary>
        SenseLengthBeyondTheSegment,

        /// <summary>Vendor specific sense data (response code 7Fh), which DiscUtils does not interpret.</summary>
        VendorSpecificFormat,

        /// <summary>Fixed-format sense data cut short before its ASC, which DiscUtils cannot interpret.</summary>
        TruncatedFixedFormat,

        /// <summary>Descriptor-format sense data (72h): MEDIUM ERROR.</summary>
        DescriptorFormatMediumError,

        /// <summary>Descriptor-format sense data: UNIT ATTENTION 29h/00h, which is retried.</summary>
        DescriptorFormatUnitAttention,

        /// <summary>Fixed-format sense data with more bytes than the format needs.</summary>
        FixedFormatWithMoreBytes,
    }

    public static IEnumerable<object[]> SenseCases() =>
        from SenseData sense in Enum.GetValues(typeof(SenseData))
        from useAsync in new[] { false, true }
        select new object[] { sense, useAsync };

    /// <summary>
    /// CHECK CONDITION without sense data (no data segment, SenseLength 0, or a SenseLength beyond the segment) is a
    /// format error (11.4.7, 7.7) that terminates the connection. Sense data that is present is the target's report of
    /// a completed command, whatever its format: parsed where DiscUtils can (fixed or descriptor format, retried for a
    /// UNIT ATTENTION), otherwise reported with its raw bytes; the connection stays usable. DiscUtils used to accept a
    /// SenseLength of 0.
    /// </summary>
    [Theory]
    [MemberData(nameof(SenseCases))]
    public async Task CheckConditionSenseData(SenseData sense, bool useAsync)
    {
        using var target = FakeTarget.Start();
        var session = target.Login();
        try
        {
            var senseBytes = sense switch
            {
                SenseData.VendorSpecificFormat => [0x7F, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07],
                SenseData.TruncatedFixedFormat => [0x70, 0x00, 0x03, 0x00, 0x00, 0x00, 0x00, 0x0A],
                SenseData.DescriptorFormatMediumError => [0x72, 0x03, 0x11, 0x00, 0x00, 0x00, 0x00, 0x00],
                SenseData.DescriptorFormatUnitAttention => [0x72, 0x06, 0x29, 0x00, 0x00, 0x00, 0x00, 0x00],
                SenseData.FixedFormatWithMoreBytes => FixedSense(0x03, 0x11, 0x00, 32),
                _ => null,
            };
            byte[]? segment = sense switch
            {
                SenseData.NoDataSegment => null,
                SenseData.ZeroSenseLength => [0x00, 0x00, 0x70, 0x00],
                SenseData.SenseLengthBeyondTheSegment => [0x00, 30, .. FixedSense(0x03, 0x11, 0x00, 18)],
                _ => [(byte)(senseBytes!.Length >> 8), (byte)senseBytes.Length, .. senseBytes],
            };

            var data = Pattern(GenericLength);
            var server = target.Run(() =>
            {
                var command = target.ReadCommand();
                target.Send(FakeTarget.CheckConditionWithDataSegment(command.Header, segment));
                if (sense == SenseData.DescriptorFormatUnitAttention)
                {
                    var retried = target.ReadCommand();
                    target.SendReadData(retried, data, GenericLength, GenericLength, statusInLastDataIn: true);
                }
            });

            var buffer = new byte[GenericLength];
            var read = GenericRead(session, useAsync, buffer);
            await Bounded(server);

            switch (sense)
            {
                case SenseData.NoDataSegment or SenseData.ZeroSenseLength or SenseData.SenseLengthBeyondTheSegment:
                    var formatError = await Assert.ThrowsAsync<InvalidProtocolException>(() => Bounded(read));
                    Assert.Contains("format error", formatError.Message);
                    AssertFaulted(session);
                    return;

                case SenseData.DescriptorFormatUnitAttention:
                    Assert.Equal(GenericLength, await Bounded(read));
                    Assert.Equal(data, buffer);
                    break;

                case SenseData.VendorSpecificFormat or SenseData.TruncatedFixedFormat:
                    var uninterpreted = await Assert.ThrowsAsync<ScsiCommandException>(() => Bounded(read));
                    Assert.Equal(ScsiStatus.CheckCondition, uninterpreted.Status);
                    Assert.Contains("cannot interpret", uninterpreted.Message);
                    Assert.Equal(senseBytes, uninterpreted.GetRawSenseData());
                    Assert.False(uninterpreted.TryGetSenseData(out _));
                    break;

                default:
                    var reported = await Assert.ThrowsAsync<ScsiCommandException>(() => Bounded(read));
                    Assert.Equal(ScsiStatus.CheckCondition, reported.Status);
                    Assert.Equal(ScsiSenseKey.MediumError, reported.GetSenseData().SenseKey);
                    Assert.Equal(senseBytes, reported.GetRawSenseData());
                    break;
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
    /// The public <see cref="Session.Read"/> takes its buffer's length as the Expected Data Transfer Length, so a buffer
    /// larger than the blocks is legitimate: the target underflows by the difference, and the result is the blocks read.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicReadIntoALargerBufferReturnsTheBlocksRead(bool useAsync)
    {
        using var target = FakeTarget.Start();
        var session = target.Login();
        try
        {
            var data = Pattern(BlockLength);
            var server = target.Run(() =>
            {
                var command = target.ReadCommand();
                Assert.Equal(2 * BlockLength, command.ExpectedDataTransferLength);
                target.SendReadData(command, data, BlockLength, BlockLength, statusInLastDataIn: true); // with the underflow
            });

            var buffer = new byte[2 * BlockLength];
            Assert.Equal(BlockLength, await Bounded(Read(session, useAsync, 0, BlockLength / 512, buffer)));
            await Bounded(server);
            Assert.Equal(data, buffer.AsSpan(0, BlockLength).ToArray());
            await AssertUsable(session, target);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>The exact-length block read of <c>DiskStream</c>.</summary>
    private static Task<int> BlockRead(Session session, bool useAsync, int blocks, byte[] buffer) => useAsync
        ? session.ReadBlocksAsync(0, 0, blocks, 512, buffer, CancellationToken.None).AsTask()
        : Task.Run(() => session.ReadBlocks(0, 0, blocks, 512, buffer));

    /// <summary>How a command that fails with CHECK CONDITION reports a residual.</summary>
    public enum ErrorResidual
    {
        /// <summary>An underflow: valid with any status of a completed command (11.4.5.1).</summary>
        Underflow,

        /// <summary>An overflow, likewise.</summary>
        Overflow,

        /// <summary>Both bits: a format error whatever the status (11.4.1).</summary>
        Both,
    }

    public static IEnumerable<object[]> ErrorResiduals() =>
        from ErrorResidual residual in Enum.GetValues(typeof(ErrorResidual))
        from useAsync in new[] { false, true }
        select new object[] { residual, useAsync };

    /// <summary>
    /// A residual with an error status is legal (11.4.5.1) and does not change the outcome: the command failed with
    /// its sense data, and the connection stays usable. Both O and U are a format error with any status.
    /// </summary>
    [Theory]
    [MemberData(nameof(ErrorResiduals))]
    public async Task ResidualWithAnErrorStatus(ErrorResidual residual, bool useAsync)
    {
        using var target = FakeTarget.Start();
        var session = target.Login();
        try
        {
            var flags = residual switch
            {
                ErrorResidual.Underflow => FakeTarget.Underflow,
                ErrorResidual.Overflow => FakeTarget.Overflow,
                _ => (byte)(FakeTarget.Overflow | FakeTarget.Underflow),
            };
            var sense = FixedSense(0x03, 0x11, 0x00, 18);
            var server = target.Run(() =>
            {
                var command = target.ReadCommand();
                target.Send(FakeTarget.CheckConditionWithDataSegment(command.Header, [0x00, (byte)sense.Length, .. sense], flags, residualCount: 100));
            });

            var read = GenericRead(session, useAsync, new byte[GenericLength]);
            await Bounded(server);
            if (residual == ErrorResidual.Both)
            {
                var formatError = await Assert.ThrowsAsync<InvalidProtocolException>(() => Bounded(read));
                Assert.Contains("format error", formatError.Message);
                AssertFaulted(session);
                return;
            }

            var error = await Assert.ThrowsAsync<ScsiCommandException>(() => Bounded(read));
            Assert.Equal(ScsiSenseKey.MediumError, error.GetSenseData().SenseKey);
            await AssertUsable(session, target);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>An INQUIRY for <paramref name="buffer"/>'s length, through the generic command path: the public
    /// <see cref="Session.RawCommand"/>, or the connection's asynchronous send.</summary>
    private static Task<int> GenericRead(Session session, bool useAsync, byte[] buffer)
    {
        var cdb = new byte[] { 0x12, 0, 0, 0, (byte)buffer.Length, 0 };
        return useAsync
            ? session.ActiveConnection.SendAsync(new ScsiRawCommand(0, cdb), default, buffer, CancellationToken.None).AsTask()
            : Task.Run(() => session.RawCommand(0, cdb, default, buffer));
    }

    /// <summary>A WRITE BUFFER of <paramref name="data"/>, through the generic command path, as for
    /// <see cref="GenericRead"/>.</summary>
    private static Task<int> GenericWrite(Session session, bool useAsync, byte[] data)
    {
        var cdb = new byte[10];
        cdb[0] = 0x3B; // WRITE BUFFER
        BinaryPrimitives.WriteUInt32BigEndian(cdb.AsSpan(5), (uint)data.Length); // PARAMETER LIST LENGTH in bytes 6-8 (byte 5 stays 0)
        return useAsync
            ? session.ActiveConnection.SendAsync(new ScsiRawCommand(0, cdb), data, default, CancellationToken.None).AsTask()
            : Task.Run(() => session.RawCommand(0, cdb, data, default));
    }

    private static byte[] FixedSense(byte senseKey, byte asc, byte ascq, int length)
    {
        var sense = new byte[length];
        sense[0] = 0x70;
        sense[2] = senseKey;
        sense[7] = (byte)(length - 8);
        sense[12] = asc;
        sense[13] = ascq;
        return sense;
    }
}
