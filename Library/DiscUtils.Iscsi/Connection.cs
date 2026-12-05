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

using DiscUtils.Streams;
using DiscUtils.Streams.Compatibility;
using LTRData.Extensions.Buffers;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace DiscUtils.Iscsi;

internal sealed class Connection : IDisposable
{
    private readonly Authenticator[] _authenticators;

    /// <summary>
    /// The set of all 'parameters' we've negotiated.
    /// </summary>
    private readonly Dictionary<string, string> _negotiatedParameters;

    /// <summary>The negotiated keys of this connection that DiscUtils proposed and the target has not answered yet.</summary>
    private readonly HashSet<string> _unansweredProposals = [];

    private readonly NetworkStream _stream;

    /// <summary>
    /// Semaphore to synchronize access to the network stream. NOP-Out responses from the
    /// keepalive timer and normal Send/ReadPdu traffic must not interleave.
    /// </summary>
    private readonly SemaphoreSlim _streamSemaphore = new(1, 1);

    /// <summary>
    /// Timer that periodically sends NOP-Out pings to keep the iSCSI session alive.
    /// </summary>
    private Timer _keepAliveTimer;

    /// <summary>
    /// Why this connection can no longer be used, or <see langword="null"/> while it is healthy. Set (once) by
    /// <see cref="Fault"/> when the PDU stream may be out of step with the target - a PDU we cannot process, a
    /// partially received PDU, or an error or cancellation in the middle of a command - after which every
    /// further operation fails with an <see cref="IscsiException"/> that wraps this reason. An active
    /// operation can also be faulted by its cancellation callback, which closes the transport to interrupt I/O.
    /// </summary>
    private Exception _fault;

    /// <summary>Set by <see cref="Close"/>; keepalive callbacks still queued after that do nothing.</summary>
    private bool _closed;

    /// <summary>
    /// How often the keepalive timer runs (<see cref="KeepAliveTickAsync()"/>). Internal so tests can disable
    /// the timer (<see cref="Timeout.InfiniteTimeSpan"/>) and drive ticks deterministically.
    /// </summary>
    internal static TimeSpan KeepAliveInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Total time available for one idle exchange, including the receive and both NOP-Out writes.
    /// </summary>
    internal static TimeSpan IdleOperationTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Test hook: whether bytes from the target are waiting to be read, so a test can wait until what the target sent
    /// has actually arrived before driving a keepalive tick.
    /// </summary>
    internal bool HasIncomingData => _stream.DataAvailable;

