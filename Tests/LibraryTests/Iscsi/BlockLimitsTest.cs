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
using DiscUtils.Iscsi;
using Xunit;

namespace LibraryTests.Iscsi;

/// <summary>
/// The Block Limits VPD page (SBC-3 6.6.4) as <see cref="Session.ParseMaximumTransferLength"/> reads it, and the command
/// size <see cref="DiskStream.GetBytesPerCommand"/> derives from it. The expected values follow from the page layout
/// in SPC-4 7.8.1 and SBC-3 6.6.4, written out byte by byte here.
/// </summary>
public class BlockLimitsTest
{
    /// <summary>A Block Limits page as SBC-3 defines it (PAGE LENGTH 003Ch), for a direct access block device.</summary>
    private static byte[] Page(uint maximumTransferBlocks, ushort pageLength = 0x3C, int size = 64)
    {
        var page = new byte[size];
        page[0] = 0x00; // PERIPHERAL QUALIFIER 000b, PERIPHERAL DEVICE TYPE 00h
        page[1] = 0xB0; // PAGE CODE
        BinaryPrimitives.WriteUInt16BigEndian(page.AsSpan(2), pageLength);
        BinaryPrimitives.WriteUInt32BigEndian(page.AsSpan(8), maximumTransferBlocks);
        return page;
    }

    [Theory]
    [InlineData(2560u)]        // LIO over a block device whose max_sectors is 2560
    [InlineData(1u)]
    [InlineData(uint.MaxValue)]
    public void MaximumTransferLengthIsBytes8To11InBlocks(uint blocks)
    {
        Assert.Equal(blocks, Session.ParseMaximumTransferLength(Page(blocks)));
    }

    [Fact]
    public void TheSixteenBytePageOfSbc2HasTheFieldToo()
    {
        Assert.Equal(128u, Session.ParseMaximumTransferLength(Page(128, pageLength: 0x0C, size: 16)));
    }

    [Fact]
    public void ZeroMeansNoLimitReported()
    {
        Assert.Null(Session.ParseMaximumTransferLength(Page(0)));
    }

    [Fact]
    public void AnotherPageCodeIsNotTheBlockLimitsPage()
    {
        var page = Page(2560);
        page[1] = 0x83;
        Assert.Null(Session.ParseMaximumTransferLength(page));
    }

    [Theory]
    [InlineData(0x05)] // CD/DVD device: Block Limits is an SBC page
    [InlineData(0x20)] // PERIPHERAL QUALIFIER 001b: no device connected to this LUN
    [InlineData(0x7F)] // PERIPHERAL QUALIFIER 011b: not capable of supporting a device
    public void OnlyAConnectedDirectAccessDeviceIsAsked(byte peripheral)
    {
        var page = Page(2560);
        page[0] = peripheral;
        Assert.Null(Session.ParseMaximumTransferLength(page));
    }

    [Theory]
    [InlineData(64, 4)]  // PAGE LENGTH says the field is not there, even if bytes follow
    [InlineData(64, 7)]
    [InlineData(11, 0x3C)] // the response ends before byte 11
    [InlineData(3, 0x3C)]  // not even a page header
    public void TheFieldMustBeWithinThePageAndTheResponse(int received, ushort pageLength)
    {
        Assert.Null(Session.ParseMaximumTransferLength(Page(2560, pageLength).AsSpan(0, received)));
    }

    [Fact]
    public void ThePageLengthCoveringTheFieldIsEnough()
    {
        Assert.Equal(2560u, Session.ParseMaximumTransferLength(Page(2560, pageLength: 8).AsSpan(0, 12)));
    }

    [Theory]
    [InlineData(2560u, 512, 2560 * 512)]              // the LUN's limit
    [InlineData(256u, 4096, 256 * 4096)]
    [InlineData(1u, 4096, 4096)]                      // one block: still a command
    [InlineData(uint.MaxValue, 512, 16 << 20)]        // capped at 16 MiB
    [InlineData(65536u, 4096, 16 << 20)]
    [InlineData(uint.MaxValue, 520, (16 << 20) / 520 * 520)] // the cap in whole blocks
    [InlineData(4u, 32 << 20, 32 << 20)]              // a block larger than the cap: one block per command
    public void ReportedLimitIsUsedUpToTheCap(uint limitBlocks, int blockSize, int expected)
    {
        Assert.Equal(expected, DiskStream.GetBytesPerCommand(limitBlocks, blockSize));
    }

    [Theory]
    [InlineData(512, 256 * 1024)]
    [InlineData(4096, 256 * 1024)]
    [InlineData(520, 256 * 1024 / 520 * 520)]
    [InlineData(1 << 20, 1 << 20)] // at least one block
    public void WithoutALimitTheDefaultIsUsed(int blockSize, int expected)
    {
        Assert.Equal(expected, DiskStream.GetBytesPerCommand(null, blockSize));
    }
}
