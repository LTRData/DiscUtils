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
using DiscUtils.Streams;

namespace DiscUtils.Iscsi;

/// <summary>
/// One attempt of one SCSI command on a <see cref="Connection"/>: the PDUs the initiator sends for it and the checks
/// on every PDU the target sends for it (RFC 7143 sections 11.4, 11.7 and 11.8).
/// <para>
/// It implements the transfer model DiscUtils negotiates on a TCP connection: ErrorRecoveryLevel=0 (no
/// Recovery-R2Ts, SNACKs or retransmission), InitialR2T=Yes (the only unsolicited data is the immediate data of the
/// command PDU), DataPDUInOrder=Yes and DataSequenceInOrder=Yes, and no bidirectional commands. The result functions in
/// <see cref="ProtocolKeyAttribute.Consume"/> keep those values whatever the target proposes, so the target must send
/// the data of a read, and ask for the data of a write, in order: anything else is a protocol error here.
/// </para>
/// <para>
/// <see cref="Connection.Send"/> and
/// <see cref="Connection.SendAsync(ScsiCommand, ReadOnlyMemory{byte}, Memory{byte}, bool, System.Threading.CancellationToken)"/> drive it in the same way and keep no protocol
/// state of their own, so they differ only in how they do I/O: send <see cref="GetCommandPdu"/>; then read each PDU
/// and pass it to <see cref="Process"/>, and after an R2T send every PDU <see cref="GetNextDataOut"/> returns, until
/// <see cref="Process"/> reports the command complete or to be retried.
/// </para>
/// <para>
/// Failures are classified as RFC 7143 7.7 requires. A format error (illegal or inconsistent contents of a PDU from the
/// target, such as an R2T outside the command, CHECK CONDITION without sense data, or a residual that contradicts the
/// data that moved) throws <see cref="InvalidProtocolException"/> with <see cref="IsComplete"/> left
/// <see langword="false"/>, so the connection is terminated. A command the target completed with an error throws with
/// <see cref="IsComplete"/> set, and the connection stays usable: a SCSI status other than GOOD or CONDITION MET
/// (<see cref="ScsiCommandException"/>, with the sense data in whatever format it has), an iSCSI response other than
/// Command Completed at Target, or a fixed-length transfer the target completed but not in full
/// (<see cref="IscsiException"/>). The exception type alone does not say which: <see cref="IscsiException"/> is also
/// thrown when DiscUtils gives up on a command (<see cref="MaxConsecutiveEmptyDataIn"/>), and by a connection that has
/// already been faulted. After a fault, every further command on the connection fails at once with
/// <see cref="IscsiException"/>, without being sent.
/// </para>
/// </summary>
internal sealed class CommandTransfer
{
    /// <summary>The Target Transfer Tag value that means "none", which an R2T must not carry (RFC 7143 11.8.5).</summary>
    private const uint ReservedTargetTransferTag = 0xFFFFFFFF;

    /// <summary>
    /// How many Data-In PDUs in a row may carry no data and no status: a DiscUtils resource-protection policy, not an
    /// RFC 7143 limit. RFC 7143 permits zero-length data segments (11.7.7: they should be avoided, but must be
    /// received), so these PDUs are legal; but they do not advance the transfer, and a target sending them without end
    /// would hold the command, and the connection, forever. A general command or non-progress deadline would cover this
    /// and more, and is not implemented.
    /// </summary>
    private const int MaxConsecutiveEmptyDataIn = 16;

    private readonly Connection _connection;
    private readonly ScsiCommand _command;
    private readonly uint _initiatorTaskTag;
    private readonly int _outLength;
    private readonly int _inLength;
    private readonly bool _firstAttempt;
    private readonly bool _fixedLength;

    /// <summary>The DataSN of the next Data-In PDU: Data-In PDUs are numbered across the whole command (11.7.5).</summary>
    private uint _expectedDataSN;

    /// <summary>The bytes of the current Data-In sequence, which ends at an F bit and may not exceed MaxBurstLength
    /// (11.7.1).</summary>
    private int _dataInSequenceLength;