    public Connection(Session session, TargetAddress address, Authenticator[] authenticators)
    {
        Session = session;
        _authenticators = authenticators;

        var client = new TcpClient(address.NetworkAddress, address.NetworkPort)
        {
            NoDelay = true
        };

        var socket = client.Client;

        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);

#if NET5_0_OR_GREATER
        // Linux-only options (no-op on Windows before .NET 7)
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 15); // seconds
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
#endif

        _stream = client.GetStream();

        Id = session.NextConnectionId();

        // Default negotiated values
        HeaderDigest = Digest.None;
        DataDigest = Digest.None;
        InitiatorMaxRecvDataSegmentLength = DefaultInitiatorMaxRecvDataSegmentLength;
        TargetMaxRecvDataSegmentLength = DefaultMaxRecvDataSegmentLength;

        _negotiatedParameters = [];
        try
        {
            NegotiateSecurity();
            NegotiateFeatures();
        }
        catch
        {
            // A failed login leaves nothing that could use the connection.
            _stream.Dispose();
            throw;
        }

        // Start keepalive timer after login completes. Every KeepAliveInterval (10 s) it answers target
        // NOP-In pings that arrived while idle and sends a NOP-Out, so the target doesn't time the session out.
        _keepAliveTimer = new Timer(callback: KeepAliveCallback,
                                    state: null,
                                    dueTime: KeepAliveInterval,
                                    period: KeepAliveInterval);
    }

    internal LoginStages CurrentLoginStage { get; private set; } = LoginStages.SecurityNegotiation;

    internal uint ExpectedStatusSequenceNumber { get; private set; } = 1;

    internal ushort Id { get; }

    internal LoginStages NextLoginStage => CurrentLoginStage switch
    {
        LoginStages.SecurityNegotiation => LoginStages.LoginOperationalNegotiation,
        LoginStages.LoginOperationalNegotiation => LoginStages.FullFeaturePhase,
        _ => LoginStages.FullFeaturePhase,
    };

    internal Session Session { get; }

    public void Dispose()
    {
        Close(LogoutReason.CloseConnection);
    }

    public void Close(LogoutReason reason)
    {
        _streamSemaphore.Wait();
        try
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            _keepAliveTimer?.Dispose();
            _keepAliveTimer = null;

            if (_fault is not null)
            {
                return; // Fault already closed the transport.
            }

            try
            {
                var req = new LogoutRequest(this);
                var packet = req.GetBytes(reason);
                _stream.Write(packet, 0, packet.Length);
                _stream.Flush();

                var pdu = ReadPdu();
                var resp = ParseResponse<LogoutResponse>(pdu);

                if (resp.Response != LogoutResponseCode.ClosedSuccessfully)
                {
                    throw new InvalidProtocolException($"Target indicated failure during logout: {resp.Response}");
                }
            }
            catch (EndOfStreamException)
            {
                // Target may have already closed the connection.
            }
            catch (IOException ex) when (ex.InnerException is SocketException)
            {
                // A target that closed first need not acknowledge logout.
            }
            finally
            {
                _stream.Dispose();
            }
        }
        finally
        {
            _streamSemaphore.Release();
        }
    }

    /// <summary>
    /// Timer callback. <see cref="KeepAliveTickAsync()"/> handles every failure itself (by faulting the
    /// connection); the catch-all is a last line of defence, because an exception escaping an
    /// <see langword="async void"/> method on the thread pool would terminate the hosting process.
    /// </summary>
    private async void KeepAliveCallback(object _)
    {
        try
        {
            await KeepAliveTickAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"iSCSI keepalive failed unexpectedly: {ex}");
        }
    }

    /// <summary>
    /// Gives a single idle exchange an overall deadline. Bytes arriving in fragments never restart it.
    /// </summary>
    internal async Task KeepAliveTickAsync()
    {
        using var timeout = new CancellationTokenSource(IdleOperationTimeout);
        await KeepAliveTickAsync(timeout.Token).ConfigureAwait(false);
    }

    internal async Task KeepAliveTickAsync(CancellationToken deadline)
    {
        if (!_streamSemaphore.Wait(0))
        {
            return;
        }

        try
        {
            if (_closed || _fault is not null || deadline.IsCancellationRequested)
            {
                return;
            }

            // NetworkStream cancellation on legacy runtimes cannot interrupt every pending operation.
            // Closing the transport also interrupts the synchronous reply in HandleNopIn. Disarming
            // this callback before releasing the semaphore keeps it from closing a later command.
            const string timeoutMessage = "The iSCSI idle exchange exceeded its deadline";
            using var abort = deadline.Register(() => Fault(new TimeoutException(timeoutMessage)));
            try
            {
                // Leave any subsequent PDU untouched for a command, logout or the next tick.
                if (_stream.DataAvailable)
                {
                    var pdu = await ProtocolDataUnit.ReadFromAsync(_stream, HeaderDigest != Digest.None,
                        DataDigest != Digest.None, deadline).ConfigureAwait(false);
                    if (!HandleUnsolicitedPdu(pdu))
                    {
                        throw new InvalidProtocolException($"Target sent an unexpected {pdu.OpCode} PDU while no command was outstanding");
                    }
                }

                await SendNopOutAsync(deadline).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (deadline.IsCancellationRequested)
            {
                Fault(new TimeoutException(timeoutMessage, ex));
            }
        }
        catch (Exception ex)
        {
            Fault(ex);
        }
        finally
        {
            _streamSemaphore.Release();
        }
    }

    /// <summary>
    /// Handles the PDUs a target may send at any time, not just in response to a command. A NOP-In is processed and
    /// <see langword="true"/> returned; an Asynchronous Message or Reject faults the connection and throws; any other
    /// PDU is left to the caller (<see langword="false"/>).
    /// <para>
    /// DiscUtils does not implement what RFC 7143 requires in response to Asynchronous Messages (11.9.1: e.g. log
    /// out within Parameter3 seconds for a Logout Request, a Text Request for a Negotiation Request, treat the
    /// connection as failed for drop notifications) or to a Reject (7.3: plug the CmdSN gap, recover). Both also
    /// advance StatSN (11.9, 11.17.3). Rather than silently discarding them - which used to happen in the command path
    /// too, and later failed with a confusing StatSN mismatch - the connection is closed with an exception that says
    /// what the target sent.
    /// </para>
    /// </summary>
    private bool HandleUnsolicitedPdu(ProtocolDataUnit pdu)
    {
        switch (pdu.OpCode)
        {
            case OpCode.NopIn:
                HandleNopIn(pdu);
                return true;

            case OpCode.AsynchronousMessage:
                throw Fault(new IscsiException($"Target sent an Asynchronous Message ({DescribeAsyncEvent(pdu.HeaderData)}), which DiscUtils does not support"));

            case OpCode.Reject:
                var reject = new RejectPacket();
                reject.Parse(pdu);
                throw Fault(new IscsiException($"Target sent reject packet, reason {reject.Reason}"));

            default:
                return false;
        }
    }

    private static string DescribeAsyncEvent(byte[] header)
    {
        // RFC 7143 11.9: AsyncEvent at byte 36, AsyncVCode at 37, Parameter1/2/3 at 38/40/42.
        var asyncEvent = header[36];
        var parameter3 = EndianUtilities.ToUInt16BigEndian(header, 42);
        return asyncEvent switch
        {
            0 => "AsyncEvent 0, SCSI asynchronous event",
            1 => $"AsyncEvent 1, Logout Request within {parameter3} s",
            2 => "AsyncEvent 2, Connection Drop Notification",
            3 => "AsyncEvent 3, Session Drop Notification",
            4 => $"AsyncEvent 4, Negotiation Request within {parameter3} s",
            5 => "AsyncEvent 5, Task Termination",
            >= 248 => $"AsyncEvent {asyncEvent}, vendor-specific, AsyncVCode {header[37]}",
            _ => $"AsyncEvent {asyncEvent}, unassigned",
        };
    }

    /// <summary>
    /// Marks the connection as unusable and closes the TCP connection (RFC 7143 7.7 requires that for format
    /// errors; for the other reasons the PDU stream can no longer be trusted either). Idempotent: the first reason
    /// is kept. Called by the semaphore owner or its in-flight cancellation callback.
    /// </summary>
    private Exception Fault(Exception reason)
    {
        if (Interlocked.CompareExchange(ref _fault, reason, null) is null)
        {
            _keepAliveTimer?.Dispose();
            _keepAliveTimer = null;
            _stream.Dispose();
        }

        return reason;
    }

    /// <summary>
    /// Throws if the connection has faulted. Must be called with <see cref="_streamSemaphore"/> held.
    /// </summary>
    private void ThrowIfFaulted()
    {
        if (_fault is not null)
        {
            throw new IscsiException($"The iSCSI connection can no longer be used: {_fault.Message}", _fault);
        }
    }

    private byte[] nopOut;

    /// <summary>
    /// Sends an initiator-initiated NOP-Out with ITT=0xFFFFFFFF and TTT=0xFFFFFFFF.
    /// This is a "ping" that keeps the iSCSI session alive without requiring a response.
    /// </summary>
    private async ValueTask SendNopOutAsync(CancellationToken deadline)
    {
        if (nopOut is null)
        {
            nopOut = new byte[48];

            // Byte 0: Immediate (0x40) | OpCode NopOut (0x00)
            nopOut[0] = 0x40;
            // Byte 1: Final bit
            nopOut[1] = 0x80;
            // Bytes 16-19: ITT = 0xFFFFFFFF (no response expected)
            EndianUtilities.WriteBytesBigEndian(0xFFFFFFFF, nopOut, 16);
            // Bytes 20-23: TTT = 0xFFFFFFFF
            EndianUtilities.WriteBytesBigEndian(0xFFFFFFFF, nopOut, 20);
        }

        // Bytes 24-27: CmdSN (not incremented for immediate PDUs)
        EndianUtilities.WriteBytesBigEndian(Session.CommandSequenceNumber, nopOut, 24);
        // Bytes 28-31: ExpStatSN
        EndianUtilities.WriteBytesBigEndian(ExpectedStatusSequenceNumber, nopOut, 28);

        await _stream.WriteAsync(nopOut, deadline).ConfigureAwait(false);

        await _stream.FlushAsync(deadline).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends an SCSI command (aka task) to a LUN via the connected target.
    /// </summary>
    /// <param name="cmd">The command to send.</param>
    /// <param name="outBuffer">The data to send with the command.</param>
    /// <param name="inBuffer">The buffer to fill with returned data.</param>
    /// <param name="fixedLength">Whether the command must transfer exactly its buffer, as a READ or WRITE of whole blocks
    /// must; otherwise a legitimately shorter transfer (such as INQUIRY's) returns fewer bytes.</param>
    /// <returns>The number of bytes the target transferred (see <see cref="CommandTransfer.Result"/>).</returns>
    /// <exception cref="NotSupportedException">Both buffers are non-empty: bidirectional commands are not supported.</exception>
    /// <exception cref="ScsiCommandException">The target completed the command with an error status.</exception>
    /// <exception cref="InvalidProtocolException">The target broke the protocol (RFC 7143 7.7); the connection is
    /// faulted.</exception>
    /// <exception cref="IscsiException">The target did not complete the command, or, with
    /// <paramref name="fixedLength"/>, completed it without transferring all the data (the connection stays usable);
    /// or the connection failed or had already failed. The type alone does not tell these apart (see
    /// <see cref="CommandTransfer"/>).</exception>
    /// <remarks>
    /// The protocol state of the command is in <see cref="CommandTransfer"/>, shared with
    /// <see cref="SendAsync(ScsiCommand, ReadOnlyMemory{byte}, Memory{byte}, bool, CancellationToken)"/>. A
    /// command the target completed, successfully or not, leaves the connection usable. A failure before the target
    /// ended the command (I/O, cancellation), and any format error in a PDU from the target (RFC 7143 7.7, including
    /// its final PDU), fault the connection: the rest of the command's PDUs may still arrive, or the target cannot be
    /// trusted to keep the PDU stream in step.
    /// </remarks>
    public int Send(ScsiCommand cmd, ReadOnlySpan<byte> outBuffer, Span<byte> inBuffer, bool fixedLength = false)
    {
        CommandTransfer.ThrowIfBidirectional(outBuffer.Length, inBuffer.Length);

        _streamSemaphore.Wait();

        CommandTransfer transfer = null;
        try
        {
            ThrowIfFaulted();

            for (var attempt = 0; ; attempt++)
            {
                transfer = new CommandTransfer(this, cmd, outBuffer.Length, inBuffer.Length, firstAttempt: attempt == 0, fixedLength);
                try
                {
                    var packet = transfer.GetCommandPdu(outBuffer);
                    _stream.Write(packet, 0, packet.Length);
                    _stream.Flush();

                    CommandTransfer.Step step;
                    do
                    {
                        var pdu = ReadPdu();
                        step = transfer.Process(pdu, ParseResponse<BaseResponse>(pdu), inBuffer);

                        if (step == CommandTransfer.Step.SendData)
                        {
                            for (var dataOut = transfer.GetNextDataOut(outBuffer); dataOut != null; dataOut = transfer.GetNextDataOut(outBuffer))
                            {
                                _stream.Write(dataOut, 0, dataOut.Length);
                            }

                            _stream.Flush();
                        }
                    }
                    while (step is CommandTransfer.Step.ReadNext or CommandTransfer.Step.SendData);

                    if (step == CommandTransfer.Step.Completed)
                    {
                        return transfer.Result;
                    }
                }
                finally
                {
                    Session.NextTaskTag();
                    Session.NextCommandSequenceNumber();
                }
            }
        }
        catch (Exception ex) when (transfer is not { IsComplete: true })
        {
            // Only once the target has ended the command (CommandTransfer.IsComplete) is the PDU stream known to be in
            // step: otherwise (I/O error, protocol error, unsupported PDU) this command's remaining PDUs may still
            // arrive, and a later command would take them for its own.
            Fault(ex);
            throw;
        }
        finally
        {
            _streamSemaphore.Release();
        }
    }

    /// <summary>
    /// Sends an SCSI command (aka task) to a LUN via the connected target.
    /// </summary>
    /// <param name="cmd">The command to send.</param>
    /// <param name="outBuffer">The data to send with the command.</param>
    /// <param name="inBuffer">The buffer to fill with returned data.</param>
    /// <param name="cancellationToken">Cancels the command; once it has been sent, that also faults the
    /// connection, as its response is still on its way.</param>
    /// <returns>The number of bytes the target transferred (see <see cref="CommandTransfer.Result"/>).</returns>
    /// <exception cref="NotSupportedException">Both buffers are non-empty: bidirectional commands are not supported.</exception>
    /// <exception cref="ScsiCommandException">The target completed the command with an error status.</exception>
    /// <exception cref="IscsiException">As for <see cref="Send"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <remarks>The same protocol handling as <see cref="Send"/>, with asynchronous I/O.</remarks>
    public ValueTask<int> SendAsync(ScsiCommand cmd, ReadOnlyMemory<byte> outBuffer, Memory<byte> inBuffer, CancellationToken cancellationToken)
        => SendAsync(cmd, outBuffer, inBuffer, fixedLength: false, cancellationToken);

    /// <summary>
    /// Sends an SCSI command (aka task) to a LUN via the connected target, as
    /// <see cref="SendAsync(ScsiCommand, ReadOnlyMemory{byte}, Memory{byte}, CancellationToken)"/>.
    /// </summary>
    /// <param name="cmd">The command to send.</param>
    /// <param name="outBuffer">The data to send with the command.</param>
    /// <param name="inBuffer">The buffer to fill with returned data.</param>
    /// <param name="fixedLength">As for <see cref="Send"/>.</param>
    /// <param name="cancellationToken">As for
    /// <see cref="SendAsync(ScsiCommand, ReadOnlyMemory{byte}, Memory{byte}, CancellationToken)"/>.</param>
    /// <returns>The number of bytes the target transferred (see <see cref="CommandTransfer.Result"/>).</returns>
    public async ValueTask<int> SendAsync(ScsiCommand cmd, ReadOnlyMemory<byte> outBuffer, Memory<byte> inBuffer, bool fixedLength, CancellationToken cancellationToken)
    {
        CommandTransfer.ThrowIfBidirectional(outBuffer.Length, inBuffer.Length);

        await _streamSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);

        CancellationTokenRegistration abort = default;
        CommandTransfer transfer = null;
        try
        {
            ThrowIfFaulted();

            for (var attempt = 0; ; attempt++)
            {
                transfer = new CommandTransfer(this, cmd, outBuffer.Length, inBuffer.Length, firstAttempt: attempt == 0, fixedLength);
                try
                {
                    var packet = transfer.GetCommandPdu(outBuffer.Span);

                    // Desktop NetworkStream can ignore cancellation once I/O has started. Arm the
                    // transport abort only after acquiring the semaphore and preparing the first request.
                    if (attempt == 0 && cancellationToken.CanBeCanceled)
                    {
                        abort = cancellationToken.Register(() => Fault(new OperationCanceledException(cancellationToken)));
                    }

                    await _stream.WriteAsync(packet, cancellationToken).ConfigureAwait(false);
                    await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);

                    CommandTransfer.Step step;
                    do
                    {
                        var pdu = await ReadPduAsync(cancellationToken).ConfigureAwait(false);
                        step = transfer.Process(pdu, ParseResponse<BaseResponse>(pdu), inBuffer.Span);

                        if (step == CommandTransfer.Step.SendData)
                        {
                            for (var dataOut = transfer.GetNextDataOut(outBuffer.Span); dataOut != null; dataOut = transfer.GetNextDataOut(outBuffer.Span))
                            {
                                await _stream.WriteAsync(dataOut, cancellationToken).ConfigureAwait(false);
                            }

                            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                        }
                    }
                    while (step is CommandTransfer.Step.ReadNext or CommandTransfer.Step.SendData);

                    if (step == CommandTransfer.Step.Completed)
                    {
                        return transfer.Result;
                    }
                }
                finally
                {
                    Session.NextTaskTag();
                    Session.NextCommandSequenceNumber();
                }
            }
        }
        catch (Exception ex) when ((ex is IOException or ObjectDisposedException) && _fault is OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("The iSCSI command was cancelled", ex, cancellationToken);
        }
        catch (Exception ex) when (transfer is not { IsComplete: true })
        {
            // As in Send. This includes cancellation: once the command has been sent, its response is still on
            // its way, and a later command on this connection would read it as its own.
            Fault(ex);
            throw;
        }
        finally
        {
            abort.Dispose();
            _streamSemaphore.Release();
        }
    }

    public T Send<T>(ScsiCommand cmd, ReadOnlySpan<byte> buffer, int expected)
        where T : ScsiResponse, new()
    {
        var tempBuffer = ArrayPool<byte>.Shared.Rent(expected);
        try
        {
            var numRead = Send(cmd, buffer, tempBuffer.AsSpan(0, expected));

            var result = new T();
            result.ReadFrom(tempBuffer, 0, numRead);
            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(tempBuffer);
        }
    }

    public IEnumerable<TargetInfo> EnumerateTargets()
    {
        var resp = SendTargets();
        var buffer = new TextBuffer();
        if (resp.TextData != null)
        {
            buffer.ReadFrom(resp.TextData, 0, resp.TextData.Length);
        }

        string currentTarget = null;
        List<TargetAddress> currentAddresses = null;
        foreach (var line in buffer.Lines)
        {
            if (currentTarget == null)
            {
                if (line.Key != TargetNameParameter)
                {
                    throw new InvalidProtocolException($"Unexpected response parameter {line.Key} expected {TargetNameParameter}");
                }

                currentTarget = line.Value;
                currentAddresses = [];
            }
            else if (line.Key == TargetNameParameter)
            {
                yield return new TargetInfo(currentTarget, currentAddresses.ToArray());
                currentTarget = line.Value;
                currentAddresses.Clear();
            }
            else if (line.Key == TargetAddressParameter)
            {
                currentAddresses.Add(TargetAddress.Parse(line.Value));
            }
        }

        if (currentTarget != null)
        {
            yield return new TargetInfo(currentTarget, currentAddresses.ToArray());
        }
    }

    // Serialize discovery I/O with commands and the idle receiver. Release the semaphore before
    // yielding any TargetInfo, since the caller controls the lifetime of the enumeration.
    private TextResponse SendTargets()
    {
        _streamSemaphore.Wait();
        try
        {
            ThrowIfFaulted();
            var parameters = new TextBuffer();
            parameters.Add(SendTargetsParameter, "All");

            var paramBuffer = ArrayPool<byte>.Shared.Rent(parameters.Size);
            try
            {
                parameters.WriteTo(paramBuffer, 0);

                var req = new TextRequest(this);
                var packet = req.GetBytes(0, paramBuffer, 0, parameters.Size, true);
                _stream.Write(packet, 0, packet.Length);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(paramBuffer);
            }

            _stream.Flush();

            var pdu = ReadPdu();
            return ParseResponse<TextResponse>(pdu);
        }
        catch (Exception ex)
        {
            Fault(ex);
            throw;
        }
        finally
        {
            _streamSemaphore.Release();
        }
    }

    internal void SeenStatusSequenceNumber(uint number)
    {
        if (number != 0 && number != ExpectedStatusSequenceNumber)
        {
            throw new InvalidProtocolException($"Unexpected status sequence number {number}, expected {ExpectedStatusSequenceNumber}");
        }

        // RFC 3720: StatSN stays constant during Login Phase, only increments in Full Feature Phase
        if (CurrentLoginStage == LoginStages.FullFeaturePhase)
        {
            ExpectedStatusSequenceNumber = number + 1;
        }
    }

    private void NegotiateSecurity()
    {
        CurrentLoginStage = LoginStages.SecurityNegotiation;

        //
        // Establish the contents of the request
        //
        var parameters = new TextBuffer();

        GetParametersToNegotiate(parameters, KeyUsagePhase.SecurityNegotiation, Session.SessionType);
        Session.GetParametersToNegotiate(parameters, KeyUsagePhase.SecurityNegotiation);

        var authParam = _authenticators[0].Identifier;
        for (var i = 1; i < _authenticators.Length; ++i)
        {
            authParam += $",{_authenticators[i].Identifier}";
        }

        parameters.Add(AuthMethodParameter, authParam);

        //
        // Send the request...
        //
        var paramBuffer = ArrayPool<byte>.Shared.Rent(parameters.Size);
        try
        {
            parameters.WriteTo(paramBuffer, 0);

            var req = new LoginRequest(this);
            var packet = req.GetBytes(paramBuffer, 0, parameters.Size, true);

            _stream.Write(packet, 0, packet.Length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(paramBuffer);
        }

        _stream.Flush();

        //
        // Read the response...
        //
        var settings = new TextBuffer();

        var pdu = ReadPdu();
        var resp = ParseResponse<LoginResponse>(pdu);

        if (resp.StatusCode != LoginStatusCode.Success)
        {
            if (resp.TextData != null && resp.TextData.Length > 0)
            {
                var tempSettings = new TextBuffer();
                tempSettings.ReadFrom(resp.TextData, 0, resp.TextData.Length);

                throw new LoginException($"iSCSI Target indicated login failure: {resp.StatusCode}: {string.Join(", ", tempSettings.Lines.Select(line => $"{line.Key} = {line.Value}"))}");
            }

            throw new LoginException($"iSCSI Target indicated login failure: {resp.StatusCode}");
        }

        if (resp.Continue)
        {
            var ms = new MemoryStream();
            ms.Write(resp.TextData, 0, resp.TextData.Length);

            while (resp.Continue)
            {
                pdu = ReadPdu();
                resp = ParseResponse<LoginResponse>(pdu);
                ms.Write(resp.TextData, 0, resp.TextData.Length);
            }

            settings.ReadFrom(ms.AsSpan());
        }
        else if (resp.TextData != null)
        {
            settings.ReadFrom(resp.TextData, 0, resp.TextData.Length);
        }

        Authenticator authenticator = null;
        for (var i = 0; i < _authenticators.Length; ++i)
        {
            if (settings[AuthMethodParameter] == _authenticators[i].Identifier)
            {
                authenticator = _authenticators[i];
                break;
            }
        }

        settings.Remove(AuthMethodParameter);
        settings.Remove("TargetPortalGroupTag");

        if (authenticator == null)
        {
            throw new LoginException($"iSCSI Target specified an unsupported authentication method: {settings[AuthMethodParameter]}");
        }

        parameters = new TextBuffer();
        ConsumeParameters(settings, parameters);

        while (!resp.Transit)
        {
            //
            // Send the request...
            //
            parameters = new TextBuffer();
            authenticator.GetParameters(parameters);

            paramBuffer = ArrayPool<byte>.Shared.Rent(parameters.Size);
            try
            {
                parameters.WriteTo(paramBuffer, 0);

                var req = new LoginRequest(this);
                var packet = req.GetBytes(paramBuffer, 0, parameters.Size, true);

                _stream.Write(packet, 0, packet.Length);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(paramBuffer);
            }

            _stream.Flush();

            //
            // Read the response...
            //
            settings = new TextBuffer();

            pdu = ReadPdu();
            resp = ParseResponse<LoginResponse>(pdu);

            if (resp.StatusCode != LoginStatusCode.Success)
            {
                throw new LoginException($"iSCSI Target indicated login failure: {resp.StatusCode}");
            }

            if (resp.TextData != null && resp.TextData.Length != 0)
            {
                if (resp.Continue)
                {
                    var ms = new MemoryStream();
                    ms.Write(resp.TextData, 0, resp.TextData.Length);

                    while (resp.Continue)
                    {
                        pdu = ReadPdu();
                        resp = ParseResponse<LoginResponse>(pdu);
                        ms.Write(resp.TextData, 0, resp.TextData.Length);
                    }

                    settings.ReadFrom(ms.AsSpan());
                }
                else
                {
                    settings.ReadFrom(resp.TextData, 0, resp.TextData.Length);
                }

                authenticator.SetParameters(settings);
            }
        }

        if (resp.NextStage != NextLoginStage)
        {
            throw new LoginException($"iSCSI Target wants to transition to a different login stage: {resp.NextStage} (expected: {NextLoginStage})");
        }

        CurrentLoginStage = resp.NextStage;
    }

    private void NegotiateFeatures()
    {
        //
        // Send the request...
        //
        var parameters = new TextBuffer();
        GetParametersToNegotiate(parameters, KeyUsagePhase.OperationalNegotiation, Session.SessionType);
        Session.GetParametersToNegotiate(parameters, KeyUsagePhase.OperationalNegotiation);

        var paramBuffer = ArrayPool<byte>.Shared.Rent(parameters.Size);
        try
        {
            parameters.WriteTo(paramBuffer, 0);

            var req = new LoginRequest(this);
            var packet = req.GetBytes(paramBuffer, 0, parameters.Size, true);

            _stream.Write(packet, 0, packet.Length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(paramBuffer);
        }

        _stream.Flush();

        //
        // Read the response...
        //
        var settings = new TextBuffer();

        var pdu = ReadPdu();
        var resp = ParseResponse<LoginResponse>(pdu);

        if (resp.StatusCode != LoginStatusCode.Success)
        {
            throw new LoginException($"iSCSI Target indicated login failure: {resp.StatusCode}");
        }

        if (resp.Continue)
        {
            var ms = new MemoryStream();
            ms.Write(resp.TextData, 0, resp.TextData.Length);

            while (resp.Continue)
            {
                pdu = ReadPdu();
                resp = ParseResponse<LoginResponse>(pdu);
                ms.Write(resp.TextData, 0, resp.TextData.Length);
            }

            settings.ReadFrom(ms.AsSpan());
        }
        else if (resp.TextData != null)
        {
            settings.ReadFrom(resp.TextData, 0, resp.TextData.Length);
        }

        parameters = new TextBuffer();
        ConsumeParameters(settings, parameters);
        ThrowIfAnswersFollowTransit(resp, parameters);

        while (!resp.Transit)
        {
            paramBuffer = ArrayPool<byte>.Shared.Rent(parameters.Size);
            try
            {
                parameters.WriteTo(paramBuffer, 0);

                var req = new LoginRequest(this);
                var packet = req.GetBytes(paramBuffer, 0, parameters.Size, true);

                _stream.Write(packet, 0, packet.Length);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(paramBuffer);
            }

            _stream.Flush();

            //
            // Read the response...
            //
            settings = new TextBuffer();

            pdu = ReadPdu();
            resp = ParseResponse<LoginResponse>(pdu);

            if (resp.StatusCode != LoginStatusCode.Success)
            {
                throw new LoginException($"iSCSI Target indicated login failure: {resp.StatusCode}");
            }

            parameters = new TextBuffer();

            if (resp.TextData != null)
            {
                if (resp.Continue)
                {
                    var ms = new MemoryStream();
                    ms.Write(resp.TextData, 0, resp.TextData.Length);

                    while (resp.Continue)
                    {
                        pdu = ReadPdu();
                        resp = ParseResponse<LoginResponse>(pdu);
                        ms.Write(resp.TextData, 0, resp.TextData.Length);
                    }

                    settings.ReadFrom(ms.AsSpan());
                }
                else
                {
                    settings.ReadFrom(resp.TextData, 0, resp.TextData.Length);
                }

                ConsumeParameters(settings, parameters);
            }

            ThrowIfAnswersFollowTransit(resp, parameters);
        }

        // The stage is over: a proposal the target never answered has no outcome, which must not be taken for its
        // acceptance (RFC 7143 6.2, 6.2.2).
        Session.CompleteNegotiation();
        CompleteNegotiation();

        if (resp.NextStage != NextLoginStage)
        {
            throw new LoginException($"iSCSI Target wants to transition to a different login stage: {resp.NextStage} (expected: {NextLoginStage})");
        }

        CurrentLoginStage = resp.NextStage;

        // Initialize ExpectedStatusSequenceNumber for Full Feature Phase
        // Some targets (like TrueNAS) use TargetTransferTag+1 as the starting StatSN
        if (CurrentLoginStage == LoginStages.FullFeaturePhase)
        {
            var initialStatSN = resp.TargetTransferTag + 1;
            ExpectedStatusSequenceNumber = initialStatSN;
        }
    }

    private ProtocolDataUnit ReadPdu()
    {
        const int MaxNopInRetries = 16;
        for (var nopCount = 0; ; nopCount++)
        {
            var pdu = ProtocolDataUnit.ReadFrom(_stream, HeaderDigest != Digest.None, DataDigest != Digest.None);

            // NOP-In is handled (a target ping is answered) and we read on; Asynchronous Message and Reject fault the
            // connection and throw (see HandleUnsolicitedPdu).
            if (pdu.OpCode == OpCode.NopIn && nopCount >= MaxNopInRetries)
            {
                throw new InvalidProtocolException($"Received {nopCount} consecutive NOP-In PDUs without a command response");
            }

            if (HandleUnsolicitedPdu(pdu))
            {
                continue;
            }

            return pdu;
        }
    }

    private async ValueTask<ProtocolDataUnit> ReadPduAsync(CancellationToken cancellationToken)
    {
        const int MaxNopInRetries = 16;
        for (var nopCount = 0; ; nopCount++)
        {
            var pdu = await ProtocolDataUnit.ReadFromAsync(_stream, HeaderDigest != Digest.None, DataDigest != Digest.None, cancellationToken).ConfigureAwait(false);

            if (pdu.OpCode == OpCode.NopIn && nopCount >= MaxNopInRetries)
            {
                throw new InvalidProtocolException($"Received {nopCount} consecutive NOP-In PDUs without a command response");
            }

            if (HandleUnsolicitedPdu(pdu))
            {
                continue;
            }

            return pdu;
        }
    }

    /// <summary>
    /// Processes a NOP-In (RFC 7143 11.19). Its Initiator Task Tag (ITT) and Target Transfer Tag (TTT) say what it is:
    /// <list type="bullet">
    /// <item>ITT 0xffffffff, TTT valid: a target ping. The initiator MUST answer with a NOP-Out that copies the TTT
    /// and the LUN (11.18, 11.18.2), with ITT 0xffffffff, the I bit set and the current CmdSN, not advanced (11.18.1).</item>
    /// <item>ITT 0xffffffff, TTT 0xffffffff: a one-way update (e.g. of MaxCmdSN, 11.4.11) that wants no reply; the
    /// initiator SHOULD NOT send one (11.18).</item>
    /// <item>ITT valid, TTT 0xffffffff: the echo of an initiator ping. DiscUtils never sends a NOP-Out with a valid ITT
    /// (its keepalive uses ITT 0xffffffff, so the target sends no echo), so this cannot be legitimate here; and unlike the
    /// other kinds it would advance StatSN, so the connection is faulted rather than letting StatSN tracking drift.</item>
    /// <item>ITT valid, TTT valid: a format error (7.7), which MUST terminate the connection.</item>
    /// </list>
    /// A NOP-In with ITT 0xffffffff does not advance StatSN (11.19.2), so SeenStatusSequenceNumber is not called: its
    /// StatSN is the one the next real response will carry. (DiscUtils does not track ExpCmdSN/MaxCmdSN from any PDU,
    /// so the command window a one-way NOP-In may announce is not used either.)
    /// </summary>
    private void HandleNopIn(ProtocolDataUnit pdu)
    {
        var headerData = pdu.HeaderData;

        // ITT at offset 16, TTT at offset 20
        var initiatorTaskTag = EndianUtilities.ToUInt32BigEndian(headerData.AsSpan(16));
        var targetTransferTag = EndianUtilities.ToUInt32BigEndian(headerData.AsSpan(20));

        if (initiatorTaskTag != 0xFFFFFFFF)
        {
            throw Fault(targetTransferTag != 0xFFFFFFFF
                ? new InvalidProtocolException($"Target sent a NOP-In with both a valid Initiator Task Tag (0x{initiatorTaskTag:X8}) and a valid Target Transfer Tag (0x{targetTransferTag:X8}), a format error (RFC 7143 7.7)")
                : new InvalidProtocolException($"Target sent a NOP-In response (Initiator Task Tag 0x{initiatorTaskTag:X8}) to a ping that was never sent"));
        }

        if (targetTransferTag == 0xFFFFFFFF)
        {
            // One-way NOP-In: no reply wanted.
            return;
        }

        // LUN at offset 8
        var lun = EndianUtilities.ToUInt64BigEndian(headerData.AsSpan(8));

        // Build the NOP-Out answering the ping (RFC 7143 11.18)
        var nopOut = new byte[48];
        // Byte 0: Immediate bit (0x40) | OpCode NopOut (0x00)
        nopOut[0] = 0x40;
        // Byte 1: Final bit (0x80)
        nopOut[1] = 0x80;
        // Bytes 8-15: LUN (copied from the NOP-In, 11.18.2)
        EndianUtilities.WriteBytesBigEndian(lun, nopOut, 8);
        // Bytes 16-19: Initiator Task Tag = 0xFFFFFFFF (no NOP-In response wanted, 11.18.1)
        EndianUtilities.WriteBytesBigEndian(0xFFFFFFFF, nopOut, 16);
        // Bytes 20-23: Target Transfer Tag (copied from the NOP-In, 11.18.2)
        EndianUtilities.WriteBytesBigEndian(targetTransferTag, nopOut, 20);
        // Bytes 24-27: current CmdSN, not advanced for a NOP-Out with ITT 0xffffffff (11.18.1)
        EndianUtilities.WriteBytesBigEndian(Session.CommandSequenceNumber, nopOut, 24);
        // Bytes 28-31: ExpStatSN
        EndianUtilities.WriteBytesBigEndian(ExpectedStatusSequenceNumber, nopOut, 28);

        _stream.Write(nopOut, 0, nopOut.Length);
        _stream.Flush();
    }

    /// <summary>
    /// A Login Response with the T bit, ending the stage, may not carry keys that need an answer: the initiator would
    /// need another Login Request (RFC 7143 6.3).
    /// </summary>
    private static void ThrowIfAnswersFollowTransit(LoginResponse response, TextBuffer answers)
    {
        if (response.Transit && answers.Count != 0)
        {
            throw new InvalidProtocolException($"Target ended the login stage with keys that need an answer ({string.Join(", ", answers.Lines.Select(line => line.Key))}), which RFC 7143 6.3 forbids");
        }
    }

    /// <summary>
    /// Settles the keys of this connection that DiscUtils proposed and the target did not answer, at the end of the
    /// operational stage (<see cref="ProtocolKeyAttribute.CompleteUnanswered(object, ICollection{string})"/>).
    /// </summary>
    private void CompleteNegotiation() => ProtocolKeyAttribute.CompleteUnanswered(this, _unansweredProposals);

    private void GetParametersToNegotiate(TextBuffer parameters, KeyUsagePhase phase, SessionType sessionType)
    {
        var properties = GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        foreach (var propInfo in properties)
        {
            var attr = propInfo.GetCustomAttribute<ProtocolKeyAttribute>();
            if (attr != null)
            {
                var value = propInfo.GetGetMethod(true).Invoke(this, null);

                if (attr.ShouldTransmit(value, propInfo.PropertyType, phase, sessionType == SessionType.Discovery))
                {
                    parameters.Add(attr.Name, ProtocolKeyAttribute.GetValueAsString(value, propInfo.PropertyType));
                    _negotiatedParameters.Add(attr.Name, string.Empty);
                    if (attr.Type == KeyType.Negotiated)
                    {
                        _unansweredProposals.Add(attr.Name);
                    }
                }
            }
        }
    }

    private void ConsumeParameters(TextBuffer inParameters, TextBuffer outParameters)
    {
        var properties = GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        foreach (var propInfo in properties)
        {
            var attr = propInfo.GetCustomAttribute<ProtocolKeyAttribute>();
            if (attr != null && (attr.Sender & KeySender.Target) != 0)
            {
                if (inParameters[attr.Name] != null)
                {
                    var answer = attr.Consume(this, propInfo, inParameters[attr.Name], _negotiatedParameters.ContainsKey(attr.Name));
                    inParameters.Remove(attr.Name);
                    _unansweredProposals.Remove(attr.Name);

                    if (answer != null)
                    {
                        outParameters.Add(attr.Name, answer);
                        _negotiatedParameters.Add(attr.Name, string.Empty);
                    }
                }
            }
        }

        Session.ConsumeParameters(inParameters, outParameters);

        foreach (var param in inParameters.Lines)
        {
            outParameters.Add(param.Key, "NotUnderstood");
        }
    }

    private T ParseResponse<T>(ProtocolDataUnit pdu)
        where T : BaseResponse
    {
        BaseResponse resp = pdu.OpCode switch
        {
            OpCode.LoginResponse => new LoginResponse(),
            OpCode.LogoutResponse => new LogoutResponse(),
            OpCode.ReadyToTransfer => new ReadyToTransferPacket(),
            OpCode.Reject => new RejectPacket(),
            OpCode.ScsiDataIn => new DataInPacket(),
            OpCode.ScsiResponse => new Response(),
            OpCode.TextResponse => new TextResponse(),
            _ => throw new InvalidProtocolException($"Unrecognized response opcode: {pdu.OpCode}"),
        };
        resp.Parse(pdu);

        if (resp.StatusPresent)
        {
            SeenStatusSequenceNumber(resp.StatusSequenceNumber);
        }

        return resp is T result
            ? result
            : throw new InvalidProtocolException($"Unexpected response, expected {typeof(T)}, got {resp.GetType()}");
    }

    #region Parameters

    internal const string InitiatorNameParameter = "InitiatorName";
    internal const string SessionTypeParameter = "SessionType";
    internal const string AuthMethodParameter = "AuthMethod";

    internal const string HeaderDigestParameter = "HeaderDigest";
    internal const string DataDigestParameter = "DataDigest";
    internal const string MaxRecvDataSegmentLengthParameter = "MaxRecvDataSegmentLength";
    internal const string DefaultTime2WaitParameter = "DefaultTime2Wait";
    internal const string DefaultTime2RetainParameter = "DefaultTime2Retain";

    internal const string SendTargetsParameter = "SendTargets";
    internal const string TargetNameParameter = "TargetName";
    internal const string TargetAddressParameter = "TargetAddress";

    internal const string NoneValue = "None";
    internal const string ChapValue = "CHAP";

    #endregion

    #region Protocol Features

    /// <summary>
    /// The negotiated header digest (RFC 7143 13.1). DiscUtils neither computes nor checks digests, so the only value
    /// it accepts from a target's list is None, and it answers Reject to a list without it.
    /// </summary>
    [ProtocolKey("HeaderDigest", "None", KeyUsagePhase.OperationalNegotiation, KeySender.Both, KeyType.Negotiated, UsedForDiscovery = true, Result = KeyResultFunction.List, SupportedValues = "None")]
    public Digest HeaderDigest { get; set; }

    /// <summary>The negotiated data digest (RFC 7143 13.1); as <see cref="HeaderDigest"/>, only None.</summary>
    [ProtocolKey("DataDigest", "None", KeyUsagePhase.OperationalNegotiation, KeySender.Both, KeyType.Negotiated, UsedForDiscovery = true, Result = KeyResultFunction.List, SupportedValues = "None")]
    public Digest DataDigest { get; set; }

    /// <summary>
    /// MaxRecvDataSegmentLength when a side does not declare it (RFC 7143 13.12).
    /// </summary>
    internal const int DefaultMaxRecvDataSegmentLength = 8192;

    /// <summary>
    /// What DiscUtils declares as its own MaxRecvDataSegmentLength: the largest data segment it accepts in one PDU
    /// from the target. It only bounds what the target sends (each Data-In PDU), never what DiscUtils sends.
    /// </summary>
    internal const int DefaultInitiatorMaxRecvDataSegmentLength = 8 << 20;

    /// <summary>
    /// The MaxRecvDataSegmentLength DiscUtils declares (RFC 7143 13.12): the largest data segment it accepts in one PDU
    /// from the target. A Data-In PDU with a longer data segment is a protocol error. MaxRecvDataSegmentLength is a
    /// declaration per receiver, so this is independent of <see cref="TargetMaxRecvDataSegmentLength"/>.
    /// </summary>
    [ProtocolKey("MaxRecvDataSegmentLength", "8192", KeyUsagePhase.OperationalNegotiation, KeySender.Initiator, KeyType.Declarative)]
    internal int InitiatorMaxRecvDataSegmentLength { get; set; }

    /// <summary>
    /// The MaxRecvDataSegmentLength the target declared (RFC 7143 13.12), or the default of 8192 bytes if it declared
    /// none: the largest data segment DiscUtils may put in one PDU to the target, i.e. the immediate data of a command
    /// and each Data-Out PDU. An R2T can ask for more than this (up to MaxBurstLength); that burst is then sent as
    /// several Data-Out PDUs.
    /// <para>
    /// TargetRecvDataSegmentLength does not apply: it is an iSER key (RFC 7145 6.4), irrelevant unless RDMAExtensions=Yes
    /// was negotiated, and on a TCP connection only MaxRecvDataSegmentLength limits the PDUs to the target. DiscUtils
    /// used to propose it, which made some targets (tgt) answer with their iSER value; it no longer does, and answers
    /// NotUnderstood should a target send it, as RFC 7143 6.2 allows for a key defined outside RFC 7143.
    /// </para>
    /// </summary>
    [ProtocolKey("MaxRecvDataSegmentLength", "8192", KeyUsagePhase.OperationalNegotiation, KeySender.Target, KeyType.Declarative, MinimumValue = 512, MaximumValue = 16777215)]
    internal int TargetMaxRecvDataSegmentLength { get; set; }

    #endregion
}
