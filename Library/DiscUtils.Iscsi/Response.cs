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
using System;

namespace DiscUtils.Iscsi;

internal class Response : BaseResponse
{
    public uint BidiReadResidualCount;
    public uint ExpectedDataSequenceNumber;
    public BasicHeaderSegment Header;
    public uint ResidualCount;
    public byte ResponseCode;
    public ScsiStatus Status;

    /// <summary>The O bit: the target had more data than the Expected Data Transfer Length (RFC 7143 11.4.1).</summary>
    public bool ResidualOverflow;

    /// <summary>The U bit: the target transferred less than the Expected Data Transfer Length (RFC 7143 11.4.1).</summary>
    public bool ResidualUnderflow;

    /// <summary>The o bit, for the read part of a bidirectional command (RFC 7143 11.4.1).</summary>
    public bool BidiReadResidualOverflow;

    /// <summary>The u bit, for the read part of a bidirectional command (RFC 7143 11.4.1).</summary>
    public bool BidiReadResidualUnderflow;

    public override void Parse(ProtocolDataUnit pdu)
    {
        Parse(pdu.HeaderData);
    }

    public void Parse(ReadOnlySpan<byte> headerData)
    {
        Header = new BasicHeaderSegment();
        Header.ReadFrom(headerData);

        if (Header.OpCode != OpCode.ScsiResponse)
        {
            throw new InvalidProtocolException($"Invalid opcode in response, expected {OpCode.ScsiResponse} was {Header.OpCode}");
        }

        BidiReadResidualOverflow = (headerData[1] & 0x10) != 0;
        BidiReadResidualUnderflow = (headerData[1] & 0x08) != 0;
        ResidualOverflow = (headerData[1] & 0x04) != 0;
        ResidualUnderflow = (headerData[1] & 0x02) != 0;
        ResponseCode = headerData[2];
        StatusPresent = true;
        Status = (ScsiStatus)headerData[3];
        StatusSequenceNumber = EndianUtilities.ToUInt32BigEndian(headerData[24..]);
        ExpectedCommandSequenceNumber = EndianUtilities.ToUInt32BigEndian(headerData[28..]);
        MaxCommandSequenceNumber = EndianUtilities.ToUInt32BigEndian(headerData[32..]);
        ExpectedDataSequenceNumber = EndianUtilities.ToUInt32BigEndian(headerData[36..]);
        BidiReadResidualCount = EndianUtilities.ToUInt32BigEndian(headerData[40..]);
        ResidualCount = EndianUtilities.ToUInt32BigEndian(headerData[44..]);
    }
}