    /// <summary>The Data-In PDUs in a row without data or status (see <see cref="MaxConsecutiveEmptyDataIn"/>).</summary>
    private int _emptyDataIn;

    /// <summary>The R2TSN of the next R2T: R2Ts are numbered across the whole command (11.8.2).</summary>
    private uint _expectedR2TSN;

    // The R2T being answered: its tag, where the rest of its data starts, how much of it is still to be sent, and the
    // DataSN of its next Data-Out PDU, which starts at 0 for every R2T (11.7.5).
    private uint _targetTransferTag;
    private int _burstOffset;
    private int _burstRemaining;
    private int _dataOutSN;

    /// <summary>
    /// Starts an attempt of <paramref name="command"/>, with the Initiator Task Tag the session has now.
    /// </summary>
    /// <param name="connection">The connection the command is sent on.</param>
    /// <param name="command">The command.</param>
    /// <param name="outLength">The bytes of data the command sends to the target (a write).</param>
    /// <param name="inLength">The bytes of data the command can receive from the target (a read).</param>
    /// <param name="firstAttempt">Whether this is the first attempt: only then is a unit attention retried.</param>
    /// <param name="fixedLength">Whether the command must transfer exactly its data, as a READ or WRITE of whole
    /// blocks must: then good status with less data, or with a residual, fails it (see
    /// <see cref="CompleteWithGoodStatus"/>).</param>
    public CommandTransfer(Connection connection, ScsiCommand command, int outLength, int inLength, bool firstAttempt, bool fixedLength)
    {
        _connection = connection;
        _command = command;
        _initiatorTaskTag = connection.Session.CurrentTaskTag;
        _outLength = outLength;
        _inLength = inLength;
        _firstAttempt = firstAttempt;
        _fixedLength = fixedLength;
    }

    /// <summary>What the caller does after <see cref="Process"/>.</summary>
    public enum Step
    {
        /// <summary>Read the next PDU and pass it to <see cref="Process"/>.</summary>
        ReadNext,

        /// <summary>Send every PDU <see cref="GetNextDataOut"/> returns (the data an R2T asked for), then read the next
        /// PDU.</summary>
        SendData,

        /// <summary>The command completed successfully; <see cref="Result"/> is its outcome.</summary>
        Completed,

        /// <summary>The command was not carried out because of a unit attention, and is to be sent again, as a new
        /// command with its own task tag and CmdSN.</summary>
        Retry,
    }

    /// <summary>The bytes of output data sent so far: the immediate data and the Data-Out PDUs.</summary>
    public int BytesSent { get; private set; }

    /// <summary>The bytes of input data received so far.</summary>
    public int BytesReceived { get; private set; }

    /// <summary>
    /// Whether the target has ended the command: an accepted SCSI Response, or Data-In with status. At
    /// ErrorRecoveryLevel=0 nothing more arrives for it after that, so the connection is still in step even when the
    /// command failed. Before that, a failure can leave PDUs of this command unread, which a later command would take
    /// for its own, so the connection must not be used again.
    /// </summary>
    public bool IsComplete { get; private set; }

    /// <summary>What <see cref="Connection.Send"/> returns once the command completed successfully: the bytes the
    /// target presented, which for a read are the bytes received, and for a write the bytes sent less any residual
    /// underflow (see <see cref="CompleteWithGoodStatus"/>). For a fixed-length command, all of them.</summary>
    public int Result { get; private set; }

    /// <summary>
    /// Rejects a command that would both send and receive data: a bidirectional command needs a Bidirectional Read
    /// Expected Data Transfer Length AHS (RFC 7143 11.3.4) and shares R2T and Data-In numbering (11.7.5), neither of
    /// which DiscUtils implements. Called before anything is sent, so the connection stays usable.
    /// </summary>
    /// <param name="outLength">The bytes the command sends.</param>
    /// <param name="inLength">The bytes the command can receive.</param>
    /// <exception cref="NotSupportedException">Both are nonzero.</exception>
    public static void ThrowIfBidirectional(int outLength, int inLength)
    {
        if (outLength != 0 && inLength != 0)
        {
            throw new NotSupportedException("Bidirectional SCSI commands (with data both to and from the target) are not supported");
        }
    }

