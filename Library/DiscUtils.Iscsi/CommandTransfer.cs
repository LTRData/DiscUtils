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
/// <see cref="Connection.Send"/> and <see cref="Connection.SendAsync"/> drive it in the same way and keep no protocol
/// state of their own, so they differ only in how they do I/O: send <see cref="GetCommandPdu"/>; then read each PDU
/// and pass it to <see cref="Process"/>, and after an R2T send every PDU <see cref="GetNextDataOut"/> returns, until
/// <see cref="Process"/> reports the command complete or to be retried.
/// </para>
/// </summary>
internal sealed class CommandTransfer
{
    /// <summary>The Target Transfer Tag value that means "none", which an R2T must not carry (RFC 7143 11.8.5).</summary>
    private const uint ReservedTargetTransferTag = 0xFFFFFFFF;

    /// <summary>
    /// How many Data-In PDUs in a row may carry no data and no status. RFC 7143 11.7.7 says to avoid them but to
    /// receive them; as they do not advance the transfer, a target sending them without end would keep the command
    /// waiting forever.
    /// </summary>
    private const int MaxConsecutiveEmptyDataIn = 16;

    private readonly Connection _connection;
    private readonly ScsiCommand _command;
    private readonly uint _initiatorTaskTag;
    private readonly int _outLength;
    private readonly int _inLength;
    private readonly bool _firstAttempt;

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
    public CommandTransfer(Connection connection, ScsiCommand command, int outLength, int inLength, bool firstAttempt)
    {
        _connection = connection;
        _command = command;
        _initiatorTaskTag = connection.Session.CurrentTaskTag;
        _outLength = outLength;
        _inLength = inLength;
        _firstAttempt = firstAttempt;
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

    /// <summary>What <see cref="Connection.Send"/> returns: the bytes received, or for a write the bytes sent (all of
    /// them, see <see cref="AcceptResponse"/>).</summary>
    public int Result => Math.Max(BytesReceived, BytesSent);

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
    /// so its F bit is always set. Immediate data is at most FirstBurstLength (13.14), which must not exceed
    /// MaxBurstLength (taken as the smaller of the two should a target have negotiated otherwise), and, as the data
    /// segment of this PDU, at most the MaxRecvDataSegmentLength the target declared (13.12).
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
            throw new InvalidProtocolException($"Target sent more than {MaxConsecutiveEmptyDataIn} Data-In PDUs in a row without data or status");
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

        IsComplete = true;
        return Step.Completed;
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

        switch (response.Status)
        {
            case ScsiStatus.Good:
            case ScsiStatus.ConditionMet:
                IsComplete = true;

                // Success before all the data to write was asked for (with a residual underflow, 11.4.5) means that only
                // part of it was written. Callers write whole blocks and take success as all of them, so this is an
                // error rather than a short count.
                if (BytesSent < _outLength)
                {
                    throw new IscsiException($"Target completed a command with {response.Status} status after asking for only {BytesSent} of its {_outLength} bytes of data");
                }

                return Step.Completed;

            case ScsiStatus.CheckCondition:
                // CHECK CONDITION without (well-formed) sense data breaks the Autosense requirement: a protocol error, so
                // the connection is faulted although the target did end the command.
                var senseData = GetSenseData(pdu);
                IsComplete = true;

                // A logical unit reports a pending unit attention condition (29h/00h: power on, reset or bus device
                // reset) by terminating the command with CHECK CONDITION instead of carrying it out, and clears it by
                // reporting it. So the command, a write included, is sent again once.
                if (_firstAttempt && ScsiSenseParser.TryParse(senseData, out var sense) && sense.IndicatesRetryRequired)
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
    /// that many bytes of sense data (11.4.7.1, 11.4.7.2), which the target must send with that status (Autosense,
    /// 11.4.7).
    /// </summary>
    private static byte[] GetSenseData(ProtocolDataUnit pdu)
    {
        var data = pdu.ContentData;
        if (data is null || data.Length < 2)
        {
            throw new InvalidProtocolException("Target sent CHECK CONDITION without sense data (RFC 7143 11.4.7)");
        }

        var senseLength = EndianUtilities.ToUInt16BigEndian(data, 0);
        if (senseLength > data.Length - 2)
        {
            throw new InvalidProtocolException($"Target sent a SenseLength of {senseLength} in a {data.Length}-byte data segment (RFC 7143 11.4.7.2)");
        }

        return data.AsSpan(2, senseLength).ToArray();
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
