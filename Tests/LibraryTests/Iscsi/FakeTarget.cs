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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading.Tasks;
using DiscUtils.Iscsi;
using Xunit;

namespace LibraryTests.Iscsi;

/// <summary>
/// What the in-process <see cref="FakeTarget"/> declares and prefers in the login (RFC 7143 section 13).
/// </summary>
internal sealed class FakeTargetSettings
{
    /// <summary>The MaxRecvDataSegmentLength the target declares, or <see langword="null"/> to declare none, which
    /// leaves the default of 8192 (13.12).</summary>
    public int? MaxRecvDataSegmentLength { get; init; } = 262144;

    /// <summary>The MaxBurstLength the target accepts: it answers a proposal with the smaller of the two (13.13), and
    /// proposes it itself if the initiator does not and it is not the default.</summary>
    public int MaxBurstLength { get; init; } = DefaultMaxBurstLength;

    /// <summary>The FirstBurstLength the target accepts: it answers a proposal with the smaller of the two (13.14), and
    /// proposes it itself if the initiator does not and it is not the default.</summary>
    public int FirstBurstLength { get; init; } = DefaultFirstBurstLength;

    /// <summary>MaxBurstLength when nobody proposes it (13.13).</summary>
    public const int DefaultMaxBurstLength = 262144;

    /// <summary>FirstBurstLength when nobody proposes it (13.14).</summary>
    public const int DefaultFirstBurstLength = 65536;

    /// <summary>Keys the target proposes or declares itself, as "key=value". They are sent in a Login Response that
    /// does not end the operational stage, so the initiator answers them in another Login Request.</summary>
    public IReadOnlyList<string> Proposals { get; init; } = [];

    /// <summary>Answers to send instead of what RFC 7143 calls for, by key: to test how the initiator handles an
    /// inadmissible answer.</summary>
    public IReadOnlyDictionary<string, string> AnswerOverrides { get; init; } = new Dictionary<string, string>();

    /// <summary>Keys the initiator proposes that the target leaves unanswered, although RFC 7143 6.2.2 requires an
    /// answer: to test how the initiator completes the negotiation.</summary>
    public IReadOnlyCollection<string> UnansweredKeys { get; init; } = [];

    /// <summary>Keys the initiator proposes whose answers the target sends in its next Login Response, which ends the
    /// stage, rather than the first.</summary>
    public IReadOnlyCollection<string> AnswersInLaterResponse { get; init; } = [];

    /// <summary>Whether the target sends its <see cref="Proposals"/> in the Login Response that ends the stage (T=1),
    /// which RFC 7143 6.3 forbids, instead of in an earlier one.</summary>
    public bool ProposalsInFinalResponse { get; init; }

    /// <summary>
    /// Whether the target leaves FirstBurstLength above a smaller MaxBurstLength, which RFC 7143 13.14 forbids. By
    /// default the target keeps the dependency: when the MaxBurstLength outcome is below FirstBurstLength, it proposes
    /// FirstBurstLength equal to it, and <see cref="FakeTarget.Login"/> checks the outcome.
    /// </summary>
    public bool LeaveFirstBurstLengthAboveMaxBurstLength { get; init; }
}

/// <summary>
/// The SCSI Command PDU of a command, as the target received it (RFC 7143 11.3).
/// </summary>
internal sealed class FakeCommand
{
    /// <summary>A command PDU with its basic header segment and data segment.</summary>
    public FakeCommand(byte[] header, byte[] immediateData)
    {
        Header = header;
        ImmediateData = immediateData;
    }

    /// <summary>The 48-byte basic header segment.</summary>
    public byte[] Header { get; }

    /// <summary>The data segment: the immediate data of a write.</summary>
    public byte[] ImmediateData { get; }

    /// <summary>The F bit: no unsolicited Data-Out PDUs follow.</summary>
    public bool Final => (Header[1] & 0x80) != 0;

    /// <summary>The R bit: the command reads data from the target.</summary>
    public bool Reads => (Header[1] & 0x40) != 0;

    /// <summary>The W bit: the command writes data to the target.</summary>
    public bool Writes => (Header[1] & 0x20) != 0;

    /// <summary>The Initiator Task Tag.</summary>
    public uint InitiatorTaskTag => BinaryPrimitives.ReadUInt32BigEndian(Header.AsSpan(16));

    /// <summary>The Expected Data Transfer Length.</summary>
    public int ExpectedDataTransferLength => checked((int)BinaryPrimitives.ReadUInt32BigEndian(Header.AsSpan(20)));

    /// <summary>The CmdSN.</summary>
    public uint CommandSequenceNumber => BinaryPrimitives.ReadUInt32BigEndian(Header.AsSpan(24));

