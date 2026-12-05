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

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Streams;

namespace DiscUtils.Iscsi;

/// <summary>
/// Represents a connection to a particular Target.
/// </summary>
public sealed class Session : IDisposable
{
    private static int _nextInitiatorSessionId = new Random().Next();

    private readonly IList<TargetAddress> _addresses;

    /// <summary>
    /// The set of all 'parameters' we've negotiated.
    /// </summary>
    private readonly Dictionary<string, string> _negotiatedParameters;

    /// <summary>The negotiated keys of the session that DiscUtils proposed and the target has not answered yet.</summary>
    private readonly HashSet<string> _unansweredProposals = [];

    private ushort _nextConnectionId;

    internal Session(SessionType type, string targetName, params TargetAddress[] addresses)
        : this(type, targetName, null, null, addresses) { }

    internal Session(SessionType type, string targetName, string userName, string password, IList<TargetAddress> addresses)
    {
        InitiatorSessionId = (uint)Interlocked.Increment(ref _nextInitiatorSessionId);
        _addresses = addresses;

        SessionType = type;
        TargetName = targetName;

        CommandSequenceNumber = 1;
        CurrentTaskTag = 1;

        // Default negotiated values...
        MaxConnections = 1;
        InitialR2T = true;
        ImmediateData = true;
        // Proposed: the outcome is the smaller of this and the target's value (RFC 7143 13.13), checked when the
        // target answers (ProtocolKeyAttribute.Consume). It bounds one Data-In sequence and one R2T, not a command:
        // a larger burst lets a big write go out after one R2T instead of one R2T (a round trip) per 256 KiB.
        MaxBurstLength = ProposedMaxBurstLength;
        FirstBurstLength = 65536;
        DefaultTime2Wait = 0;
        DefaultTime2Retain = 60;
        MaxOutstandingR2T = 1;
        DataPDUInOrder = true;
        DataSequenceInOrder = true;

        _negotiatedParameters = [];

        if (string.IsNullOrEmpty(userName))
        {
            ActiveConnection = new Connection(this, _addresses[0], [new NullAuthenticator()]);
        }
        else
        {
            ActiveConnection = new Connection(this, _addresses[0], [new NullAuthenticator(), new ChapAuthenticator(userName, password)]);
        }
    }

    internal Connection ActiveConnection { get; private set; }

    internal uint CommandSequenceNumber { get; private set; }

    internal uint CurrentTaskTag { get; private set; }

    internal uint InitiatorSessionId { get; }

    internal ushort TargetSessionId { get; set; }

    /// <summary>
    /// Disposes of this instance, closing the session with the Target.
    /// </summary>
    public void Dispose()
    {
        ActiveConnection?.Close(LogoutReason.CloseSession);

        ActiveConnection = null;
    }

    /// <summary>
    /// Enumerates all of the Targets.
    /// </summary>
    /// <returns>The list of Targets.</returns>
    /// <remarks>In practice, for an established session, this just returns details of
    /// the connected Target.</remarks>
    public IEnumerable<TargetInfo> EnumerateTargets()
    {
        return ActiveConnection.EnumerateTargets();
    }

    /// <summary>
    /// Gets information about the LUNs available from the Target.
    /// </summary>
    /// <returns>The LUNs available.</returns>
    public LunInfo[] GetLuns()
    {
        var cmd = new ScsiReportLunsCommand(ScsiReportLunsCommand.InitialResponseSize);

        var resp = Send<ScsiReportLunsResponse>(cmd, default, ScsiReportLunsCommand.InitialResponseSize);

        if (resp.Truncated)
        {
            cmd = new ScsiReportLunsCommand(resp.NeededDataLength);
            resp = Send<ScsiReportLunsResponse>(cmd, default, (int)resp.NeededDataLength);
        }

        if (resp.Truncated)
        {
            throw new InvalidProtocolException("Truncated response");
        }

        var result = new LunInfo[resp.Luns.Count];
        for (var i = 0; i < resp.Luns.Count; ++i)
        {
            result[i] = GetInfo((long)resp.Luns[i]);
        }

        return result;
    }

