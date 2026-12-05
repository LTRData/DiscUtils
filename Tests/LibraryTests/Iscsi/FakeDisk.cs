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
using System.IO;
using Xunit;

namespace LibraryTests.Iscsi;

/// <summary>What the Block Limits VPD page (SBC-3 6.6.4) of a <see cref="FakeDisk"/> looks like.</summary>
public enum FakeBlockLimits
{
    /// <summary>The SBC-3 page, with <see cref="FakeDisk.MaximumTransferLengthBlocks"/>.</summary>
    Reported,

    /// <summary>The page is not supported: CHECK CONDITION, ILLEGAL REQUEST, INVALID FIELD IN CDB (SPC-4).</summary>
    NotSupported,

    /// <summary>The INQUIRY fails with NOT READY, which says nothing about the page.</summary>
    NotReady,

    /// <summary>The page with MAXIMUM TRANSFER LENGTH 0: no limit reported.</summary>
    NoLimitReported,

    /// <summary>Another page than the one asked for.</summary>
    OtherPageCode,

    /// <summary>A PAGE LENGTH too short to hold MAXIMUM TRANSFER LENGTH (bytes 8-11), with a limit in those bytes.</summary>
    PageLengthTooShort,

    /// <summary>Fewer bytes than MAXIMUM TRANSFER LENGTH needs.</summary>
    Truncated,

    /// <summary>A PERIPHERAL DEVICE TYPE other than direct access block device.</summary>
    OtherDeviceType,
}

/// <summary>How <see cref="FakeDisk"/> completes one READ or WRITE incompletely, with good status.</summary>
public enum FakeShortTransfer
{
    /// <summary>A READ sends half its blocks, with the residual underflow RFC 7143 requires.</summary>
    ReadHalfWithUnderflow,

    /// <summary>A READ sends half its blocks without a residual.</summary>
    ReadHalfWithoutResidual,

    /// <summary>A WRITE receives all its data, then reports an underflow of half of it: half was used.</summary>
    WriteAllThenUnderflow,

    /// <summary>A WRITE asks for half its data, then reports the matching underflow.</summary>
    WriteHalfWithUnderflow,
}

/// <summary>A READ or WRITE command as <see cref="FakeDisk"/> served it.</summary>
internal sealed record FakeTransfer(byte OperationCode, long LogicalBlockAddress, int Blocks, int ExpectedDataTransferLength, FakeWrite? Write);

/// <summary>
/// A LUN behind <see cref="FakeTarget"/>: answers the commands a DiskStream sends (INQUIRY with the Block Limits page,
/// READ CAPACITY, READ and WRITE with 10 and 16 byte CDBs, SYNCHRONIZE CACHE) and logs each READ and WRITE.
/// <para>
/// Each command is logged and its effect stored before its status is sent, so a test may look at the disk once the
/// initiator has the status. The device checks what an SBC device server would refuse: a transfer beyond the capacity or above its
/// MAXIMUM TRANSFER LENGTH, and an expected data transfer length that does not match the CDB. The data moves through
/// <see cref="FakeTarget.SendReadData"/> and <see cref="FakeTarget.ReceiveWriteData"/>, which enforce the negotiated
/// iSCSI limits. Blocks never written read as a pattern of their LBA, so any part of a large LUN can be checked
/// without storing it.
/// </para>
/// </summary>
internal sealed class FakeDisk
{
    private readonly Dictionary<long, byte[]> _written = [];

    public FakeDisk(int blockSize, long blockCount)
    {
        BlockSize = blockSize;
        BlockCount = blockCount;
    }

    public int BlockSize { get; }

    public long BlockCount { get; }

    public FakeBlockLimits BlockLimits { get; init; } = FakeBlockLimits.Reported;

    /// <summary>MAXIMUM TRANSFER LENGTH in blocks (the default is what LIO reports for a typical block device).</summary>
    public uint MaximumTransferLengthBlocks { get; init; } = 2560;

    /// <summary>The data segment of each Data-In PDU the target sends.</summary>
    public int DataInSegmentLength { get; init; } = 64 * 1024;

    /// <summary>The length of each Data-In sequence, or <see langword="null"/> for the negotiated MaxBurstLength.</summary>
    public int? DataInSequenceLength { get; init; }

    /// <summary>The Desired Data Transfer Length of each R2T, or <see langword="null"/> for the negotiated MaxBurstLength.</summary>
    public int? R2TLength { get; init; }

    /// <summary>Every READ and WRITE served, in order.</summary>
    public List<FakeTransfer> Transfers { get; } = [];