    /// <summary>The command descriptor block (bytes 32-47).</summary>
    public ReadOnlySpan<byte> Cdb => Header.AsSpan(32, 16);
}

/// <summary>
/// How the target received the data of a write: the data, and the PDUs of each R2T sequence.
/// </summary>
internal sealed class FakeWrite
{
    /// <summary>The outcome of <see cref="FakeTarget.ReceiveWriteData"/>.</summary>
    public FakeWrite(byte[] data, int immediateLength, IReadOnlyList<int> dataOutPdusPerR2T)
    {
        Data = data;
        ImmediateLength = immediateLength;
        DataOutPdusPerR2T = dataOutPdusPerR2T;
    }

    /// <summary>The data, in a buffer of the command's Expected Data Transfer Length.</summary>
    public byte[] Data { get; }

    /// <summary>The bytes that came as immediate data.</summary>
    public int ImmediateLength { get; }

    /// <summary>For each R2T in order, the number of Data-Out PDUs that answered it.</summary>
    public IReadOnlyList<int> DataOutPdusPerR2T { get; }
}

/// <summary>
/// A minimal iSCSI target on loopback, for deterministic protocol tests of the initiator.
/// <para>
/// The login negotiates as RFC 7143 6.2 and section 13 require: it answers each key the initiator proposes with the
/// key's result function applied to the target's own value (<see cref="FakeTargetSettings"/>), declares its
/// MaxRecvDataSegmentLength if configured, and can propose keys of its own. The negotiated values it keeps are what
/// the target side of a transfer (<see cref="ReadCommand"/>, <see cref="SendReadData"/>,
/// <see cref="ReceiveWriteData"/>) enforces: every PDU from the initiator is checked against them, and the target never
/// sends more than the initiator declared it accepts. Deliberately invalid PDUs for negative tests are built with the
/// static PDU methods (<see cref="DataIn"/>, <see cref="ReadyToTransfer"/> and so on) and sent with <see cref="Send"/>.
/// </para>
/// <para>
/// Simplifications: one connection, no authentication, no digests, ErrorRecoveryLevel 0, and the target's StatSN is
/// whatever the initiator expects (taken from the ExpStatSN of the request being answered).
/// </para>
/// </summary>
internal sealed class FakeTarget : IDisposable
{
    /// <summary>The reserved tag value 0xffffffff (RFC 7143 11.7.4, 11.18, 11.19).</summary>
    public const uint Reserved = 0xFFFFFFFF;

    /// <summary>MaxRecvDataSegmentLength where a side declares none (13.12).</summary>
    public const int DefaultMaxRecvDataSegmentLength = 8192;

    /// <summary>The O bit of a SCSI Response or a Data-In with status: residual overflow (RFC 7143 11.4.1).</summary>
    public const byte Overflow = 0x04;

