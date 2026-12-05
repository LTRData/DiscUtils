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
using System.Text;
using DiscUtils.Streams;
using Buffer = DiscUtils.Streams.Buffer;

namespace DiscUtils.Ntfs;

internal sealed class ResidentAttributeRecord : AttributeRecord
{
    private byte _indexedFlag;
    private SparseMemoryBuffer _memoryBuffer;

    public ResidentAttributeRecord(ReadOnlySpan<byte> buffer, out int length, NtfsMountState state = null)
    {
        Read(buffer, out length);
        DataBuffer = state == null ? _memoryBuffer : new NtfsGuardedBuffer(state, _memoryBuffer, this);
    }

    public ResidentAttributeRecord(AttributeType type, string name, ushort id, bool indexed, AttributeFlags flags,
                                   NtfsMountState state = null)
        : base(type, name, id, flags)
    {
        _nonResidentFlag = 0;
        _indexedFlag = (byte)(indexed ? 1 : 0);
        _memoryBuffer = new SparseMemoryBuffer(1024);
        DataBuffer = state == null ? _memoryBuffer : new NtfsGuardedBuffer(state, _memoryBuffer, this);
    }

    public override long AllocatedLength
    {
        get => MathUtilities.RoundUp(DataLength, 8);
        set => throw new NotSupportedException();
    }

    public Buffer DataBuffer { get; }

    public override long DataLength
    {
        get => _memoryBuffer.Capacity;
        set => throw new NotSupportedException();
    }

    public int DataOffset
    {
        get
        {
            byte nameLength = 0;
            if (Name != null)
            {
                nameLength = (byte)Name.Length;
            }

            return MathUtilities.RoundUp(0x18 + nameLength * 2, 8);
        }
    }

    /// <summary>
    /// The amount of initialized data in the attribute (in bytes).
    /// </summary>
    public override long InitializedDataLength
    {
        get => DataLength;
        set => throw new NotSupportedException();
    }

    public override int Size
    {
        get
        {
            byte nameLength = 0;
            ushort nameOffset = 0x18;
            if (Name != null)
            {
                nameLength = (byte)Name.Length;
            }

            var dataOffset = (ushort)MathUtilities.RoundUp(nameOffset + nameLength * 2, 8);
            return (int)MathUtilities.RoundUp(dataOffset + _memoryBuffer.Capacity, 8);
        }
    }

    public override long StartVcn => 0;

    public override IBuffer GetReadOnlyDataBuffer(INtfsContext context)
    {
        return DataBuffer;
    }

    public override CookedDataRuns GetCookedDataRuns() => new();

    public override IEnumerable<Range<long, long>> GetClusters() => [];

    public override int Write(Span<byte> buffer)
    {
        byte nameLength = 0;
        ushort nameOffset = 0;
        if (Name != null)
        {
            nameOffset = 0x18;
            nameLength = (byte)Name.Length;
        }

        var dataOffset = (ushort)MathUtilities.RoundUp(0x18 + nameLength * 2, 8);
        var length = (int)MathUtilities.RoundUp(dataOffset + _memoryBuffer.Capacity, 8);

        EndianUtilities.WriteBytesLittleEndian((uint)_type, buffer[..]);
        EndianUtilities.WriteBytesLittleEndian(length, buffer[0x04..]);
        buffer[0x08] = _nonResidentFlag;
        buffer[0x09] = nameLength;
        EndianUtilities.WriteBytesLittleEndian(nameOffset, buffer[0x0A..]);
        EndianUtilities.WriteBytesLittleEndian((ushort)_flags, buffer[0x0C..]);
        EndianUtilities.WriteBytesLittleEndian(_attributeId, buffer[0x0E..]);
        EndianUtilities.WriteBytesLittleEndian((int)_memoryBuffer.Capacity, buffer[0x10..]);
        EndianUtilities.WriteBytesLittleEndian(dataOffset, buffer[0x14..]);
        buffer[0x16] = _indexedFlag;
        buffer[0x17] = 0; // Padding

        if (Name != null)
        {
            Encoding.Unicode.GetBytes(Name.AsSpan(), buffer.Slice(nameOffset, nameLength * 2));
        }

        _memoryBuffer.Read(0, buffer.Slice(dataOffset, (int)_memoryBuffer.Capacity));

        return length;
    }

    public override void Dump(TextWriter writer, string indent)
    {
        base.Dump(writer, indent);
        writer.WriteLine($"{indent}     Data Length: {DataLength}");
        writer.WriteLine($"{indent}         Indexed: {_indexedFlag}");
    }

    protected override void Read(ReadOnlySpan<byte> buffer, out int length)
    {
        base.Read(buffer, out length);

        var dataLength = EndianUtilities.ToUInt32LittleEndian(buffer[0x10..]);
        var dataOffset = EndianUtilities.ToUInt16LittleEndian(buffer[0x14..]);
        _indexedFlag = buffer[0x16];

        if (dataOffset < 0x18 || dataOffset + (long)dataLength > length)
        {
            throw new IOException("Corrupt attribute, data outside of attribute");
        }

        _memoryBuffer = new SparseMemoryBuffer(1024);
        _memoryBuffer.Write(0, buffer.Slice(dataOffset, (int)dataLength));
    }
}