    /// <summary>
    /// Gets all the block-device LUNs available from the Target.
    /// </summary>
    /// <returns>The block-device LUNs.</returns>
    public IEnumerable<long> GetBlockDeviceLuns()
    {
        foreach (var info in GetLuns())
        {
            if (info.DeviceType == LunClass.BlockStorage)
            {
                yield return info.Lun;
            }
        }
    }

    /// <summary>
    /// Gets information about a particular LUN.
    /// </summary>
    /// <param name="lun">The LUN to query.</param>
    /// <returns>Information about the LUN.</returns>
    public LunInfo GetInfo(long lun)
    {
        var cmd = new ScsiInquiryCommand((ulong)lun, ScsiInquiryCommand.InitialResponseDataLength);

        var resp = Send<ScsiInquiryStandardResponse>(cmd, default, ScsiInquiryCommand.InitialResponseDataLength);

        var targetInfo = new TargetInfo(TargetName, _addresses.ToArray());
        return new LunInfo(targetInfo, lun, resp.DeviceType, resp.Removable, resp.VendorId, resp.ProductId, resp.ProductRevision);
    }

    private bool _no16support;

    /// <summary>
    /// Gets the capacity of a particular LUN. First attempts
    /// to get 64 bit capacity and if that is not supported by
    /// target, gets 32 bit capacity instead.
    /// </summary>
    /// <param name="lun">The LUN to query.</param>
    /// <returns>The LUN's capacity.</returns>
    public LunCapacity GetCapacity(long lun)
    {
        if (!_no16support)
        {
            try
            {
                return ReadCapacity16(lun);
            }
            catch
            {
            }

            _no16support = true;
        }

        return ReadCapacity10(lun);
    }

    /// <summary>
    /// Gets the 32 bit capacity of a particular LUN.
    /// </summary>
    /// <param name="lun">The LUN to query.</param>
    /// <returns>The LUN's capacity.</returns>
    public LunCapacity ReadCapacity10(long lun)
    {
        var cmd = new ScsiReadCapacity10Command((ulong)lun);

        var resp = Send<ScsiReadCapacity10Response>(cmd, default, ScsiReadCapacity10Command.ResponseDataLength);

        if (resp.Truncated)
        {
            throw new InvalidProtocolException("Truncated response");
        }

        // READ CAPACITY returns the address of the LAST logical block (zero-indexed)
        // So the actual count is last_block_address + 1
        return new LunCapacity(resp.NumLogicalBlocks + 1L, (int)resp.LogicalBlockSize);
    }

    /// <summary>
    /// Gets the 64 bit capacity of a particular LUN.
    /// </summary>
    /// <param name="lun">The LUN to query.</param>
    /// <returns>The LUN's capacity.</returns>
    public LunCapacity ReadCapacity16(long lun)
    {
        var cmd = new ScsiReadCapacity16Command((ulong)lun);

        var resp = Send<ScsiReadCapacity16Response>(cmd, default, ScsiReadCapacity16Command.ResponseDataLength);

        if (resp.Truncated)
        {
            throw new InvalidProtocolException("Truncated response");
        }

        _no16support = false;

        // READ CAPACITY returns the address of the LAST logical block (zero-indexed)
        // So the actual count is last_block_address + 1
        return new LunCapacity(resp.NumLogicalBlocks + 1L, (int)resp.LogicalBlockSize);
    }

    /// <summary>
    /// Provides read-write access to a LUN as a VirtualDisk.
    /// </summary>
    /// <param name="lun">The LUN to access.</param>
    /// <returns>The new VirtualDisk instance.</returns>
    public Disk OpenDisk(long lun)
    {
        return OpenDisk(lun, FileAccess.ReadWrite);
    }