    /// <summary>The READ or WRITE (as an index into <see cref="Transfers"/>) to complete incompletely, if any.</summary>
    public int? ShortTransferAt { get; set; }

    /// <summary>How the transfer at <see cref="ShortTransferAt"/> is completed.</summary>
    public FakeShortTransfer ShortTransfer { get; set; }

    /// <summary>The content of a block: what was written to it, or else the pattern of its LBA.</summary>
    public byte[] ReadBlock(long lba)
    {
        if (_written.TryGetValue(lba, out var block))
        {
            return block;
        }

        block = new byte[BlockSize];
        Pattern(lba, block);
        return block;
    }

    /// <summary>The content of a never written block at <paramref name="lba"/>.</summary>
    public static void Pattern(long lba, Span<byte> block)
    {
        for (var i = 0; i < block.Length; i++)
        {
            block[i] = (byte)((lba * 131) + (lba >> 32) + (i * 7) + (i >> 8));
        }
    }

    /// <summary>
    /// Serves commands until the initiator goes away (or the test disconnects the target).
    /// </summary>
    public void Serve(FakeTarget target)
    {
        while (true)
        {
            FakeCommand command;
            try
            {
                command = target.ReadCommand();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                return;
            }

            var cdb = command.Cdb;
            switch (cdb[0])
            {
                case 0x12: // INQUIRY
                    Inquiry(target, command);
                    break;

                case 0x9E when (cdb[1] & 0x1F) == 0x10: // READ CAPACITY(16)
                    var capacity16 = new byte[32];
                    BinaryPrimitives.WriteInt64BigEndian(capacity16, BlockCount - 1);
                    BinaryPrimitives.WriteInt32BigEndian(capacity16.AsSpan(8), BlockSize);
                    SendData(target, command, capacity16, BinaryPrimitives.ReadInt32BigEndian(cdb[10..]));
                    break;

                case 0x25: // READ CAPACITY(10)
                    var capacity10 = new byte[8];
                    BinaryPrimitives.WriteUInt32BigEndian(capacity10, (uint)Math.Min(BlockCount - 1, uint.MaxValue));
                    BinaryPrimitives.WriteInt32BigEndian(capacity10.AsSpan(4), BlockSize);
                    SendData(target, command, capacity10, 8);
                    break;

                case 0x28: // READ(10)
                    Read(target, command, BinaryPrimitives.ReadUInt32BigEndian(cdb[2..]), BinaryPrimitives.ReadUInt16BigEndian(cdb[7..]));
                    break;

                case 0x88: // READ(16)
                    Read(target, command, BinaryPrimitives.ReadInt64BigEndian(cdb[2..]), BinaryPrimitives.ReadInt32BigEndian(cdb[10..]));
                    break;

                case 0x2A: // WRITE(10)
                    Write(target, command, BinaryPrimitives.ReadUInt32BigEndian(cdb[2..]), BinaryPrimitives.ReadUInt16BigEndian(cdb[7..]));
                    break;

                case 0x8A: // WRITE(16)
                    Write(target, command, BinaryPrimitives.ReadInt64BigEndian(cdb[2..]), BinaryPrimitives.ReadInt32BigEndian(cdb[10..]));
                    break;

                case 0x35: // SYNCHRONIZE CACHE(10)
                    target.Respond(command.Header, 0x21, DiscUtils.Iscsi.ScsiStatus.Good);
                    break;

                default: // INVALID COMMAND OPERATION CODE
                    target.RespondCheckCondition(command, senseKey: 0x05, asc: 0x20, ascq: 0x00);
                    break;
            }
        }
    }