    /// <summary>
    /// The SCSI Command PDU, with the command's immediate data. As InitialR2T=Yes, no other data is sent unsolicited,
    /// so its F bit is always set. Immediate data is at most FirstBurstLength (13.14) and, as the data segment of this
    /// PDU, at most the MaxRecvDataSegmentLength the target declared (13.12).
    /// <para>
    /// Interoperability policy: FirstBurstLength must not exceed MaxBurstLength (13.14), and a conforming target that
    /// negotiates a MaxBurstLength below the default FirstBurstLength proposes a smaller FirstBurstLength too. DiscUtils
    /// does not check this integrity rule (an initiator may, 6.2) and does not fail the login over it; should a target
    /// leave FirstBurstLength larger, the immediate data is held to MaxBurstLength as well.
    /// </para>
    /// </summary>
    /// <param name="outBuffer">The command's output data.</param>
    /// <returns>The PDU to send.</returns>
    public byte[] GetCommandPdu(ReadOnlySpan<byte> outBuffer)
    {
        var session = _connection.Session;
        var immediateLength = session.ImmediateData
            ? Math.Min(_outLength, Math.Min(Math.Min(session.FirstBurstLength, session.MaxBurstLength), _connection.TargetMaxRecvDataSegmentLength))
            : 0;

        var expectedTransferLength = _outLength != 0 ? _outLength : _inLength;

        var packet = new CommandRequest(_connection, _command.TargetLun).GetBytes(_command,
                                                                                 immediateData: outBuffer[..immediateLength],
                                                                                 isFinalData: true,
                                                                                 willRead: _inLength != 0,
                                                                                 willWrite: _outLength != 0,
                                                                                 expected: (uint)expectedTransferLength);
        BytesSent = immediateLength;
        return packet;
    }

    /// <summary>
    /// Checks a PDU the target sent while this command is outstanding and takes in what it carries.
    /// </summary>
    /// <param name="pdu">The PDU.</param>
    /// <param name="response">The PDU, parsed (its StatSN already checked).</param>
    /// <param name="inBuffer">Where the command's input data goes.</param>
    /// <returns>What to do next.</returns>
    /// <exception cref="InvalidProtocolException">The PDU breaks the protocol: <see cref="IsComplete"/> stays
    /// <see langword="false"/>.</exception>
    /// <exception cref="ScsiCommandException">The target completed the command with an error status.</exception>
    /// <exception cref="IscsiException">The target could not carry out the command (an iSCSI response other than
    /// Command Completed at Target).</exception>
    public Step Process(ProtocolDataUnit pdu, BaseResponse response, Span<byte> inBuffer) => response switch
    {
        ReadyToTransferPacket r2t => AcceptReadyToTransfer(r2t),
        DataInPacket dataIn => AcceptDataIn(dataIn, inBuffer),
        Response scsiResponse => AcceptResponse(pdu, scsiResponse),
        _ => throw new InvalidProtocolException($"Target sent an unexpected {pdu.OpCode} PDU while a SCSI command was outstanding"),
    };

    /// <summary>
    /// The next Data-Out PDU answering the current R2T, or <see langword="null"/> once all the data it asked for has
    /// been sent. The PDUs carry consecutive ranges (DataPDUInOrder=Yes) of at most the MaxRecvDataSegmentLength the
    /// target declared (13.12), with the R2T's Target Transfer Tag, DataSN from 0 (11.7.5), and the F bit on the last
    /// one (11.7.1, 11.8). Each PDU carries at least one byte, so this always ends.
    /// </summary>
    /// <param name="outBuffer">The command's output data.</param>
    /// <returns>The PDU to send, or <see langword="null"/>.</returns>
    public byte[] GetNextDataOut(ReadOnlySpan<byte> outBuffer)
    {
        if (_burstRemaining == 0)
        {
            return null;
        }

        var length = Math.Min(_burstRemaining, _connection.TargetMaxRecvDataSegmentLength);

        var packet = new DataOutPacket(_connection, _command.TargetLun).GetBytes(data: outBuffer.Slice(_burstOffset, length),
                                                                                isFinalData: length == _burstRemaining,
                                                                                dataSeqNumber: _dataOutSN++,
                                                                                bufferOffset: (uint)_burstOffset,
                                                                                targetTransferTag: _targetTransferTag);
        _burstOffset += length;
        _burstRemaining -= length;
        BytesSent += length;
        return packet;
    }