    /// <summary>
    /// Provides access to a LUN as a VirtualDisk.
    /// </summary>
    /// <param name="lun">The LUN to access.</param>
    /// <param name="access">The type of access desired.</param>
    /// <returns>The new VirtualDisk instance.</returns>
    public Disk OpenDisk(long lun, FileAccess access)
    {
        return new Disk(this, lun, access);
    }

    /// <summary>
    /// Reads some data from a LUN.
    /// </summary>
    /// <param name="lun">The LUN to read from.</param>
    /// <param name="startBlock">The first block to read.</param>
    /// <param name="blockCount">The number of blocks to read.</param>
    /// <param name="buffer">The buffer to fill. Its length is the command's Expected Data Transfer Length, so it may be
    /// larger than the blocks.</param>
    /// <returns>The number of bytes the target transferred, checked against its residual where it reports one
    /// (RFC 7143 11.4.5): fewer than the buffer if the buffer is larger than the blocks, or if the target read less.
    /// <see cref="Disk.Content"/> treats a short read as an error.</returns>
    /// <exception cref="ScsiCommandException">The target completed the READ with an error status.</exception>
    /// <exception cref="InvalidProtocolException">The target broke the protocol, for example with a residual that
    /// contradicts the data it sent; the connection is faulted.</exception>
    public int Read(long lun, long startBlock, int blockCount, Span<byte> buffer)
    {
        return Send(CreateReadCommand(lun, startBlock, blockCount), default, buffer);
    }

    /// <summary>
    /// Reads some data from a LUN.
    /// </summary>
    /// <param name="lun">The LUN to read from.</param>
    /// <param name="startBlock">The first block to read.</param>
    /// <param name="blockCount">The number of blocks to read.</param>
    /// <param name="buffer">The buffer to fill, as for <see cref="Read"/>.</param>
    /// <param name="cancellationToken"></param>
    /// <returns>The number of bytes the target transferred, as for <see cref="Read"/>.</returns>
    /// <exception cref="ScsiCommandException">As for <see cref="Read"/>.</exception>
    /// <exception cref="InvalidProtocolException">As for <see cref="Read"/>.</exception>
    public ValueTask<int> ReadAsync(long lun, long startBlock, int blockCount, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        return SendAsync(CreateReadCommand(lun, startBlock, blockCount), default, buffer, cancellationToken);
    }

    /// <summary>
    /// Reads whole blocks from a LUN, all of them or none: the block-storage read of <see cref="DiskStream"/>.
    /// </summary>
    /// <param name="lun">The LUN to read from.</param>
    /// <param name="startBlock">The first block to read.</param>
    /// <param name="blockCount">The number of blocks to read.</param>
    /// <param name="blockSize">The LUN's block size.</param>
    /// <param name="buffer">The buffer to fill: at least <paramref name="blockCount"/> blocks.</param>
    /// <returns>The number of bytes read: always all the blocks.</returns>
    /// <exception cref="IscsiException">The target completed the READ without sending all the blocks, or with a
    /// residual: a short read of a block device is an error, not a short count.</exception>
    internal int ReadBlocks(long lun, long startBlock, int blockCount, int blockSize, Span<byte> buffer)
    {
        return Send(CreateReadCommand(lun, startBlock, blockCount), default, buffer[..checked(blockCount * blockSize)], fixedLength: true);
    }

    /// <summary>
    /// Reads whole blocks from a LUN, all of them or none, as <see cref="ReadBlocks"/>.
    /// </summary>
    /// <param name="lun">The LUN to read from.</param>
    /// <param name="startBlock">The first block to read.</param>
    /// <param name="blockCount">The number of blocks to read.</param>
    /// <param name="blockSize">The LUN's block size.</param>
    /// <param name="buffer">The buffer to fill: at least <paramref name="blockCount"/> blocks.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The number of bytes read: always all the blocks.</returns>
    /// <exception cref="IscsiException">As for <see cref="ReadBlocks"/>.</exception>
    internal ValueTask<int> ReadBlocksAsync(long lun, long startBlock, int blockCount, int blockSize, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        return SendAsync(CreateReadCommand(lun, startBlock, blockCount), default, buffer[..checked(blockCount * blockSize)], fixedLength: true, cancellationToken);
    }

