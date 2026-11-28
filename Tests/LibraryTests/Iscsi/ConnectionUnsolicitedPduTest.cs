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
    private readonly TimeSpan _originalIdlePduReceiveTimeout;

    public ConnectionUnsolicitedPduTest()
    {
        _originalKeepAliveInterval = Connection.KeepAliveInterval;
        _originalIdlePduReceiveTimeout = Connection.IdlePduReceiveTimeout;
        Connection.KeepAliveInterval = Timeout.InfiniteTimeSpan;
        Connection.IdlePduReceiveTimeout = TimeSpan.FromSeconds(5);
    }

    public void Dispose()
    {
        Connection.KeepAliveInterval = _originalKeepAliveInterval;
        Connection.IdlePduReceiveTimeout = _originalIdlePduReceiveTimeout;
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

            AssertUsable(session);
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

            AssertUsable(session);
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
            AssertUsable(session);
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
        Connection.IdlePduReceiveTimeout = TimeSpan.FromMilliseconds(300);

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

    private static async Task TickAsync(Session session)
    {
        // Every test sends something before ticking. Wait until it has arrived: a tick that runs first just sees an
        // idle connection (loopback delivery isn't instantaneous on every platform - this raced on Linux CI).
        var stopwatch = Stopwatch.StartNew();
        while (!session.ActiveConnection.HasIncomingData)
        {
            Assert.True(stopwatch.Elapsed < TestTimeout, "The data the target sent never arrived");
            await Task.Delay(10);
        }

        // Task.Run: the tick reads synchronously before its first await, and a regression that blocks there must fail
        // this guard rather than block the test thread.
        var tick = Task.Run(() => session.ActiveConnection.KeepAliveTickAsync());
        Assert.True(await Task.WhenAny(tick, Task.Delay(TestTimeout)) == tick, "Keepalive tick did not complete");
        await tick; // never throws: failures fault the connection
    }

    private static void AssertUsable(Session session)
    {
        // A faulted connection throws without sending anything; a healthy one sends the command, which this target
        // never answers, so give up waiting quickly.
        var command = Task.Run(() => session.GetLuns());
        Assert.True(Task.WaitAny([command], TimeSpan.FromMilliseconds(300)) == -1, $"Command completed immediately (the connection was faulted): {command.Exception?.InnerException?.Message}");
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
    /// Just enough of an iSCSI target for these tests: accepts one connection, completes the login (security stage with
    /// AuthMethod=None, then the operational stage straight to Full Feature Phase), then sends whatever a test asks for
    /// and lets the test read what the initiator sends.
    /// </summary>
    private sealed class FakeTarget : IDisposable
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

        public Session Login()
        {
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            var accept = Task.Run(() =>
            {
                _client = _listener.AcceptTcpClient();
                _stream = _client.GetStream();
                _stream.ReadTimeout = (int)TestTimeout.TotalMilliseconds;

                // Security stage -> operational stage
                var request = ReadPdu();
                Send(LoginResponse(request, flags: 0x81, text: "AuthMethod=None\0"));

                // Operational stage -> Full Feature Phase
                request = ReadPdu();
                Send(LoginResponse(request, flags: 0x87, text: null));
            });

            var session = new Initiator().ConnectTo(new TargetInfo("iqn.2026-11.test:target", [new TargetAddress("127.0.0.1", port, null)]));
            Assert.True(accept.Wait(TestTimeout), "Login did not complete");
            return session;
        }

        public void Send(byte[] data)
        {
            _stream.Write(data, 0, data.Length);
            _stream.Flush();
        }

        /// <summary>Reads one PDU from the initiator and returns its 48-byte basic header segment.</summary>
        public byte[] ReadPdu()
        {
            var header = ReadExactly(48);
            var dataLength = (header[5] << 16) | (header[6] << 8) | header[7];
            if (dataLength > 0)
            {
                ReadExactly((dataLength + 3) & ~3);
            }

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

        private static byte[] LoginResponse(byte[] request, byte flags, string text)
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