    private Step AcceptReadyToTransfer(ReadyToTransferPacket r2t)
    {
        CheckTaskTag(r2t.Header, "an R2T");

        if (r2t.Header.TotalAhsLength != 0 || r2t.Header.DataSegmentLength != 0)
        {
            throw new InvalidProtocolException($"Target sent an R2T with TotalAHSLength {r2t.Header.TotalAhsLength} and DataSegmentLength {r2t.Header.DataSegmentLength}, which must both be 0 (RFC 7143 11.8.1)");
        }

        if (BytesSent == _outLength)
        {
            throw new InvalidProtocolException($"Target sent an R2T (R2TSN {r2t.ReadyToTransferSequenceNumber}) for a command with no data left to send");
        }

        if (r2t.ReadyToTransferSequenceNumber != _expectedR2TSN)
        {
            throw new InvalidProtocolException($"Target sent an R2T with R2TSN {r2t.ReadyToTransferSequenceNumber}, expected {_expectedR2TSN} (RFC 7143 11.8.2)");
        }

        if (r2t.TargetTransferTag == ReservedTargetTransferTag)
        {
            throw new InvalidProtocolException("Target sent an R2T with the reserved Target Transfer Tag 0xffffffff (RFC 7143 11.8.5)");
        }

        // DataSequenceInOrder=Yes: consecutive R2Ts ask for consecutive ranges, and with ErrorRecoveryLevel=0 there are
        // no Recovery-R2Ts for a range already sent (11.8, 13.19). The first one starts where the immediate data ended.
        if (r2t.BufferOffset != (uint)BytesSent)
        {
            throw new InvalidProtocolException($"Target sent an R2T for buffer offset {r2t.BufferOffset}, expected {BytesSent}: with DataSequenceInOrder=Yes it must ask for the data that follows what was sent (RFC 7143 11.8, 13.19)");
        }

        var length = r2t.DesiredTransferLength;
        if (length == 0 || length > (uint)_connection.Session.MaxBurstLength)
        {
            throw new InvalidProtocolException($"Target sent an R2T for {length} bytes: the Desired Data Transfer Length must be from 1 to MaxBurstLength ({_connection.Session.MaxBurstLength}) (RFC 7143 11.8.4)");
        }

        if (length > (uint)(_outLength - BytesSent))
        {
            throw new InvalidProtocolException($"Target sent an R2T for {length} bytes at buffer offset {BytesSent}, beyond the {_outLength} bytes of the command (RFC 7143 11.7.6)");
        }

        _expectedR2TSN++;
        _targetTransferTag = r2t.TargetTransferTag;
        _burstOffset = BytesSent;
        _burstRemaining = (int)length;
        _dataOutSN = 0;
        return Step.SendData;
    }