    /// <summary>READ(10), or READ(16) for LBAs or block counts READ(10) cannot hold.</summary>
    private static ScsiCommand CreateReadCommand(long lun, long startBlock, int blockCount)
    {
        checked
        {
            return startBlock + blockCount >= uint.MaxValue || blockCount >= ushort.MaxValue
                ? new ScsiRead16Command((ulong)lun, startBlock, blockCount)
                : new ScsiRead10Command((ulong)lun, (uint)startBlock, (ushort)blockCount);
        }
    }

    /// <summary>
    /// Writes some data to a LUN.
    /// </summary>
    /// <param name="lun">The LUN to write to.</param>
    /// <param name="startBlock">The first block to write.</param>
    /// <param name="blockCount">The number of blocks to write.</param>
    /// <param name="blockSize">The size of each block (must match the actual LUN geometry).</param>
    /// <param name="buffer">The data to write.</param>
    /// <returns>The number of bytes written: always all the blocks.</returns>
    /// <exception cref="IscsiException">The target completed the WRITE without receiving and using all the blocks
    /// (it asked for less, or reported a residual): a short write is an error, not a short count.</exception>
    /// <exception cref="ScsiCommandException">The target completed the WRITE with an error status.</exception>
    /// <exception cref="InvalidProtocolException">The target broke the protocol; the connection is faulted.</exception>
    public int Write(long lun, long startBlock, int blockCount, int blockSize, ReadOnlySpan<byte> buffer)
    {
        checked
        {
            if (startBlock + blockCount >= uint.MaxValue || blockCount >= ushort.MaxValue)
            {
                var cmd = new ScsiWrite16Command((ulong)lun, startBlock, blockCount);
                return Send(cmd, buffer[..(blockCount * blockSize)], default, fixedLength: true);
            }
            else
            {
                var cmd = new ScsiWrite10Command((ulong)lun, (uint)startBlock, (ushort)blockCount);
                return Send(cmd, buffer[..(blockCount * blockSize)], default, fixedLength: true);
            }
        }
    }

