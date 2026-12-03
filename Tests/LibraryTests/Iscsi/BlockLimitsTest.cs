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
using DiscUtils.Iscsi;
using Xunit;

namespace LibraryTests.Iscsi;

public class BlockLimitsTest
{
    private static byte[] Page(uint maximumTransferBlocks)
    {
        // Block Limits VPD page (SBC-3 6.6.4): byte 1 = page code B0h, bytes 8..11 = MAXIMUM TRANSFER LENGTH.
        var page = new byte[64];
        page[1] = 0xB0;
        page[3] = 0x3C;
        page[8] = (byte)(maximumTransferBlocks >> 24);
        page[9] = (byte)(maximumTransferBlocks >> 16);
        page[10] = (byte)(maximumTransferBlocks >> 8);
        page[11] = (byte)maximumTransferBlocks;
        return page;
    }

    [Fact]
    public void MaximumTransferLengthIsInBlocks()
    {
        // LIO block backstore over LVM: hw_max_sectors 2560 (1.25 MB).
        Assert.Equal(2560 * 512, Session.ParseMaximumTransferLength(Page(2560), 512));
        Assert.Equal(256 * 4096, Session.ParseMaximumTransferLength(Page(256), 4096));
    }

    [Fact]
    public void NoLimitReportedMeansUnknown()
    {
        Assert.Null(Session.ParseMaximumTransferLength(Page(0), 512));
    }

    [Fact]
    public void AnotherPageOrAShortAnswerIsIgnored()
    {
        var other = Page(2560);
        other[1] = 0x83;
        Assert.Null(Session.ParseMaximumTransferLength(other, 512));
        Assert.Null(Session.ParseMaximumTransferLength(Page(2560).AsSpan(0, 8), 512));
    }

    [Fact]
    public void HugeLimitsAreCapped()
    {
        Assert.Equal(Session.MaxTransferLengthCap, Session.ParseMaximumTransferLength(Page(uint.MaxValue), 512));
    }
}