    /// <summary>The U bit of a SCSI Response or a Data-In with status: residual underflow (RFC 7143 11.4.1).</summary>
    public const byte Underflow = 0x02;

    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30); // generous: only guards against hangs on busy CI runners

    private readonly TcpListener _listener;
    private TcpClient? _client;
    private NetworkStream? _stream;
    private uint _nextTargetTransferTag = 0x1000;
    private readonly StringBuilder _laterAnswers = new();

    private FakeTarget(TcpListener listener)
    {
        _listener = listener;
    }

    /// <summary>The settings of the last <see cref="Login"/>.</summary>
    public FakeTargetSettings Settings { get; private set; } = new();

    /// <summary>The keys of the initiator's first Login Request in the security stage.</summary>
    public IReadOnlyDictionary<string, string> SecurityKeys { get; private set; } = new Dictionary<string, string>();

    /// <summary>The keys of the initiator's first Login Request in the operational stage.</summary>
    public IReadOnlyDictionary<string, string> InitiatorKeys { get; private set; } = new Dictionary<string, string>();

    /// <summary>The initiator's answers to <see cref="FakeTargetSettings.Proposals"/>.</summary>
    public IReadOnlyDictionary<string, string> InitiatorAnswers { get; private set; } = new Dictionary<string, string>();

    /// <summary>The MaxRecvDataSegmentLength the initiator declared, or 8192 if it declared none: the most data the
    /// target may put in one PDU.</summary>
    public int InitiatorMaxRecvDataSegmentLength { get; private set; } = DefaultMaxRecvDataSegmentLength;

    /// <summary>The target's own MaxRecvDataSegmentLength (declared or default): the most data the initiator may put in
    /// one PDU.</summary>
    public int TargetMaxRecvDataSegmentLength => Settings.MaxRecvDataSegmentLength ?? DefaultMaxRecvDataSegmentLength;

    /// <summary>The negotiated MaxBurstLength.</summary>
    public int MaxBurstLength { get; private set; } = FakeTargetSettings.DefaultMaxBurstLength;

    /// <summary>The negotiated FirstBurstLength.</summary>
    public int FirstBurstLength { get; private set; } = FakeTargetSettings.DefaultFirstBurstLength;

    /// <summary>The negotiated ImmediateData.</summary>
    public bool ImmediateData { get; private set; } = true;

    private NetworkStream Stream => _stream ?? throw new InvalidOperationException("No initiator has connected");

    /// <summary>Starts listening on a free loopback port.</summary>
    public static FakeTarget Start()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return new FakeTarget(listener);
    }

    /// <summary>
    /// Lets a DiscUtils initiator log in and returns its session.
    /// </summary>
    /// <param name="settings">What the target declares, accepts and proposes.</param>
    /// <remarks>If the initiator rejects the login, its exception is thrown.</remarks>
    public Session Login(FakeTargetSettings? settings = null)
    {
        Settings = settings ?? new FakeTargetSettings();

        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        var accept = Task.Run(() =>
        {
            _client = _listener.AcceptTcpClient();
            _stream = _client.GetStream();
            _stream.ReadTimeout = (int)TestTimeout.TotalMilliseconds;
            _stream.WriteTimeout = (int)TestTimeout.TotalMilliseconds;

            // Security stage -> operational stage
            var request = ReadPdu(out var securityText);
            SecurityKeys = ParseKeys(securityText);
            Send(LoginResponse(request, flags: 0x81, text: "AuthMethod=None\0"));

            // Operational stage -> Full Feature Phase
            request = ReadPdu(out var text);
            InitiatorKeys = ParseKeys(text);
            var answers = Negotiate(InitiatorKeys);

            var proposals = Settings.Proposals.ToList();
            var maxBurstLength = MaxBurstLength; // the outcome of the initiator's proposal, if it made one
            if (!InitiatorKeys.ContainsKey("MaxBurstLength") && Settings.MaxBurstLength != FakeTargetSettings.DefaultMaxBurstLength)
            {
                proposals.Add($"MaxBurstLength={Settings.MaxBurstLength}");
                maxBurstLength = Math.Min(maxBurstLength, Settings.MaxBurstLength);
            }

            // FirstBurstLength must not exceed MaxBurstLength (13.14): a conforming target lowers it too.
            var firstBurstLength = Settings.FirstBurstLength;
            if (!Settings.LeaveFirstBurstLengthAboveMaxBurstLength)
            {
                firstBurstLength = Math.Min(firstBurstLength, maxBurstLength);
            }

            if (!InitiatorKeys.ContainsKey("FirstBurstLength") && firstBurstLength != FakeTargetSettings.DefaultFirstBurstLength)
            {
                proposals.Add($"FirstBurstLength={firstBurstLength}");
            }

            if (Settings.ProposalsInFinalResponse)
            {
                Send(LoginResponse(request, flags: 0x87, text: answers + string.Concat(proposals.Select(p => p + "\0"))));
                ApplyUnanswered(proposals);
                return;
            }

            if (proposals.Count == 0 && _laterAnswers.Length == 0)
            {
                Send(LoginResponse(request, flags: 0x87, text: answers));
                return;
            }

            // The target's own proposals need the initiator's answers, so this response does not end the stage (T=0).
            Send(LoginResponse(request, flags: 0x04, text: answers + string.Concat(proposals.Select(p => p + "\0"))));
            request = ReadPdu(out text);
            InitiatorAnswers = ParseKeys(text);
            foreach (var answer in InitiatorAnswers)
            {
                Apply(answer.Key, answer.Value);
            }

            ApplyUnanswered(proposals);
            Send(LoginResponse(request, flags: 0x87, text: _laterAnswers.Length == 0 ? null : _laterAnswers.ToString()));
        });

        var connect = Task.Run(() => new Initiator().ConnectTo(new TargetInfo("iqn.2026-11.test:target", [new TargetAddress("127.0.0.1", port, null)])));
        try
        {
            Assert.True(Task.WaitAll([accept, connect], TestTimeout), "Login did not complete");
            if (!Settings.LeaveFirstBurstLengthAboveMaxBurstLength)
            {
                Assert.True(FirstBurstLength <= MaxBurstLength, $"Negotiated FirstBurstLength {FirstBurstLength} above MaxBurstLength {MaxBurstLength}");
            }
        }
        catch (AggregateException) when (connect.Exception?.InnerException is { } failure)
        {
            // The initiator rejected the login: report why. The target side has nothing more to say.
            Disconnect();
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        return connect.Result;
    }

    /// <summary>
    /// The target's answers to the initiator's operational keys: for a negotiated key the result function of RFC 7143
    /// section 13 applied to the initiator's offer and the target's own value; the target's MaxRecvDataSegmentLength
    /// declaration if configured; NotUnderstood for a key it does not know.
    /// </summary>
    private string Negotiate(IReadOnlyDictionary<string, string> offers)
    {
        var text = new StringBuilder();
        foreach (var offer in offers)
        {
            var answer = offer.Key switch
            {
                "MaxRecvDataSegmentLength" or "InitiatorAlias" => null, // declarations
                "MaxBurstLength" => Minimum(offer.Value, Settings.MaxBurstLength),
                "FirstBurstLength" => Minimum(offer.Value, Settings.FirstBurstLength),
                "MaxConnections" or "MaxOutstandingR2T" => Minimum(offer.Value, 1),
                "ErrorRecoveryLevel" => Minimum(offer.Value, 0),
                "DefaultTime2Retain" => Minimum(offer.Value, 20),
                "DefaultTime2Wait" => Maximum(offer.Value, 2),
                "InitialR2T" or "DataPDUInOrder" or "DataSequenceInOrder" => "Yes", // OR with the target's Yes
                "ImmediateData" => offer.Value,                                    // AND with the target's Yes
                "HeaderDigest" or "DataDigest" => "None",
                _ => "NotUnderstood",
            };

            if (Settings.AnswerOverrides.TryGetValue(offer.Key, out var forced))
            {
                answer = forced;
            }

            if (Settings.UnansweredKeys.Contains(offer.Key))
            {
                answer = null;
            }

            if (answer is not null && Settings.AnswersInLaterResponse.Contains(offer.Key))
            {
                _laterAnswers.Append(offer.Key).Append('=').Append(answer).Append('\0');
                Apply(offer.Key, answer);
                continue;
            }

            if (offer.Key == "MaxRecvDataSegmentLength")
            {
                InitiatorMaxRecvDataSegmentLength = int.Parse(offer.Value, CultureInfo.InvariantCulture);
            }

            if (answer is not null)
            {
                text.Append(offer.Key).Append('=').Append(answer).Append('\0');
                Apply(offer.Key, answer);
            }
        }

        if (Settings.MaxRecvDataSegmentLength is { } declared)
        {
            text.Append("MaxRecvDataSegmentLength=").Append(declared.ToString(CultureInfo.InvariantCulture)).Append('\0');
        }

        foreach (var forced in Settings.AnswerOverrides.Where(o => !offers.ContainsKey(o.Key)))
        {
            text.Append(forced.Key).Append('=').Append(forced.Value).Append('\0');
        }

        return text.ToString();

        static string Minimum(string offer, int own) => Math.Min(int.Parse(offer, CultureInfo.InvariantCulture), own).ToString(CultureInfo.InvariantCulture);

        static string Maximum(string offer, int own) => Math.Max(int.Parse(offer, CultureInfo.InvariantCulture), own).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Records the outcome of the target's own proposals that the initiator did not answer: for a Boolean AND proposal
    /// of No or an OR proposal of Yes the answer is optional (RFC 7143 6.2.2), and the proposal is the outcome.
    /// </summary>
    private void ApplyUnanswered(IEnumerable<string> proposals)
    {
        foreach (var proposal in proposals)
        {
            var separator = proposal.IndexOf('=');
            var key = proposal[..separator];
            if (!InitiatorAnswers.ContainsKey(key))
            {
                Apply(key, proposal[(separator + 1)..]);
            }
        }
    }

    /// <summary>Records the outcome of a negotiated key that the target enforces.</summary>
    private void Apply(string key, string value)
    {
        switch (key)
        {
            case "MaxBurstLength" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var length):
                MaxBurstLength = length;
                break;

            case "FirstBurstLength" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var length):
                FirstBurstLength = length;
                break;

            case "ImmediateData" when value is "Yes" or "No":
                ImmediateData = value == "Yes";
                break;
        }
    }

    private static Dictionary<string, string> ParseKeys(byte[] text)
    {
        var keys = new Dictionary<string, string>();
        foreach (var pair in Encoding.ASCII.GetString(text).Split(['\0'], StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            keys[pair[..separator]] = pair[(separator + 1)..];
        }

        return keys;
    }

    /// <summary>
    /// Reads the next SCSI Command PDU and checks it against the session: the F bit, as only immediate data may be
    /// unsolicited (InitialR2T=Yes), and immediate data within ImmediateData, FirstBurstLength and the target's
    /// MaxRecvDataSegmentLength (RFC 7143 13.11, 13.12, 13.14).
    /// </summary>
    public FakeCommand ReadCommand()
    {
        var header = ReadPdu(out var data);
        Assert.Equal(0x01, header[0] & 0x3F); // SCSI Command
        var command = new FakeCommand(header, data);
        Assert.True(command.Final, "Initiator announced unsolicited Data-Out PDUs");
        Assert.True(data.Length <= TargetMaxRecvDataSegmentLength, $"Immediate data of {data.Length} bytes, the target accepts {TargetMaxRecvDataSegmentLength}");
        Assert.True(data.Length <= FirstBurstLength, $"Immediate data of {data.Length} bytes, FirstBurstLength is {FirstBurstLength}");
        Assert.True(data.Length <= MaxBurstLength, $"Immediate data of {data.Length} bytes, MaxBurstLength is {MaxBurstLength}");
        Assert.True(data.Length <= command.ExpectedDataTransferLength, "More immediate data than the command's length");
        Assert.True(ImmediateData || data.Length == 0, "Immediate data although ImmediateData=No");
        Assert.True(command.Writes || data.Length == 0, "Immediate data on a command that does not write");
        return command;
    }

    /// <summary>
    /// The target's side of a read: sends <paramref name="data"/> in Data-In PDUs of at most
    /// <paramref name="segmentLength"/> bytes, in sequences (ended by F) of at most <paramref name="sequenceLength"/>
    /// bytes, with GOOD status in the last Data-In or in a SCSI Response after it. Both lengths must be within what was
    /// negotiated (the initiator's MaxRecvDataSegmentLength, MaxBurstLength). Data shorter than the command's Expected
    /// Data Transfer Length is signalled as a residual underflow, as RFC 7143 11.4.5.2 requires.
    /// </summary>
    /// <param name="command">The read command.</param>
    /// <param name="data">The data the target presents.</param>
    /// <param name="segmentLength">The data segment of each Data-In PDU.</param>
    /// <param name="sequenceLength">The data of each sequence.</param>
    /// <param name="statusInLastDataIn">Whether the status comes in the last Data-In rather than a SCSI Response.</param>
    /// <param name="signalUnderflow">Whether to signal data shorter than expected as a residual underflow, as RFC 7143
    /// requires; <see langword="false"/> to test a target that does not.</param>
    public void SendReadData(FakeCommand command, ReadOnlySpan<byte> data, int segmentLength, int sequenceLength, bool statusInLastDataIn, bool signalUnderflow = true)
    {
        Assert.True(command.Reads);
        Assert.True(data.Length <= command.ExpectedDataTransferLength);
        Assert.InRange(segmentLength, 1, InitiatorMaxRecvDataSegmentLength);
        Assert.InRange(sequenceLength, 1, MaxBurstLength);

        var underflow = signalUnderflow ? command.ExpectedDataTransferLength - data.Length : 0;
        var dataSN = 0u;
        for (var sequenceStart = 0; sequenceStart < data.Length; sequenceStart += sequenceLength)
        {
            var sequenceEnd = Math.Min(sequenceStart + sequenceLength, data.Length);
            for (var offset = sequenceStart; offset < sequenceEnd; offset += segmentLength)
            {
                var length = Math.Min(segmentLength, sequenceEnd - offset);
                var endOfSequence = offset + length == sequenceEnd;
                var withStatus = offset + length == data.Length && statusInLastDataIn;
                Send(DataIn(command.Header, dataSN++, offset, data.Slice(offset, length), final: endOfSequence, withStatus,
                    residualFlags: withStatus && underflow > 0 ? Underflow : (byte)0, residualCount: withStatus ? (uint)underflow : 0));
            }
        }

        if (!statusInLastDataIn || data.Length == 0)
        {
            Respond(command.Header, 0x21, ScsiStatus.Good, underflow > 0 ? Underflow : (byte)0, (uint)underflow);
        }
    }

    /// <summary>
    /// The target's side of a write whose command PDU was read with <see cref="ReadCommand"/>: asks for the data after
    /// the immediate data in R2Ts of at most <paramref name="r2tLength"/> bytes (within MaxBurstLength), and checks every
    /// Data-Out PDU against the R2T it answers and the negotiated limits: the Initiator and Target Transfer Tags and
    /// LUN, DataSN from 0 for each R2T, consecutive buffer offsets, at most the target's MaxRecvDataSegmentLength, and
    /// the F bit on exactly the last PDU of the R2T (RFC 7143 11.7, 11.8, 13.12). Then answers GOOD, unless
    /// <paramref name="respond"/> is <see langword="false"/>.
    /// </summary>
    /// <param name="command">The write command.</param>
    /// <param name="r2tLength">The Desired Data Transfer Length of each R2T (the last can be shorter).</param>
    /// <param name="stopAfter">The number of bytes to ask for in total, if not all of them.</param>
    /// <param name="respond">Whether to answer GOOD at the end.</param>
    public FakeWrite ReceiveWriteData(FakeCommand command, int r2tLength, int? stopAfter = null, bool respond = true)
    {
        Assert.True(command.Writes);
        Assert.InRange(r2tLength, 1, MaxBurstLength);

        var length = command.ExpectedDataTransferLength;
        var end = stopAfter ?? length;
        var received = new byte[length];
        command.ImmediateData.CopyTo(received, 0);

        var pdusPerR2T = new List<int>();
        var offset = command.ImmediateData.Length;
        for (var r2tSN = 0u; offset < end; r2tSN++)
        {
            var burst = Math.Min(r2tLength, end - offset);
            var ttt = _nextTargetTransferTag++;
            Send(ReadyToTransfer(command.Header, r2tSN, ttt, offset, burst));

            var burstEnd = offset + burst;
            var pdus = 0;
            for (var dataSN = 0u; offset < burstEnd; dataSN++)
            {
                var dataOut = ReadPdu(out var segment);
                Assert.Equal(0x05, dataOut[0] & 0x3F); // SCSI Data-Out
                Assert.Equal(command.Header.AsSpan(8, 8).ToArray(), dataOut.AsSpan(8, 8).ToArray()); // LUN
                Assert.Equal(command.InitiatorTaskTag, ReadUInt32(dataOut, 16));
                Assert.Equal(ttt, ReadUInt32(dataOut, 20));
                Assert.Equal(dataSN, ReadUInt32(dataOut, 36));
                Assert.Equal((uint)offset, ReadUInt32(dataOut, 40));
                Assert.InRange(segment.Length, 1, Math.Min(TargetMaxRecvDataSegmentLength, burstEnd - offset));
                segment.CopyTo(received, offset);
                offset += segment.Length;
                Assert.Equal(offset == burstEnd, (dataOut[1] & 0x80) != 0); // F on exactly the last PDU of the burst
                pdus++;
            }

            pdusPerR2T.Add(pdus);
        }

        if (respond)
        {
            Respond(command.Header, 0x21, ScsiStatus.Good);
        }

        return new FakeWrite(received, command.ImmediateData.Length, pdusPerR2T);
    }

    /// <summary>Ends a command with a SCSI Response with CHECK CONDITION and fixed-format sense data.</summary>
    public void RespondCheckCondition(FakeCommand command, byte senseKey, byte asc, byte ascq)
        => Send(CheckCondition(command.Header, senseKey, asc, ascq));

    /// <summary>Reads the next PDU, which must be a SCSI Command, and ends it with <paramref name="status"/>.</summary>
    public void RespondToCommand(ScsiStatus status)
    {
        var request = ReadPdu();
        Assert.Equal(1, request[0] & 0x3f);
        Respond(request, 0x21, status);
    }

    /// <summary>Sends a response PDU with opcode <paramref name="opcode"/> for <paramref name="request"/>, with the
    /// F bit and <paramref name="status"/>.</summary>
    public void Respond(byte[] request, byte opcode, ScsiStatus status) => Respond(request, opcode, status, 0, 0);

    /// <summary>Sends a response PDU as <see cref="Respond(byte[], byte, ScsiStatus)"/>, with residual flags
    /// (<see cref="Overflow"/>, <see cref="Underflow"/>) and a Residual Count (RFC 7143 11.4.1, 11.4.5).</summary>
    public void Respond(byte[] request, byte opcode, ScsiStatus status, byte residualFlags, uint residualCount)
    {
        var header = new byte[48];
        header[0] = opcode;
        header[1] = (byte)(0x80 | residualFlags);
        header[3] = (byte)status;
        Array.Copy(request, 16, header, 16, 4); // ITT
        Array.Copy(request, 28, header, 24, 4); // expected StatSN
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(44), residualCount);
        Send(header);
    }

    /// <summary>
    /// Runs the target's side of a test on another thread. If it fails, the initiator is cut off too, so the test
    /// reports the target's assertion instead of waiting for a response that never comes.
    /// </summary>
    public Task Run(Action script) => Task.Run(() =>
    {
        try
        {
            script();
        }
        catch
        {
            Disconnect();
            throw;
        }
    });

    /// <summary>Shuts down the sending side of the connection: the initiator reads the end of the stream.</summary>
    public void FinishSending() => _client?.Client.Shutdown(SocketShutdown.Send);

    /// <summary>Sends bytes to the initiator as they are: one or more PDUs, or part of one.</summary>
    public void Send(byte[] data)
    {
        Stream.Write(data, 0, data.Length);
        Stream.Flush();
    }

    /// <summary>Reads one PDU from the initiator and returns its 48-byte basic header segment.</summary>
    public byte[] ReadPdu() => ReadPdu(out _);

    /// <summary>Reads one PDU from the initiator and returns its 48-byte basic header segment and its data segment.</summary>
    public byte[] ReadPdu(out byte[] data)
    {
        var header = ReadExactly(48);
        var dataLength = (header[5] << 16) | (header[6] << 8) | header[7];
        data = dataLength > 0 ? ReadExactly((dataLength + 3) & ~3).AsSpan(0, dataLength).ToArray() : [];
        return header;
    }

    /// <summary>Whether the initiator sent something within <paramref name="wait"/>.</summary>
    public bool HasPendingData(TimeSpan wait)
    {
        return _client is not null && _client.Client.Poll((int)(wait.TotalMilliseconds * 1000), SelectMode.SelectRead) && _client.Available > 0;
    }

    /// <summary>Closes the connection to the initiator.</summary>
    public void Disconnect()
    {
        _client?.Close();
    }

    /// <summary>Closes the connection and stops listening.</summary>
    public void Dispose()
    {
        Disconnect();
        _listener.Stop();
    }

    private byte[] ReadExactly(int count)
    {
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = Stream.Read(buffer, read, count - read);
            if (n == 0)
            {
                throw new EndOfStreamException();
            }

            read += n;
        }

        return buffer;
    }

    private static byte[] LoginResponse(byte[] request, byte flags, string? text)
    {
        var data = text is null ? [] : Encoding.ASCII.GetBytes(text);
        var pdu = new byte[48 + ((data.Length + 3) & ~3)];
        pdu[0] = 0x23; // Login Response
        pdu[1] = flags; // T bit, CSG, NSG
        SetDataSegmentLength(pdu, data.Length);
        Array.Copy(request, 16, pdu, 16, 4); // ITT
        // DiscUtils takes the connection's initial StatSN from bytes 24-27 and checks bytes 28-31 as the StatSN
        // (0 skips the check), see LoginResponse.Parse.
        BinaryPrimitives.WriteUInt32BigEndian(pdu.AsSpan(24), 100);
        data.CopyTo(pdu, 48);
        return pdu;
    }

    /// <summary>A NOP-In (RFC 7143 11.19) with the given tags and LUN, and the next StatSN.</summary>
    public static byte[] NopIn(uint itt, uint ttt, ulong lun)
    {
        var pdu = new byte[48];
        pdu[0] = 0x20; // NOP-In
        pdu[1] = 0x80; // F
        BinaryPrimitives.WriteUInt64BigEndian(pdu.AsSpan(8), lun);
        BinaryPrimitives.WriteUInt32BigEndian(pdu.AsSpan(16), itt);
        BinaryPrimitives.WriteUInt32BigEndian(pdu.AsSpan(20), ttt);
        BinaryPrimitives.WriteUInt32BigEndian(pdu.AsSpan(24), 101); // StatSN (next)
        return pdu;
    }

    /// <summary>
    /// SCSI Data-In for <paramref name="request"/> (RFC 7143 11.7). <paramref name="final"/> (F) ends a sequence;
    /// <paramref name="withStatus"/> (S) also ends the command, with <paramref name="status"/> and, if given, residual
    /// flags and a Residual Count (11.7.3).
    /// </summary>
    public static byte[] DataIn(byte[] request, uint dataSN, int offset, ReadOnlySpan<byte> data, bool final, bool withStatus, ScsiStatus status = ScsiStatus.Good, byte residualFlags = 0, uint residualCount = 0)
    {
        var pdu = new byte[48 + ((data.Length + 3) & ~3)];
        pdu[0] = 0x25; // SCSI Data-In
        pdu[1] = (byte)((final ? 0x80 : 0) | residualFlags | (withStatus ? 0x01 : 0));
        BinaryPrimitives.WriteUInt32BigEndian(pdu.AsSpan(44), residualCount);
        SetDataSegmentLength(pdu, data.Length);
        Array.Copy(request, 16, pdu, 16, 4); // ITT
        BinaryPrimitives.WriteUInt32BigEndian(pdu.AsSpan(20), Reserved); // TTT
        if (withStatus)
        {
            pdu[3] = (byte)status;
            Array.Copy(request, 28, pdu, 24, 4); // StatSN: the one the initiator expects
        }

        BinaryPrimitives.WriteUInt32BigEndian(pdu.AsSpan(36), dataSN);
        BinaryPrimitives.WriteUInt32BigEndian(pdu.AsSpan(40), (uint)offset);
        data.CopyTo(pdu.AsSpan(48));
        return pdu;
    }

    /// <summary>
    /// R2T for <paramref name="request"/> (RFC 7143 11.8): asks for <paramref name="length"/> bytes of the command's
    /// data from <paramref name="offset"/>, to be sent with <paramref name="ttt"/>.
    /// </summary>
    public static byte[] ReadyToTransfer(byte[] request, uint r2tSN, uint ttt, int offset, int length)
    {
        var pdu = new byte[48];
        pdu[0] = 0x31; // R2T
        pdu[1] = 0x80;
        Array.Copy(request, 8, pdu, 8, 8); // LUN
        Array.Copy(request, 16, pdu, 16, 4); // ITT
        BinaryPrimitives.WriteUInt32BigEndian(pdu.AsSpan(20), ttt);
        Array.Copy(request, 28, pdu, 24, 4); // StatSN: the next one, not advanced by an R2T
        BinaryPrimitives.WriteUInt32BigEndian(pdu.AsSpan(36), r2tSN);
        BinaryPrimitives.WriteUInt32BigEndian(pdu.AsSpan(40), (uint)offset);
        BinaryPrimitives.WriteUInt32BigEndian(pdu.AsSpan(44), (uint)length);
        return pdu;
    }

    /// <summary>
    /// SCSI Response for <paramref name="request"/> with CHECK CONDITION and fixed-format sense data (SPC 4.5.3), in
    /// the data segment after its SenseLength (RFC 7143 11.4.7).
    /// </summary>
    public static byte[] CheckCondition(byte[] request, byte senseKey, byte asc, byte ascq)
    {
        var sense = new byte[18];
        sense[0] = 0x70; // current error, fixed format
        sense[2] = senseKey;
        sense[7] = 10; // additional sense length
        sense[12] = asc;
        sense[13] = ascq;

        var segment = new byte[2 + sense.Length];
        BinaryPrimitives.WriteUInt16BigEndian(segment, (ushort)sense.Length);
        sense.CopyTo(segment, 2);
        return CheckConditionWithDataSegment(request, segment);
    }

    /// <summary>
    /// SCSI Response for <paramref name="request"/> with CHECK CONDITION and <paramref name="dataSegment"/> as it is
    /// (SenseLength and sense data, RFC 7143 11.4.7), or no data segment if <see langword="null"/>, and optionally
    /// residual flags and a Residual Count: for tests of missing, malformed and unusual sense data, and residuals.
    /// </summary>
    public static byte[] CheckConditionWithDataSegment(byte[] request, byte[]? dataSegment, byte residualFlags = 0, uint residualCount = 0)
    {
        var length = dataSegment?.Length ?? 0;
        var pdu = new byte[48 + ((length + 3) & ~3)];
        pdu[0] = 0x21; // SCSI Response
        pdu[1] = (byte)(0x80 | residualFlags);
        BinaryPrimitives.WriteUInt32BigEndian(pdu.AsSpan(44), residualCount);
        pdu[3] = (byte)ScsiStatus.CheckCondition;
        SetDataSegmentLength(pdu, length);
        Array.Copy(request, 16, pdu, 16, 4); // ITT
        Array.Copy(request, 28, pdu, 24, 4); // StatSN
        dataSegment?.CopyTo(pdu, 48);
        return pdu;
    }

    /// <summary>An Asynchronous Message (RFC 7143 11.9) with the given AsyncEvent and Parameter3.</summary>
    public static byte[] AsyncMessage(byte asyncEvent, ushort parameter3)
    {
        var pdu = new byte[48];
        pdu[0] = 0x32; // Asynchronous Message
        pdu[1] = 0x80;
        BinaryPrimitives.WriteUInt32BigEndian(pdu.AsSpan(16), Reserved);
        BinaryPrimitives.WriteUInt32BigEndian(pdu.AsSpan(24), 101); // StatSN
        pdu[36] = asyncEvent;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(42), parameter3);
        return pdu;
    }

    /// <summary>A Reject (RFC 7143 11.17) with the given reason.</summary>
    public static byte[] Reject(byte reason)
    {
        // The data segment carries the header of the rejected PDU (RFC 7143 11.17.4).
        var pdu = new byte[48 + 48];
        pdu[0] = 0x3F; // Reject
        pdu[1] = 0x80;
        pdu[2] = reason;
        SetDataSegmentLength(pdu, 48);
        BinaryPrimitives.WriteUInt32BigEndian(pdu.AsSpan(16), Reserved);
        BinaryPrimitives.WriteUInt32BigEndian(pdu.AsSpan(24), 101); // StatSN
        return pdu;
    }

    /// <summary>A big-endian 32-bit field of a PDU.</summary>
    public static uint ReadUInt32(byte[] buffer, int offset) => BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(offset));

    private static void SetDataSegmentLength(byte[] pdu, int length)
    {
        pdu[5] = (byte)(length >> 16);
        pdu[6] = (byte)(length >> 8);
        pdu[7] = (byte)length;
    }
}