    /// <summary>
    /// Writes some data to a LUN.
    /// </summary>
    /// <param name="lun">The LUN to write to.</param>
    /// <param name="startBlock">The first block to write.</param>
    /// <param name="blockCount">The number of blocks to write.</param>
    /// <param name="blockSize">The size of each block (must match the actual LUN geometry).</param>
    /// <param name="buffer">The data to write.</param>
    /// <param name="cancellationToken"></param>
    /// <returns>The number of bytes written: always all the blocks.</returns>
    /// <exception cref="IscsiException">The target completed the WRITE without receiving and using all the blocks
    /// (it asked for less, or reported a residual): a short write is an error, not a short count.</exception>
    /// <exception cref="ScsiCommandException">The target completed the WRITE with an error status.</exception>
    /// <exception cref="InvalidProtocolException">The target broke the protocol; the connection is faulted.</exception>
    public ValueTask<int> WriteAsync(long lun, long startBlock, int blockCount, int blockSize, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        checked
        {
            if (startBlock + blockCount >= uint.MaxValue || blockCount >= ushort.MaxValue)
            {
                var cmd = new ScsiWrite16Command((ulong)lun, startBlock, blockCount);
                return SendAsync(cmd, buffer[..(blockCount * blockSize)], default, fixedLength: true, cancellationToken);
            }
            else
            {
                var cmd = new ScsiWrite10Command((ulong)lun, (uint)startBlock, (ushort)blockCount);
                return SendAsync(cmd, buffer[..(blockCount * blockSize)], default, fixedLength: true, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Performs a raw SCSI command.
    /// </summary>
    /// <param name="lun">The target LUN for the command.</param>
    /// <param name="command">The command (a SCSI Command Descriptor Block, aka CDB).</param>
    /// <param name="outBuffer">Buffer of data to send with the command (or <c>null</c>).</param>
    /// <param name="inBuffer">Buffer to receive data from the command (or <c>null</c>).</param>
    /// <returns>The number of bytes the target transferred: for a command that receives data, the bytes received; for
    /// one that sends data, the bytes the target used (those it asked for, less any residual underflow it reports). A
    /// command may legitimately transfer less than its buffer (RFC 7143 11.4.5.3).</returns>
    /// <exception cref="NotSupportedException">Both buffers are non-empty: bidirectional commands are not supported.</exception>
    /// <exception cref="ScsiCommandException">The target completed the command with an error status.</exception>
    /// <exception cref="InvalidProtocolException">The target broke the protocol; the connection is faulted.</exception>
    /// <remarks>
    /// <para>This method permits the caller to send raw SCSI commands to a LUN.</para>
    /// <para>The command .</para>
    /// </remarks>
    public int RawCommand(long lun, ReadOnlyMemory<byte> command, ReadOnlySpan<byte> outBuffer, Span<byte> inBuffer)
    {
        var cmd = new ScsiRawCommand((ulong)lun, command);
        return Send(cmd, outBuffer, inBuffer);
    }

    /// <summary>
    /// The MaxBurstLength DiscUtils proposes (RFC 7143 13.13): 8 MiB, within the key's range of 512 to 2^24 - 1.
    /// </summary>
    internal const int ProposedMaxBurstLength = 8 << 20;

    /// <summary>The allocation length of the INQUIRY for the Block Limits VPD page: its full size in SBC-3 and later.</summary>
    private const int BlockLimitsAllocationLength = 64;

    /// <summary>
    /// Gets the MAXIMUM TRANSFER LENGTH a LUN reports in its Block Limits VPD page (SBC-3 6.6.4, page B0h): the most
    /// logical blocks one READ or WRITE command may transfer. This is a property of the device, unrelated to the
    /// iSCSI PDU and burst sizes.
    /// </summary>
    /// <param name="lun">The LUN to query.</param>
    /// <returns>The limit in logical blocks, or <see langword="null"/> if the LUN reports none: it does not support the
    /// page (CHECK CONDITION with ILLEGAL REQUEST, as SPC-4 prescribes for an unsupported VPD page), reports 0 (no
    /// limit reported), or returns something that is not a Block Limits page with that field (see
    /// <see cref="ParseMaximumTransferLength"/>).</returns>
    /// <exception cref="ScsiCommandException">The INQUIRY failed otherwise (for example NOT READY or a hardware error):
    /// that is not an answer about the page, so it is reported rather than taken as "no limit".</exception>
    internal uint? GetMaximumTransferLength(long lun)
    {
        var response = new byte[BlockLimitsAllocationLength];
        int length;
        try
        {
            // INQUIRY (SPC-4 6.6): EVPD=1, PAGE CODE B0h, ALLOCATION LENGTH in bytes 3-4.
            length = RawCommand(lun, new byte[] { 0x12, 0x01, 0xB0, 0x00, BlockLimitsAllocationLength, 0x00 }, default, response);
        }
        catch (ScsiCommandException ex) when (ex.Status == ScsiStatus.CheckCondition && ex.TryGetSenseData(out var sense) && sense.SenseKey == ScsiSenseKey.IllegalRequest)
        {
            return null;
        }

        return ParseMaximumTransferLength(response.AsSpan(0, length));
    }

    /// <summary>
    /// Reads MAXIMUM TRANSFER LENGTH from an INQUIRY response that should be the Block Limits VPD page.
    /// <para>
    /// The VPD page header (SPC-4 7.8.1) is checked: PERIPHERAL QUALIFIER 000b (a LUN is connected), PERIPHERAL DEVICE
    /// TYPE 00h (direct access block device: Block Limits is an SBC page), PAGE CODE B0h. The field is bytes 8-11
    /// (SBC-3 6.6.4; also in the 16-byte page of SBC-2), so it is only taken if both the bytes received and the
    /// PAGE LENGTH the device declares cover it. Anything else is treated as no limit reported.
    /// </para>
    /// </summary>
    /// <param name="response">The bytes the INQUIRY returned.</param>
    /// <returns>The limit in logical blocks (at least 1), or <see langword="null"/> if none is reported, including the
    /// value 0, which means the device server does not report a limit.</returns>
    internal static uint? ParseMaximumTransferLength(ReadOnlySpan<byte> response)
    {
        if (response.Length < 4 || response[0] != 0x00 || response[1] != 0xB0)
        {
            return null;
        }

        var available = Math.Min(response.Length, 4 + EndianUtilities.ToUInt16BigEndian(response[2..]));
        if (available < 12)
        {
            return null;
        }

        var blocks = EndianUtilities.ToUInt32BigEndian(response[8..]);
        return blocks == 0 ? null : blocks;
    }

    /// <summary>
    /// Asks the target to put every write to a LUN that it has acknowledged on stable storage (SCSI SYNCHRONIZE CACHE).
    /// </summary>
    /// <param name="lun">The LUN to flush.</param>
    internal void SynchronizeCache(long lun)
    {
        Send(new ScsiSynchronizeCache10Command((ulong)lun), default, default);
    }

    /// <summary>
    /// Asks the target to put every write to a LUN that it has acknowledged on stable storage (SCSI SYNCHRONIZE CACHE).
    /// </summary>
    /// <param name="lun">The LUN to flush.</param>
    /// <param name="cancellationToken"></param>
    internal async ValueTask SynchronizeCacheAsync(long lun, CancellationToken cancellationToken)
    {
        await SendAsync(new ScsiSynchronizeCache10Command((ulong)lun), default, default, cancellationToken).ConfigureAwait(false);
    }

    internal uint NextCommandSequenceNumber()
    {
        return ++CommandSequenceNumber;
    }

    internal uint NextTaskTag()
    {
        return ++CurrentTaskTag;
    }

    internal ushort NextConnectionId()
    {
        return ++_nextConnectionId;
    }

    internal void GetParametersToNegotiate(TextBuffer parameters, KeyUsagePhase phase)
    {
        var properties = GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        foreach (var propInfo in properties)
        {
            var attr = propInfo.GetCustomAttribute<ProtocolKeyAttribute>();

            if (attr != null)
            {
                var value = propInfo.GetGetMethod(true).Invoke(this, null);

                if (attr.ShouldTransmit(value, propInfo.PropertyType, phase, SessionType == SessionType.Discovery))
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

    internal void ConsumeParameters(TextBuffer inParameters, TextBuffer outParameters)
    {
        var properties = GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        foreach (var propInfo in properties)
        {
            var attr = propInfo.GetCustomAttribute<ProtocolKeyAttribute>();
            if (attr != null)
            {
                if (inParameters[attr.Name] != null)
                {
                    if (attr.Name == "FirstBurstLength" && !_negotiatedParameters.ContainsKey(attr.Name))
                    {
                        // FirstBurstLength must not exceed MaxBurstLength (13.14), which is consumed first (properties
                        // come in declaration order): DiscUtils never agrees to a larger FirstBurstLength itself.
                        FirstBurstLength = Math.Min(FirstBurstLength, MaxBurstLength);
                    }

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
    }

    /// <summary>
    /// Settles the keys of the session that DiscUtils proposed and the target did not answer, at the end of the
    /// operational stage (<see cref="ProtocolKeyAttribute.CompleteUnanswered(object, ICollection{string})"/>).
    /// </summary>
    internal void CompleteNegotiation() => ProtocolKeyAttribute.CompleteUnanswered(this, _unansweredProposals);

    #region Protocol Features

    /// <summary>
    /// Gets the name of the iSCSI target this session is connected to.
    /// </summary>
    [ProtocolKey("TargetName", null, KeyUsagePhase.SecurityNegotiation, KeySender.Initiator, KeyType.Declarative, UsedForDiscovery = true)]
    public string TargetName { get; internal set; }

    /// <summary>
    /// Gets or sets the name of the iSCSI initiator seen by the target for this session.
    /// </summary>
    [ProtocolKey("InitiatorName", null, KeyUsagePhase.SecurityNegotiation, KeySender.Initiator, KeyType.Declarative, UsedForDiscovery = true)]
    public string InitiatorName { get; set; } = "iqn.2008-2010-04.discutils.codeplex.com";

    /// <summary>
    /// Gets the friendly name of the iSCSI target this session is connected to.
    /// </summary>
    [ProtocolKey("TargetAlias", "", KeyUsagePhase.All, KeySender.Target, KeyType.Declarative)]
    public string TargetAlias { get; internal set; }

    [ProtocolKey("SessionType", null, KeyUsagePhase.SecurityNegotiation, KeySender.Initiator, KeyType.Declarative, UsedForDiscovery = true)]
    internal SessionType SessionType { get; set; }

    [ProtocolKey("MaxConnections", "1", KeyUsagePhase.OperationalNegotiation, KeySender.Both, KeyType.Negotiated, LeadingConnectionOnly = true, Result = KeyResultFunction.Minimum, MinimumValue = 1, MaximumValue = 65535)]
    internal int MaxConnections { get; set; }

    [ProtocolKey("InitiatorAlias", "", KeyUsagePhase.All, KeySender.Initiator, KeyType.Declarative)]
    internal string InitiatorAlias { get; set; }

    [ProtocolKey("TargetPortalGroupTag", null, KeyUsagePhase.SecurityNegotiation, KeySender.Target, KeyType.Declarative)]
    internal int TargetPortalGroupTag { get; set; }

    [ProtocolKey("InitialR2T", "Yes", KeyUsagePhase.OperationalNegotiation, KeySender.Both, KeyType.Negotiated, LeadingConnectionOnly = true, Result = KeyResultFunction.Or)]
    internal bool InitialR2T { get; set; }

    [ProtocolKey("ImmediateData", "Yes", KeyUsagePhase.OperationalNegotiation, KeySender.Both, KeyType.Negotiated, LeadingConnectionOnly = true, Result = KeyResultFunction.And)]
    internal bool ImmediateData { get; set; }

    [ProtocolKey("MaxBurstLength", "262144", KeyUsagePhase.OperationalNegotiation, KeySender.Both, KeyType.Negotiated, LeadingConnectionOnly = true, Result = KeyResultFunction.Minimum, MinimumValue = 512, MaximumValue = 16777215)]
    internal int MaxBurstLength { get; set; }

    [ProtocolKey("FirstBurstLength", "65536", KeyUsagePhase.OperationalNegotiation, KeySender.Both, KeyType.Negotiated, LeadingConnectionOnly = true, Result = KeyResultFunction.Minimum, MinimumValue = 512, MaximumValue = 16777215)]
    internal int FirstBurstLength { get; set; }

    [ProtocolKey("DefaultTime2Wait", "2", KeyUsagePhase.OperationalNegotiation, KeySender.Both, KeyType.Negotiated, LeadingConnectionOnly = true, Result = KeyResultFunction.Maximum, MinimumValue = 0, MaximumValue = 3600)]
    internal int DefaultTime2Wait { get; set; }

    [ProtocolKey("DefaultTime2Retain", "20", KeyUsagePhase.OperationalNegotiation, KeySender.Both, KeyType.Negotiated, LeadingConnectionOnly = true, Result = KeyResultFunction.Minimum, MinimumValue = 0, MaximumValue = 3600)]
    internal int DefaultTime2Retain { get; set; }

    [ProtocolKey("MaxOutstandingR2T", "1", KeyUsagePhase.OperationalNegotiation, KeySender.Both, KeyType.Negotiated, LeadingConnectionOnly = true, Result = KeyResultFunction.Minimum, MinimumValue = 1, MaximumValue = 65535)]
    internal int MaxOutstandingR2T { get; set; }

    [ProtocolKey("DataPDUInOrder", "Yes", KeyUsagePhase.OperationalNegotiation, KeySender.Both, KeyType.Negotiated, LeadingConnectionOnly = true, Result = KeyResultFunction.Or)]
    internal bool DataPDUInOrder { get; set; }

    [ProtocolKey("DataSequenceInOrder", "Yes", KeyUsagePhase.OperationalNegotiation, KeySender.Both, KeyType.Negotiated, LeadingConnectionOnly = true, Result = KeyResultFunction.Or)]
    internal bool DataSequenceInOrder { get; set; }

    [ProtocolKey("ErrorRecoveryLevel", "0", KeyUsagePhase.OperationalNegotiation, KeySender.Both, KeyType.Negotiated, LeadingConnectionOnly = true, Result = KeyResultFunction.Minimum, MinimumValue = 0, MaximumValue = 2)]
    internal int ErrorRecoveryLevel { get; set; }

    #endregion

    #region Scsi Bus

    /// <summary>
    /// Sends an SCSI command (aka task) to a LUN via the connected target.
    /// </summary>
    /// <param name="cmd">The command to send.</param>
    /// <param name="outBuffer">The data to send with the command.</param>
    /// <param name="inBuffer">The buffer to fill with returned data.</param>
    /// <returns>The number of bytes received.</returns>
    /// <param name="fixedLength">Whether the command must transfer all of its data (a READ or WRITE of whole blocks).</param>
    private int Send(ScsiCommand cmd, ReadOnlySpan<byte> outBuffer, Span<byte> inBuffer, bool fixedLength = false)
    {
        return ActiveConnection.Send(cmd, outBuffer, inBuffer, fixedLength);
    }

    /// <summary>
    /// Sends an SCSI command (aka task) to a LUN via the connected target.
    /// </summary>
    /// <param name="cmd">The command to send.</param>
    /// <param name="outBuffer">The data to send with the command.</param>
    /// <param name="inBuffer">The buffer to fill with returned data.</param>
    /// <param name="cancellationToken"></param>
    /// <returns>The number of bytes received.</returns>
    private ValueTask<int> SendAsync(ScsiCommand cmd, ReadOnlyMemory<byte> outBuffer, Memory<byte> inBuffer, CancellationToken cancellationToken)
    {
        return ActiveConnection.SendAsync(cmd, outBuffer, inBuffer, cancellationToken);
    }

    /// <summary>
    /// Sends an SCSI command (aka task) to a LUN via the connected target.
    /// </summary>
    /// <param name="cmd">The command to send.</param>
    /// <param name="outBuffer">The data to send with the command.</param>
    /// <param name="inBuffer">The buffer to fill with returned data.</param>
    /// <param name="fixedLength">Whether the command must transfer all of its data (a READ or WRITE of whole blocks).</param>
    /// <param name="cancellationToken">Cancels the command.</param>
    /// <returns>The number of bytes transferred.</returns>
    private ValueTask<int> SendAsync(ScsiCommand cmd, ReadOnlyMemory<byte> outBuffer, Memory<byte> inBuffer, bool fixedLength, CancellationToken cancellationToken)
    {
        return ActiveConnection.SendAsync(cmd, outBuffer, inBuffer, fixedLength, cancellationToken);
    }

    private T Send<T>(ScsiCommand cmd, ReadOnlySpan<byte> buffer, int expected)
        where T : ScsiResponse, new()
    {
        return ActiveConnection.Send<T>(cmd, buffer, expected);
    }

    #endregion
}