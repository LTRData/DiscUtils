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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Iscsi;
using Xunit;

namespace LibraryTests.Iscsi;

[CollectionDefinition(nameof(ConnectionUnsolicitedPduTest), DisableParallelization = true)]
public class ConnectionUnsolicitedPduCollection
{
}

/// <summary>
/// Deterministic tests of how a connection handles PDUs the target sends outside a command (RFC 7143: NOP-In,
/// Asynchronous Message, Reject), against a minimal in-process target on loopback. The keepalive timer is disabled
/// and ticks are driven explicitly, so no test depends on timing other than the explicit timeouts below.
/// </summary>
[Collection(nameof(ConnectionUnsolicitedPduTest))]
public sealed class ConnectionUnsolicitedPduTest : IDisposable
{
    private const uint Reserved = 0xFFFFFFFF;

    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30); // generous: only guards against hangs on busy CI runners

    private readonly TimeSpan _originalKeepAliveInterval;
    private readonly TimeSpan _originalIdleOperationTimeout;

    public ConnectionUnsolicitedPduTest()
    {
        _originalKeepAliveInterval = Connection.KeepAliveInterval;
        _originalIdleOperationTimeout = Connection.IdleOperationTimeout;
        Connection.KeepAliveInterval = Timeout.InfiniteTimeSpan;
        Connection.IdleOperationTimeout = TimeSpan.FromSeconds(5);
    }

    public void Dispose()
    {
        Connection.KeepAliveInterval = _originalKeepAliveInterval;
        Connection.IdleOperationTimeout = _originalIdleOperationTimeout;
    }

    [Fact]
    public async Task IdleTargetPingIsAnsweredWithNopOutCopyingTagAndLun()
    {
        using var target = FakeTarget.Start();
        var session = target.Login();
        try
        {
            target.Send(FakeTarget.NopIn(itt: Reserved, ttt: 0x12345678, lun: 0x0001000000000000));

            await TickAsync(session);

            var reply = target.ReadPdu();
            Assert.Equal(0x00, reply[0] & 0x3F); // NOP-Out
            Assert.Equal(0x40, reply[0] & 0x40); // immediate (RFC 7143 11.18.1)
            Assert.Equal(Reserved, ReadUInt32(reply, 16)); // ITT
            Assert.Equal(0x12345678u, ReadUInt32(reply, 20)); // TTT copied
            Assert.Equal(0x0001000000000000ul, BinaryPrimitives.ReadUInt64BigEndian(reply.AsSpan(8))); // LUN copied

            var keepAlive = target.ReadPdu();
            Assert.Equal(0x00, keepAlive[0] & 0x3F);
            Assert.Equal(Reserved, ReadUInt32(keepAlive, 16));
            Assert.Equal(Reserved, ReadUInt32(keepAlive, 20));

            await AssertUsable(session, target);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    [Fact]
    public async Task OneWayNopInIsNotAnswered()
    {
        using var target = FakeTarget.Start();
        var session = target.Login();
        try
        {
            target.Send(FakeTarget.NopIn(itt: Reserved, ttt: Reserved, lun: 0));

            await TickAsync(session);

            // Only the keepalive NOP-Out, no reply to the one-way NOP-In (RFC 7143 11.18).
            var keepAlive = target.ReadPdu();
            Assert.Equal(Reserved, ReadUInt32(keepAlive, 20));
            Assert.False(target.HasPendingData(TimeSpan.FromMilliseconds(200)));

            await AssertUsable(session, target);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    [Fact]
    public async Task PingSplitAcrossTcpSegmentsIsStillAnswered()
    {
        using var target = FakeTarget.Start();
        var session = target.Login();
        try
        {
            var ping = FakeTarget.NopIn(itt: Reserved, ttt: 0xCAFE, lun: 0);
            target.Send(ping.AsSpan(0, 20).ToArray());
            var rest = Task.Run(async () =>
            {
                await Task.Delay(300);
                target.Send(ping.AsSpan(20).ToArray());
            });

            await TickAsync(session);
            await rest;

            Assert.Equal(0xCAFEu, ReadUInt32(target.ReadPdu(), 20));
            target.ReadPdu(); // initiator keepalive
            await AssertUsable(session, target);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    [Fact]
    public async Task IncompleteIdlePduFaultsConnectionInsteadOfBlocking()
    {
        Connection.IdleOperationTimeout = TimeSpan.FromMilliseconds(300);

        using var target = FakeTarget.Start();
        var session = target.Login();
        try
        {
            // The first 20 bytes of a PDU, then nothing: the tick must give up and fault the connection rather than
            // block (holding the stream lock) until the rest arrives.
            target.Send(FakeTarget.NopIn(itt: Reserved, ttt: 1, lun: 0).AsSpan(0, 20).ToArray());

            var stopwatch = Stopwatch.StartNew();
            await TickAsync(session);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15), $"Tick took {stopwatch.Elapsed}");

            AssertFaulted(session);
        }
        finally
        {
            target.Disconnect();
            AssertCompletesQuickly(session.Dispose);
        }
    }

    [Theory]
    [InlineData(1, "Logout Request")]
    [InlineData(2, "Connection Drop Notification")]
    [InlineData(4, "Negotiation Request")]
    [InlineData(250, "vendor-specific")]
    public async Task AsyncMessageWhileIdleFaultsConnectionSayingWhatTheTargetSent(byte asyncEvent, string expectedText)
    {
        using var target = FakeTarget.Start();
        var session = target.Login();
        try
        {
            target.Send(FakeTarget.AsyncMessage(asyncEvent, parameter3: 30));

            await TickAsync(session);

            var ex = AssertFaulted(session);
            Assert.Contains("Asynchronous Message", ex.Message);
            Assert.Contains(expectedText, ex.Message);
        }
        finally
        {
            target.Disconnect();
            AssertCompletesQuickly(session.Dispose);
        }
    }

    [Fact]
    public async Task RejectWhileIdleFaultsConnection()
    {
        using var target = FakeTarget.Start();
        var session = target.Login();
        try
        {
            target.Send(FakeTarget.Reject(reason: 0x09));

            await TickAsync(session);

            Assert.Contains("reject", AssertFaulted(session).Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            target.Disconnect();
            AssertCompletesQuickly(session.Dispose);
        }
    }

    [Fact]
    public async Task NopInWithValidInitiatorTaskTagAndTargetTransferTagIsFormatError()
    {
        using var target = FakeTarget.Start();
        var session = target.Login();
        try
        {
            target.Send(FakeTarget.NopIn(itt: 7, ttt: 9, lun: 0));

            await TickAsync(session);

            Assert.Contains("format error", AssertFaulted(session).Message);
        }
        finally
        {
            target.Disconnect();
            AssertCompletesQuickly(session.Dispose);
        }
    }

    [Fact]
    public void AsyncMessageDuringCommandFailsTheCommandInsteadOfBeingSkipped()
    {
        using var target = FakeTarget.Start();
        var session = target.Login();
        try
        {
            // Answer the next command (REPORT LUNS) with an Asynchronous Message instead of a response. It used to be
            // skipped silently, leaving the command waiting for a response that never comes.
            var responder = Task.Run(() =>
            {
                target.ReadPdu();
                target.Send(FakeTarget.AsyncMessage(asyncEvent: 1, parameter3: 10));
            });

            var command = Task.Run(() => session.GetLuns());
            Assert.True(Task.WaitAny([command], TestTimeout) == 0, "The command did not complete");
            var ex = Assert.IsAssignableFrom<IscsiException>(command.Exception?.InnerException);
            Assert.Contains("Asynchronous Message", ex.Message);
            responder.Wait(TestTimeout);

            AssertFaulted(session);
        }
        finally
        {
            target.Disconnect();
            AssertCompletesQuickly(session.Dispose);
        }
    }

    [Fact]
    public async Task IdleDeadlineStillAppliesAfterHeaderAndPartialBody()
    {
        using var target = FakeTarget.Start();
        var session = target.Login();
        try
        {
            using var deadline = new CancellationTokenSource();
            var connection = session.ActiveConnection;
            var pdu = FakeTarget.Reject(0x09);
            target.Send(pdu.AsSpan(0, 52).ToArray()); // complete header and first four bytes of data
            await WaitForIncomingData(connection);
            var tick = Task.Run(() => connection.KeepAliveTickAsync(deadline.Token));
            Assert.True(SpinWait.SpinUntil(() => !connection.HasIncomingData, TestTimeout));
            Assert.False(tick.IsCompleted);
            deadline.Cancel(); // expire the same deadline after the receive made progress
            await Bounded(tick);
            Assert.IsType<TimeoutException>(AssertFaulted(session).InnerException);
        }
        finally
        {
            target.Disconnect();
            AssertCompletesQuickly(session.Dispose);
        }
    }

    [Fact]
    public async Task IdleTickLeavesNextPingForCommandAtPduBoundary()
    {
        using var target = FakeTarget.Start();
        var session = target.Login();
        try
        {
            var pair = new byte[96];
            FakeTarget.NopIn(Reserved, 1, 0).CopyTo(pair, 0);
            FakeTarget.NopIn(Reserved, 2, 0).CopyTo(pair, 48);
            target.Send(pair);
            await TickAsync(session);
            Assert.Equal(1u, ReadUInt32(target.ReadPdu(), 20));
            Assert.Equal(Reserved, ReadUInt32(target.ReadPdu(), 20));

            var command = SendCommand(session);
            target.RespondToCommand(ScsiStatus.Good);
            Assert.Equal(2u, ReadUInt32(target.ReadPdu(), 20));
            Assert.Equal(0, await Bounded(command));
        }
        finally
        {
            target.Disconnect();
            AssertCompletesQuickly(session.Dispose);
        }
    }

    [Fact]
    public async Task CancelledWaiterAndCompletedScsiErrorLeaveConnectionUsable()
    {
        using var target = FakeTarget.Start();
        var session = target.Login();
        try
        {
            var first = SendCommand(session);
            var request = target.ReadPdu();
            using var cancel = new CancellationTokenSource();
            var waiting = SendCommand(session, cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Bounded(waiting));
            target.Respond(request, 0x21, ScsiStatus.Busy);
            var error = await Assert.ThrowsAsync<ScsiCommandException>(() => Bounded(first));
            Assert.Equal(ScsiStatus.Busy, error.Status);
            await AssertUsable(session, target);
        }
        finally
        {
            target.Disconnect();
            AssertCompletesQuickly(session.Dispose);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InFlightAsyncFailureRetiresConnection(bool cancelCommand)
    {
        using var target = FakeTarget.Start();
        var session = target.Login();
        try
        {
            using var cancel = new CancellationTokenSource();
            var command = SendCommand(session, cancel.Token);
            target.ReadPdu(); // transmission has completed
            if (cancelCommand)
            {
                cancel.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Bounded(command));
            }
            else
            {
                target.Send(FakeTarget.AsyncMessage(1, 10));
                var error = await Assert.ThrowsAsync<IscsiException>(() => Bounded(command));
                Assert.Contains("Logout Request", error.Message);
            }

            AssertFaulted(session);
            var connection = session.ActiveConnection;
            AssertCompletesQuickly(session.Dispose);
            await connection.KeepAliveTickAsync(); // already queued when the timer stopped
            AssertCompletesQuickly(connection.Dispose);
            Assert.Throws<EndOfStreamException>(() => target.ReadPdu()); // no logout
        }
        finally
        {
            target.Disconnect();
            AssertCompletesQuickly(session.Dispose);
        }
    }

    [Fact]
    public async Task DisconnectDuringIdleReadPreservesFailure()
    {
        using var target = FakeTarget.Start();
        var session = target.Login();
        try
        {
            target.Send(new byte[8]);
            target.FinishSending();
            await TickAsync(session);
            var error = AssertFaulted(session);
            Assert.IsType<EndOfStreamException>(error.InnerException);
            Assert.Same(error.InnerException, AssertFaulted(session).InnerException);
        }
        finally
        {
            target.Disconnect();
            AssertCompletesQuickly(session.Dispose);
        }
    }

    [Fact]
    public async Task DiscoveryRetainsTheStreamUntilItsTextResponseArrives()
    {
        using var target = FakeTarget.Start();
        var session = target.Login();
        try
        {
            var discovery = Task.Run(() => session.EnumerateTargets().ToArray());
            var request = target.ReadPdu();
            Assert.Equal(0x04, request[0] & 0x3f);
            await Bounded(session.ActiveConnection.KeepAliveTickAsync());
            target.Respond(request, 0x24, ScsiStatus.Good);
            await Bounded(discovery);
            Assert.Empty(await discovery);
            await AssertUsable(session, target); // no extra keepalive before this command
        }
        finally
        {
            target.Disconnect();
            AssertCompletesQuickly(session.Dispose);
        }
    }

    [Fact]
    public async Task RepeatedCloseAndQueuedTickAfterLogoutAreHarmless()
    {
        using var target = FakeTarget.Start();
        var session = target.Login();
        try
        {
            var connection = session.ActiveConnection;
            var close = Task.Run(session.Dispose);
            var logout = target.ReadPdu();
            Assert.Equal(0x06, logout[0] & 0x3f);
            target.Respond(logout, 0x26, ScsiStatus.Good);
            await Bounded(close);
            await connection.KeepAliveTickAsync();
            AssertCompletesQuickly(connection.Dispose);
            Assert.Throws<EndOfStreamException>(() => target.ReadPdu());
        }
        finally
        {
            target.Disconnect();
        }
    }

    private static Task<int> SendCommand(Session session, CancellationToken token = default)
        => session.ActiveConnection.SendAsync(new ScsiRawCommand(0, new byte[6]), default, default, token).AsTask();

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

    private static async Task TickAsync(Session session)
    {
        await WaitForIncomingData(session.ActiveConnection);
        var tick = Task.Run(() => session.ActiveConnection.KeepAliveTickAsync());
        await Bounded(tick);
    }

    private static async Task WaitForIncomingData(Connection connection)
    {
        // Every test sends something before ticking. Wait until it has arrived: a tick that runs first just sees an
        // idle connection (loopback delivery isn't instantaneous on every platform - this raced on Linux CI).
        var stopwatch = Stopwatch.StartNew();
        while (!connection.HasIncomingData)
        {
            Assert.True(stopwatch.Elapsed < TestTimeout, "The data the target sent never arrived");
            await Task.Delay(10);
        }

    }

    private static async Task AssertUsable(Session session, FakeTarget target)
    {
        var command = SendCommand(session);
        target.RespondToCommand(ScsiStatus.Good);
        Assert.Equal(0, await Bounded(command));
    }

    private static IscsiException AssertFaulted(Session session)
    {
        // A faulted connection throws immediately without sending anything. If the connection is (wrongly) still
        // usable, the command is sent and waits for a response this target never sends: fail instead of hanging.
        var command = Task.Run(() => session.GetLuns());
        Assert.True(Task.WaitAny([command], TimeSpan.FromSeconds(15)) == 0, "The command was sent: the connection was not faulted");
        var ex = Assert.IsAssignableFrom<IscsiException>(command.Exception?.InnerException);
        Assert.Contains("can no longer be used", ex.Message);
        return (ex.InnerException as IscsiException) ?? ex;
    }

    private static void AssertCompletesQuickly(Action action)
    {
        var task = Task.Run(action);
        Assert.True(task.Wait(TestTimeout), "Did not complete in time");
    }

    private static uint ReadUInt32(byte[] buffer, int offset) => BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(offset));

    /// <summary>
    /// Just enough of an iSCSI target for these tests and <see cref="ConnectionTransferTest"/>: accepts one connection,
    /// completes the login (security stage with AuthMethod=None, then the operational stage straight to Full Feature
    /// Phase), then sends whatever a test asks for and lets the test read what the initiator sends.
    /// </summary>
    internal sealed class FakeTarget : IDisposable
    {
        private readonly TcpListener _listener;
        private TcpClient _client;
        private NetworkStream _stream;

        private FakeTarget(TcpListener listener)
        {
            _listener = listener;
        }

        public static FakeTarget Start()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new FakeTarget(listener);
        }

        /// <param name="operationalText">Keys the target answers in the operational stage, each ending with \0 (only
        /// keys DiscUtils knows: anything else would continue the negotiation).</param>
        public Session Login(string? operationalText = null)
        {
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            var accept = Task.Run(() =>
            {
                _client = _listener.AcceptTcpClient();
                _stream = _client.GetStream();
                _stream.ReadTimeout = (int)TestTimeout.TotalMilliseconds;
                _stream.WriteTimeout = (int)TestTimeout.TotalMilliseconds;

                // Security stage -> operational stage
                var request = ReadPdu();
                Send(LoginResponse(request, flags: 0x81, text: "AuthMethod=None\0"));

                // Operational stage -> Full Feature Phase
                request = ReadPdu();
                Send(LoginResponse(request, flags: 0x87, text: operationalText));
            });

            var connect = Task.Run(() => new Initiator().ConnectTo(new TargetInfo("iqn.2026-11.test:target", [new TargetAddress("127.0.0.1", port, null)])));
            Assert.True(Task.WaitAll([accept, connect], TestTimeout), "Login did not complete");
            return connect.Result;
        }

        public void RespondToCommand(ScsiStatus status)
        {
            var request = ReadPdu();
            Assert.Equal(1, request[0] & 0x3f);
            Respond(request, 0x21, status);
        }

        public void Respond(byte[] request, byte opcode, ScsiStatus status)
        {
            var header = new byte[48];
            header[0] = opcode;
            header[1] = 0x80;
            header[3] = (byte)status;
            Array.Copy(request, 16, header, 16, 4); // ITT
            Array.Copy(request, 28, header, 24, 4); // expected StatSN
            Send(header);
        }

        public void FinishSending() => _client.Client.Shutdown(SocketShutdown.Send);

        public void Send(byte[] data)
        {
            _stream.Write(data, 0, data.Length);
            _stream.Flush();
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

        public bool HasPendingData(TimeSpan wait)
        {
            return _client.Client.Poll((int)(wait.TotalMilliseconds * 1000), SelectMode.SelectRead) && _client.Available > 0;
        }

        public void Disconnect()
        {
            _client?.Close();
        }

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
                var n = _stream.Read(buffer, read, count - read);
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
        /// <paramref name="withStatus"/> (S) also ends the command, with GOOD status.
        /// </summary>
        public static byte[] DataIn(byte[] request, uint dataSN, int offset, ReadOnlySpan<byte> data, bool final, bool withStatus)
        {
            var pdu = new byte[48 + ((data.Length + 3) & ~3)];
            pdu[0] = 0x25; // SCSI Data-In
            pdu[1] = (byte)((final ? 0x80 : 0) | (withStatus ? 0x01 : 0));
            SetDataSegmentLength(pdu, data.Length);
            Array.Copy(request, 16, pdu, 16, 4); // ITT
            BinaryPrimitives.WriteUInt32BigEndian(pdu.AsSpan(20), Reserved); // TTT
            if (withStatus)
            {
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
        /// SCSI Response for <paramref name="request"/> with CHECK CONDITION and fixed format sense data (SPC-4 4.5.3).
        /// </summary>
        public static byte[] CheckCondition(byte[] request, byte senseKey, byte asc, byte ascq)
        {
            var sense = new byte[18];
            sense[0] = 0x70; // current, fixed format
            sense[2] = senseKey;
            sense[7] = 10; // additional sense length
            sense[12] = asc;
            sense[13] = ascq;

            var length = 2 + sense.Length; // SenseLength, then the sense data (RFC 7143 11.4.7)
            var pdu = new byte[48 + ((length + 3) & ~3)];
            pdu[0] = 0x21; // SCSI Response
            pdu[1] = 0x80;
            pdu[3] = (byte)ScsiStatus.CheckCondition;
            SetDataSegmentLength(pdu, length);
            Array.Copy(request, 16, pdu, 16, 4); // ITT
            Array.Copy(request, 28, pdu, 24, 4); // StatSN: the one the initiator expects
            BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(48), (ushort)sense.Length);
            sense.CopyTo(pdu, 50);
            return pdu;
        }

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

        private static void SetDataSegmentLength(byte[] pdu, int length)
        {
            pdu[5] = (byte)(length >> 16);
            pdu[6] = (byte)(length >> 8);
            pdu[7] = (byte)length;
        }
    }
}