    private void Inquiry(FakeTarget target, FakeCommand command)
    {
        var cdb = command.Cdb;
        var allocationLength = BinaryPrimitives.ReadUInt16BigEndian(cdb[3..]);
        if ((cdb[1] & 0x01) == 0)
        {
            // Standard INQUIRY data (SPC-4 6.6.2): a direct access block device.
            var standard = new byte[36];
            standard[2] = 0x06; // SPC-4
            standard[3] = 0x02; // response data format
            standard[4] = 31;   // additional length
            SendData(target, command, standard, allocationLength);
            return;
        }

        Assert.Equal(0xB0, cdb[2]); // the only VPD page DiscUtils asks for
        var page = new byte[64];
        page[1] = 0xB0;
        BinaryPrimitives.WriteUInt16BigEndian(page.AsSpan(2), 0x3C);
        BinaryPrimitives.WriteUInt32BigEndian(page.AsSpan(8), MaximumTransferLengthBlocks);
        switch (BlockLimits)
        {
            case FakeBlockLimits.NotSupported:
                target.RespondCheckCondition(command, senseKey: 0x05, asc: 0x24, ascq: 0x00);
                return;

            case FakeBlockLimits.NotReady:
                target.RespondCheckCondition(command, senseKey: 0x02, asc: 0x04, ascq: 0x00);
                return;

            case FakeBlockLimits.NoLimitReported:
                BinaryPrimitives.WriteUInt32BigEndian(page.AsSpan(8), 0);
                break;

            case FakeBlockLimits.OtherPageCode:
                page[1] = 0x83;
                break;

            case FakeBlockLimits.PageLengthTooShort:
                BinaryPrimitives.WriteUInt16BigEndian(page.AsSpan(2), 4);
                break;

            case FakeBlockLimits.Truncated:
                page = page.AsSpan(0, 10).ToArray();
                break;

            case FakeBlockLimits.OtherDeviceType:
                page[0] = 0x05;
                break;
        }

        SendData(target, command, page, allocationLength);
    }

    private void Read(FakeTarget target, FakeCommand command, long lba, int blocks)
    {
        var data = Transfer(command, lba, blocks, write: false);
        for (var i = 0; i < blocks; i++)
        {
            ReadBlock(lba + i).CopyTo(data, i * BlockSize);
        }

        if (blocks == 0)
        {
            target.Respond(command.Header, 0x21, DiscUtils.Iscsi.ScsiStatus.Good);
            return;
        }

        var sent = data.Length;
        var signalUnderflow = true;
        if (ShortTransferAt == Transfers.Count - 1)
        {
            sent = blocks / 2 * BlockSize;
            signalUnderflow = ShortTransfer == FakeShortTransfer.ReadHalfWithUnderflow;
        }

        target.SendReadData(command, data.AsSpan(0, sent), DataInSegmentLength, DataInSequenceLength ?? target.MaxBurstLength, statusInLastDataIn: true, signalUnderflow);
    }

    private void Write(FakeTarget target, FakeCommand command, long lba, int blocks)
    {
        Transfer(command, lba, blocks, write: true);
        var used = blocks;
        int? stopAfter = null;
        if (ShortTransferAt == Transfers.Count - 1)
        {
            used = blocks / 2;
            if (ShortTransfer == FakeShortTransfer.WriteHalfWithUnderflow)
            {
                stopAfter = used * BlockSize;
            }
        }

        var write = target.ReceiveWriteData(command, R2TLength ?? target.MaxBurstLength, stopAfter, respond: false);
        Transfers[^1] = Transfers[^1] with { Write = write };
        for (var i = 0; i < used; i++)
        {
            _written[lba + i] = write.Data.AsSpan(i * BlockSize, BlockSize).ToArray();
        }

        // Only now: the test may look at the disk as soon as the initiator has the status.
        var underflow = (uint)((blocks - used) * BlockSize);
        target.Respond(command.Header, 0x21, DiscUtils.Iscsi.ScsiStatus.Good, underflow != 0 ? FakeTarget.Underflow : (byte)0, underflow);
    }

    /// <summary>Checks a READ or WRITE as the device server would, logs it, and returns a buffer for its data.</summary>
    private byte[] Transfer(FakeCommand command, long lba, int blocks, bool write)
    {
        Assert.True(write ? command.Writes : command.Reads);
        Assert.InRange(blocks, 0, int.MaxValue);
        Assert.True(lba >= 0 && lba + blocks <= BlockCount, $"LBA {lba} + {blocks} blocks beyond the capacity of {BlockCount} blocks");
        if (BlockLimits == FakeBlockLimits.Reported)
        {
            Assert.True(blocks <= MaximumTransferLengthBlocks, $"{blocks} blocks, MAXIMUM TRANSFER LENGTH is {MaximumTransferLengthBlocks}");
        }

        Assert.Equal((long)blocks * BlockSize, command.ExpectedDataTransferLength);
        Transfers.Add(new FakeTransfer(command.Cdb[0], lba, blocks, command.ExpectedDataTransferLength, null));
        return new byte[blocks * BlockSize];
    }

    /// <summary>Sends parameter data, cut to the allocation length, in one Data-In with GOOD status.</summary>
    private static void SendData(FakeTarget target, FakeCommand command, byte[] data, int allocationLength)
    {
        var length = Math.Min(Math.Min(data.Length, allocationLength), command.ExpectedDataTransferLength);
        target.SendReadData(command, data.AsSpan(0, length), Math.Max(length, 1), Math.Max(length, 1), statusInLastDataIn: true);
    }
}