    private Step AcceptDataIn(DataInPacket dataIn, Span<byte> inBuffer)
    {
        CheckTaskTag(dataIn.Header, "a Data-In PDU");

        if (_inLength == 0)
        {
            throw new InvalidProtocolException("Target sent a Data-In PDU for a command that does not read data");
        }

        if (dataIn.DataSequenceNumber != _expectedDataSN)
        {
            throw new InvalidProtocolException($"DataSN mismatch: received {dataIn.DataSequenceNumber}, expected {_expectedDataSN} (RFC 7143 11.7.5)");
        }

        var length = dataIn.ReadData?.Length ?? 0;
        if (length > _connection.InitiatorMaxRecvDataSegmentLength)
        {
            throw new InvalidProtocolException($"Target sent a Data-In PDU with {length} bytes of data, more than the MaxRecvDataSegmentLength of {_connection.InitiatorMaxRecvDataSegmentLength} DiscUtils declared (RFC 7143 13.12)");
        }

        // DataPDUInOrder=Yes and DataSequenceInOrder=Yes: the data arrives in order, without gaps or overlaps (11.7.6).
        if (dataIn.BufferOffset != (uint)BytesReceived)
        {
            throw new InvalidProtocolException($"Target sent a Data-In PDU for buffer offset {dataIn.BufferOffset}, expected {BytesReceived}: with DataPDUInOrder=Yes and DataSequenceInOrder=Yes the data must arrive in order (RFC 7143 11.7.6)");
        }

        if (length > _inLength - BytesReceived)
        {
            throw new InvalidProtocolException($"Target sent a Data-In PDU with {length} bytes at buffer offset {BytesReceived}, beyond the {_inLength} bytes the command expects (RFC 7143 11.7.6)");
        }

        _dataInSequenceLength += length;
        if (_dataInSequenceLength > _connection.Session.MaxBurstLength)
        {
            throw new InvalidProtocolException($"Target sent a Data-In sequence of more than MaxBurstLength ({_connection.Session.MaxBurstLength}) bytes (RFC 7143 11.7.1)");
        }

        if (dataIn.StatusPresent && !dataIn.Header.FinalPdu)
        {
            throw new InvalidProtocolException("Target sent a Data-In PDU with the S bit but not the F bit (RFC 7143 11.7.3)");
        }

        // An error status in Data-In is a protocol error (it has no room for sense data), so the connection is faulted
        // although the S bit ended the command.
        if (dataIn.StatusPresent && dataIn.Status is not (ScsiStatus.Good or ScsiStatus.ConditionMet))
        {
            throw new InvalidProtocolException($"Target sent status {dataIn.Status} in a Data-In PDU: a command that ends with an error must end with a SCSI Response (RFC 7143 11.7.3)");
        }

        _emptyDataIn = length == 0 && !dataIn.StatusPresent ? _emptyDataIn + 1 : 0;
        if (_emptyDataIn > MaxConsecutiveEmptyDataIn)
        {
            // Not a protocol violation, so not InvalidProtocolException; but the command has not ended, so the
            // connection is still terminated.
            throw new IscsiException($"Target sent more than {MaxConsecutiveEmptyDataIn} Data-In PDUs in a row without data or status; DiscUtils gives up on the command at that point (a DiscUtils limit: RFC 7143 11.7.7 permits empty Data-In PDUs)");
        }

        dataIn.ReadData?.AsSpan().CopyTo(inBuffer[BytesReceived..]);
        BytesReceived += length;
        _expectedDataSN++;

        if (dataIn.Header.FinalPdu)
        {
            _dataInSequenceLength = 0;
        }

        // The F bit only ends a sequence: a read longer than MaxBurstLength has several. The command ends at the Data-In
        // with the status (S bit), or at a SCSI Response after the last Data-In (11.7.1, 11.7.3).
        if (!dataIn.StatusPresent)
        {
            return Step.ReadNext;
        }

        // With the S bit, the O and U bits and the Residual Count are those of a SCSI Response (11.7.3).
        CheckResidualFlags(dataIn.O, dataIn.U, dataIn.ResidualCount);
        return CompleteWithGoodStatus(dataIn.O, dataIn.U, dataIn.ResidualCount);
    }

    private Step AcceptResponse(ProtocolDataUnit pdu, Response response)
    {
        CheckTaskTag(response.Header, "a SCSI Response");

        // The target may end the command before asking for all of its output data: with an error such as a unit
        // attention or a write-protected medium, once the data it asked for has arrived (11.4.2). The R2T loop only
        // reads a PDU when it has sent all the data asked for, so no Data-Out of this command is left to send.
        if (response.ResponseCode != 0)
        {
            IsComplete = true;
            var meaning = response.ResponseCode == 0x01 ? "Target Failure" : "vendor specific";
            throw new IscsiException($"Target did not complete the command: iSCSI response 0x{response.ResponseCode:X2} ({meaning}) (RFC 7143 11.4.3)");
        }

        // The residual bits are valid with any status of a completed command (11.4.5.1), so their consistency is
        // checked whatever the status; only good status uses them (CompleteWithGoodStatus).
        CheckResidualFlags(response.ResidualOverflow, response.ResidualUnderflow, response.ResidualCount);
        if (response.BidiReadResidualOverflow && response.BidiReadResidualUnderflow)
        {
            throw new InvalidProtocolException("Target set both the o and the u bit, a format error (RFC 7143 11.4.1, 7.7)");
        }

        switch (response.Status)
        {
            case ScsiStatus.Good:
            case ScsiStatus.ConditionMet:
                return CompleteWithGoodStatus(response.ResidualOverflow, response.ResidualUnderflow, response.ResidualCount);

            case ScsiStatus.CheckCondition:
                // Without sense data this is a format error (7.7), which faults the connection although the target did end
                // the command; with sense data it is a completed command reporting an error.
                var senseData = GetSenseData(pdu);
                IsComplete = true;

                if (!ScsiSenseParser.TryParse(senseData, out var sense))
                {
                    // Sense data in a format DiscUtils does not interpret (SPC defines it, not RFC 7143) is still the
                    // target's report of a completed command: reported with the raw bytes, not retried.
                    var responseCode = senseData[0] & 0x7F;
                    var why = responseCode is >= 0x70 and <= 0x73 ? "too short for its format" : "in a format DiscUtils does not know";
                    throw new ScsiCommandException(response.Status, $"Target reported CHECK CONDITION with {senseData.Length} bytes of sense data that DiscUtils cannot interpret (response code 0x{responseCode:X2}, {why})", senseData);
                }

                // A logical unit reports a pending unit attention condition (29h/00h: power on, reset or bus device
                // reset) by terminating the command with CHECK CONDITION instead of carrying it out, and clears it by
                // reporting it. So the command, a write included, is sent again once.
                if (_firstAttempt && sense.IndicatesRetryRequired)
                {
                    return Step.Retry;
                }

                throw new ScsiCommandException(response.Status, senseData);

            default:
                IsComplete = true;
                throw new ScsiCommandException(response.Status, "Target indicated SCSI failure");
        }
    }

    /// <summary>
    /// The sense data of a SCSI Response with CHECK CONDITION: its data segment starts with SenseLength, followed by
    /// that many bytes of sense data (11.4.7.1, 11.4.7.2). With that status the data segment must contain sense data
    /// (Autosense, 11.4.7), so no data segment, a SenseLength of 0, or a SenseLength beyond the data segment are format
    /// errors (7.7 names "CHECK CONDITION, but DataSegmentLength = 0" as one). Whether the sense data itself is in a
    /// format DiscUtils understands is not checked here: that is SCSI content, not iSCSI framing.
    /// </summary>
    private static byte[] GetSenseData(ProtocolDataUnit pdu)
    {
        var data = pdu.ContentData;
        if (data is null || data.Length < 2)
        {
            throw new InvalidProtocolException("Target sent CHECK CONDITION without sense data, a format error (RFC 7143 11.4.7, 7.7)");
        }

        var senseLength = EndianUtilities.ToUInt16BigEndian(data, 0);
        if (senseLength == 0)
        {
            throw new InvalidProtocolException("Target sent CHECK CONDITION with a SenseLength of 0, a format error (RFC 7143 11.4.7, 7.7)");
        }

        if (senseLength > data.Length - 2)
        {
            throw new InvalidProtocolException($"Target sent a SenseLength of {senseLength} in a {data.Length}-byte data segment, a format error (RFC 7143 11.4.7.1, 7.7)");
        }

        return data.AsSpan(2, senseLength).ToArray();
    }

    /// <summary>
    /// Completes a command the target ended with good status, from the data that moved and the residual the target
    /// reported (11.4.5, 11.7.3). The target's SCSI layer presented SPDTL bytes; when that differs from the Expected
    /// Data Transfer Length (EDTL), the target signals Underflow (fewer) or Overflow (more), with the difference as the
    /// Residual Count (11.4.5.2). This holds in either direction.
    /// <list type="bullet">
    /// <item>A residual that contradicts the data that moved is a format error (7.7): an underflow larger than the EDTL, Data-In carrying other than the bytes presented, a write said to have used more
    /// data than was asked for, or an overflow although not all the data moved.</item>
    /// <item>A fixed-length command (a READ or WRITE of whole blocks) must move all its data without a residual;
    /// otherwise the device did not read or write all the blocks, and the command fails. Transmitting every Data-Out PDU
    /// is not enough: an underflow after all the data arrived means the target used less of it. The target has ended
    /// the command, so the connection stays usable.</item>
    /// <item>Any other command may legitimately transfer less, as INQUIRY or REPORT LUNS do when the allocation length
    /// exceeds the data (11.4.5.3); the result is the bytes the target presented. As an interoperability policy, a
    /// short transfer without the Underflow that RFC 7143 requires for it is accepted as the bytes that moved (an
    /// initiator need not check the target's conformance, 7.10).</item>
    /// </list>
    /// </summary>
    private Step CompleteWithGoodStatus(bool overflow, bool underflow, uint residualCount)
    {
        var writing = _outLength != 0;
        var expected = writing ? _outLength : _inLength;
        var transferred = writing ? BytesSent : BytesReceived;

        var presented = transferred;
        if (underflow)
        {
            if (residualCount > (uint)expected)
            {
                throw new InvalidProtocolException($"Target reported a residual underflow of {residualCount} bytes for a command of {expected} bytes, a format error (RFC 7143 11.4.5, 7.7)");
            }

            presented = expected - (int)residualCount;
            if (writing ? BytesSent < presented : BytesReceived != presented)
            {
                throw new InvalidProtocolException(writing
                    ? $"Target reported using {presented} bytes of a write (a residual underflow of {residualCount}) but asked for only {BytesSent}, a format error (RFC 7143 11.4.5, 7.7)"
                    : $"Target sent {BytesReceived} bytes of Data-In, but its residual underflow of {residualCount} means {presented}, a format error (RFC 7143 11.4.5, 7.7)");
            }
        }
        else if (overflow && transferred != expected)
        {
            throw new InvalidProtocolException($"Target reported a residual overflow although only {transferred} of the {expected} bytes moved, a format error (RFC 7143 11.4.5, 7.7)");
        }

        IsComplete = true;

        if (_fixedLength && (overflow || underflow || transferred != expected))
        {
            var what = writing ? "write" : "read";
            var moved = writing ? $"after receiving {transferred}" : $"after sending {transferred}";
            throw new IscsiException(overflow
                ? $"Target completed a {what} of {expected} bytes with good status {moved} and a residual overflow of {residualCount} bytes: the command {(writing ? "needed more data than the blocks given" : "had more data than the blocks requested")}"
                : $"Target completed a {what} of {expected} bytes with good status {moved}{(underflow ? $" and a residual underflow of {residualCount} bytes" : string.Empty)}: not all of the blocks were {(writing ? "written" : "read")}");
        }

        Result = presented;
        return Step.Completed;
    }

    /// <summary>
    /// The O and U bits and the Residual Count of a completed command (11.4.1, 11.4.5.1): both bits together, or either
    /// with a Residual Count of 0 (which would mean there is no residual, 11.4.5.2), are format errors (7.7), whatever
    /// the status.
    /// </summary>
    private static void CheckResidualFlags(bool overflow, bool underflow, uint residualCount)
    {
        if (overflow && underflow)
        {
            throw new InvalidProtocolException("Target set both the Overflow and the Underflow bit, a format error (RFC 7143 11.4.1, 7.7)");
        }

        if ((overflow || underflow) && residualCount == 0)
        {
            throw new InvalidProtocolException($"Target set the {(overflow ? "Overflow" : "Underflow")} bit with a Residual Count of 0, a format error (RFC 7143 11.4.5, 7.7)");
        }
    }

    private void CheckTaskTag(BasicHeaderSegment header, string what)
    {
        // A serialized initiator has one command outstanding, but a PDU of another task is still not this command's.
        if (header.InitiatorTaskTag != _initiatorTaskTag)
        {
            throw new InvalidProtocolException($"Target sent {what} for Initiator Task Tag 0x{header.InitiatorTaskTag:X8}, but the outstanding command has 0x{_initiatorTaskTag:X8}");
        }
    }
}
