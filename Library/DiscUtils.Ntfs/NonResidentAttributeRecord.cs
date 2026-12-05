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

namespace DiscUtils.Ntfs;

internal sealed class NonResidentAttributeRecord : AttributeRecord
{
    private const ushort DefaultCompressionUnitSize = 4;
    private ulong _compressedSize;
    private ushort _compressionUnitSize;
    private ulong _dataAllocatedSize;
    private ulong _dataRealSize;

    private ushort _dataRunsOffset;
    private ulong _initializedDataSize;
    private ulong _lastVCN;

    private ulong _startingVCN;

    public NonResidentAttributeRecord(ReadOnlySpan<byte> buffer, out int length)
    {
        Read(buffer, out length);
    }

    public NonResidentAttributeRecord(AttributeType type, string name, ushort id, AttributeFlags flags,
                                      long firstCluster, ulong numClusters, uint bytesPerCluster)
        : base(type, name, id, flags)
    {
        _nonResidentFlag = 1;
        DataRuns = numClusters == 0 ? [] : [new DataRun(firstCluster, checked((long)numClusters), false)];
        _lastVCN = numClusters - 1;
        _dataAllocatedSize = bytesPerCluster * numClusters;
        _dataRealSize = bytesPerCluster * numClusters;
        _initializedDataSize = bytesPerCluster * numClusters;

        if ((flags & (AttributeFlags.Compressed | AttributeFlags.Sparse)) != 0)
        {
            _compressionUnitSize = DefaultCompressionUnitSize;
        }
    }

    public NonResidentAttributeRecord(AttributeType type, string name, ushort id, AttributeFlags flags,
                                      long startVcn, List<DataRun> dataRuns)
        : base(type, name, id, flags)
    {
        _nonResidentFlag = 1;
        DataRuns = dataRuns;
        _startingVCN = (ulong)startVcn;

        if ((flags & (AttributeFlags.Compressed | AttributeFlags.Sparse)) != 0)
        {
            _compressionUnitSize = DefaultCompressionUnitSize;
        }

        // An extent without runs ends one cluster before it starts, so an empty
        // attribute has HighestVcn = LowestVcn - 1 (that is -1 for the first extent).
        _lastVCN = unchecked(_startingVCN - 1);
        if (dataRuns != null)
        {
            foreach (var run in dataRuns)
            {
                _lastVCN = unchecked(_lastVCN + (ulong)run.RunLength);
            }
        }
    }

    /// <summary>
    /// The amount of space occupied by the attribute (in bytes).
    /// </summary>
    public override long AllocatedLength
    {
        get => (long)_dataAllocatedSize;
        set => _dataAllocatedSize = (ulong)value;
    }

    public long CompressedDataSize
    {
        get => (long)_compressedSize;
        set => _compressedSize = (ulong)value;
    }

    /// <summary>
    /// Gets or sets the size of a compression unit (in clusters).
    /// </summary>
    public int CompressionUnitSize
    {
        get => 1 << _compressionUnitSize;
        set => _compressionUnitSize = (ushort)MathUtilities.Log2(value);
    }

    /// <summary>
    /// The amount of data in the attribute (in bytes).
    /// </summary>
    public override long DataLength
    {
        get => (long)_dataRealSize;
        set => _dataRealSize = (ulong)value;
    }

    public List<DataRun> DataRuns { get; private set; }

    /// <summary>
    /// The amount of initialized data in the attribute (in bytes).
    /// </summary>
    public override long InitializedDataLength
    {
        get => (long)_initializedDataSize;
        set => _initializedDataSize = (ulong)value;
    }

    public long LastVcn
    {
        get => (long)_lastVCN;
        set => _lastVCN = (ulong)value;
    }

    public override int Size
    {
        get
        {
            byte nameLength = 0;
            var nameOffset =
                (ushort)((Flags & (AttributeFlags.Compressed | AttributeFlags.Sparse)) != 0 ? 0x48 : 0x40);
            if (Name != null)
            {
                nameLength = (byte)Name.Length;
            }

            var dataOffset = (ushort)MathUtilities.RoundUp(nameOffset + nameLength * 2, 8);

            // Write out data first, since we know where it goes...
            var dataLen = 0;
            foreach (var run in DataRuns)
            {
                dataLen += run.Size;
            }

            dataLen++; // NULL terminator

            return MathUtilities.RoundUp(dataOffset + dataLen, 8);
        }
    }

    internal bool HasImplicitHighestVcn { get; private set; }

    internal void ValidateImplicitCoverage(long clusterSize, int extentCount)
    {
        if (HasImplicitHighestVcn && (extentCount != 1 || AllocatedLength < 0 ||
            AllocatedLength % clusterSize != 0 || AllocatedLength / clusterSize != LastVcn + 1))
        {
            throw new IOException("Implicit highest VCN disagrees with the single extent allocation");
        }
    }

    public override long StartVcn => (long)_startingVCN;

    public void ReplaceRun(DataRun oldRun, DataRun newRun)
    {
        var idx = DataRuns.IndexOf(oldRun);
        if (idx < 0)
        {
            throw new ArgumentException("Attempt to replace non-existant run", nameof(oldRun));
        }

        DataRuns[idx] = newRun;
    }

    public int RemoveRun(DataRun run)
    {
        var idx = DataRuns.IndexOf(run);
        if (idx < 0)
        {
            throw new ArgumentException("Attempt to remove non-existant run", nameof(run));
        }

        DataRuns.RemoveAt(idx);
        return idx;
    }

    public void InsertRun(DataRun existingRun, DataRun newRun)
    {
        var idx = DataRuns.IndexOf(existingRun);
        if (idx < 0)
        {
            throw new ArgumentException("Attempt to replace non-existant run", nameof(existingRun));
        }

        DataRuns.Insert(idx + 1, newRun);
    }

    public void InsertRun(int index, DataRun newRun)
    {
        DataRuns.Insert(index, newRun);
    }

    public override IEnumerable<Range<long, long>> GetClusters()
    {
        var cookedRuns = DataRuns;

        long start = 0;
        foreach (var run in cookedRuns)
        {
            if (!run.IsSparse)
            {
                start += run.RunOffset;
                yield return new Range<long, long>(start, run.RunLength);
            }
        }
    }

    public override IBuffer GetReadOnlyDataBuffer(INtfsContext context)
    {
        ValidateImplicitCoverage(context.BiosParameterBlock.BytesPerCluster, 1);
        return new NonResidentDataBuffer(context, this);
    }

    public override CookedDataRuns GetCookedDataRuns() =>
        new(DataRuns.ConvertAll(static run => new DataRun(run.RunOffset, run.RunLength, run.IsSparse)), this);

    public override int Write(Span<byte> buffer)
    {
        ushort headerLength = 0x40;
        if ((Flags & (AttributeFlags.Compressed | AttributeFlags.Sparse)) != 0)
        {
            headerLength += 0x08;
        }

        byte nameLength = 0;
        var nameOffset = headerLength;
        if (Name != null)
        {
            nameLength = (byte)Name.Length;
        }

        var dataOffset = (ushort)MathUtilities.RoundUp(headerLength + nameLength * 2, 8);

        // Write out data first, since we know where it goes...
        var dataLen = 0;
        foreach (var run in DataRuns)
        {
            dataLen += run.Write(buffer[(dataOffset + dataLen)..]);
        }

        buffer[dataOffset + dataLen] = 0; // NULL terminator
        dataLen++;

        var length = MathUtilities.RoundUp(dataOffset + dataLen, 8);

        EndianUtilities.WriteBytesLittleEndian((uint)_type, buffer[..]);
        EndianUtilities.WriteBytesLittleEndian(length, buffer[0x04..]);
        buffer[0x08] = _nonResidentFlag;
        buffer[0x09] = nameLength;
        EndianUtilities.WriteBytesLittleEndian(nameOffset, buffer[0x0A..]);
        EndianUtilities.WriteBytesLittleEndian((ushort)_flags, buffer[0x0C..]);
        EndianUtilities.WriteBytesLittleEndian(_attributeId, buffer[0x0E..]);

        EndianUtilities.WriteBytesLittleEndian(_startingVCN, buffer[0x10..]);
        EndianUtilities.WriteBytesLittleEndian(_lastVCN, buffer[0x18..]);
        EndianUtilities.WriteBytesLittleEndian(dataOffset, buffer[0x20..]);
        EndianUtilities.WriteBytesLittleEndian(_compressionUnitSize, buffer[0x22..]);
        EndianUtilities.WriteBytesLittleEndian((uint)0, buffer[0x24..]); // Padding
        EndianUtilities.WriteBytesLittleEndian(_dataAllocatedSize, buffer[0x28..]);
        EndianUtilities.WriteBytesLittleEndian(_dataRealSize, buffer[0x30..]);
        EndianUtilities.WriteBytesLittleEndian(_initializedDataSize, buffer[0x38..]);
        if ((Flags & (AttributeFlags.Compressed | AttributeFlags.Sparse)) != 0)
        {
            EndianUtilities.WriteBytesLittleEndian(_compressedSize, buffer[0x40..]);
        }

        if (Name != null)
        {
            Encoding.Unicode.GetBytes(Name.AsSpan(), buffer.Slice(nameOffset, nameLength * 2));
        }

        return length;
    }

    public AttributeRecord Split(int suggestedSplitIdx)
    {
        int splitIdx;
        if (suggestedSplitIdx <= 0 || suggestedSplitIdx >= DataRuns.Count)
        {
            splitIdx = DataRuns.Count / 2;
        }
        else
        {
            splitIdx = suggestedSplitIdx;
        }

        var splitVcn = (long)_startingVCN;
        long splitLcn = 0;
        for (var i = 0; i < splitIdx; ++i)
        {
            splitVcn += DataRuns[i].RunLength;
            splitLcn += DataRuns[i].RunOffset;
        }

        var newRecordRuns = new List<DataRun>();
        while (DataRuns.Count > splitIdx)
        {
            var run = DataRuns[splitIdx];

            DataRuns.RemoveAt(splitIdx);
            newRecordRuns.Add(run);
        }

        // Each extent has implicit start LCN=0, so have to make stored runs match reality.
        // However, take care not to stomp on 'sparse' runs that may be at the start of the
        // new extent (indicated by Zero run offset).
        for (var i = 0; i < newRecordRuns.Count; ++i)
        {
            if (!newRecordRuns[i].IsSparse)
            {
                newRecordRuns[i].RunOffset += splitLcn;
                break;
            }
        }

        _lastVCN = (ulong)splitVcn - 1;

        return new NonResidentAttributeRecord(_type, _name, 0, _flags, splitVcn, newRecordRuns)
        {
            _compressionUnitSize = _compressionUnitSize,
        };
    }

    public override void Dump(TextWriter writer, string indent)
    {
        base.Dump(writer, indent);
        writer.WriteLine($"{indent}     Starting VCN: {_startingVCN}");
        writer.WriteLine($"{indent}         Last VCN: {_lastVCN}");
        writer.WriteLine($"{indent}   Comp Unit Size: {_compressionUnitSize}");
        writer.WriteLine($"{indent}   Allocated Size: {_dataAllocatedSize}");
        writer.WriteLine($"{indent}        Real Size: {_dataRealSize}");
        writer.WriteLine($"{indent}   Init Data Size: {_initializedDataSize}");
        if ((Flags & (AttributeFlags.Compressed | AttributeFlags.Sparse)) != 0)
        {
            writer.WriteLine($"{indent}  Compressed Size: {_compressedSize}");
        }

        var runStr = string.Empty;

        foreach (var run in DataRuns)
        {
            runStr += $" {run}";
        }

        writer.WriteLine($"{indent}        Data Runs:{runStr}");
    }

    protected override void Read(ReadOnlySpan<byte> buffer, out int length)
    {
        DataRuns = null;

        base.Read(buffer, out length);
        if (length < 0x40)
        {
            throw new IOException("Corrupt attribute, nonresident header outside of attribute");
        }

        // Nothing below may read past this attribute into the next one.
        buffer = buffer[..length];

        _startingVCN = EndianUtilities.ToUInt64LittleEndian(buffer[0x10..]);
        _lastVCN = EndianUtilities.ToUInt64LittleEndian(buffer[0x18..]);
        _dataRunsOffset = EndianUtilities.ToUInt16LittleEndian(buffer[0x20..]);
        _compressionUnitSize = EndianUtilities.ToUInt16LittleEndian(buffer[0x22..]);
        _dataAllocatedSize = EndianUtilities.ToUInt64LittleEndian(buffer[0x28..]);
        _dataRealSize = EndianUtilities.ToUInt64LittleEndian(buffer[0x30..]);
        _initializedDataSize = EndianUtilities.ToUInt64LittleEndian(buffer[0x38..]);

        if ((Flags & (AttributeFlags.Compressed | AttributeFlags.Sparse)) != 0 && _dataRunsOffset > 0x40)
        {
            if (length < 0x48)
            {
                throw new IOException("Incomplete compressed size in nonresident header");
            }
            _compressedSize = EndianUtilities.ToUInt64LittleEndian(buffer[0x40..]);
        }

        var headerLength = (Flags & (AttributeFlags.Compressed | AttributeFlags.Sparse)) != 0 && _dataRunsOffset > 0x40
            ? 0x48 : 0x40;
        if (_dataRunsOffset < headerLength || _dataRunsOffset >= length)
        {
            throw new IOException("Corrupt attribute, mapping pairs outside of attribute");
        }

        // The pairs end with a zero header byte, which must lie inside this attribute too.
        var pairs = buffer;
        DataRuns = [];
        int pos = _dataRunsOffset;
        long vcn = StartVcn, lcn = 0;
        if (vcn < 0)
        {
            throw new IOException("Invalid lowest VCN");
        }
        while (true)
        {
            if (pos >= pairs.Length)
            {
                throw new IOException("Corrupt attribute, mapping pairs are not terminated");
            }

            if (pairs[pos] == 0)
            {
                break;
            }

            var run = new DataRun();
            pos += run.Read(pairs[pos..]);
            if (run.RunLength > long.MaxValue - vcn)
            {
                throw new IOException("Virtual run exceeds the addressable cluster range");
            }
            vcn += run.RunLength;
            if (!run.IsSparse)
            {
                if (run.RunOffset < -lcn || run.RunOffset > long.MaxValue - lcn)
                {
                    throw new IOException("Invalid relative physical cluster address");
                }
                lcn += run.RunOffset;
                if (run.RunLength > long.MaxValue - lcn)
                {
                    throw new IOException("Physical run exceeds the addressable cluster range");
                }
            }
            DataRuns.Add(run);
        }
        if (StartVcn == 0 && LastVcn == 0 && vcn != 1)
        {
            // Some single-extent attributes use zero for an unspecified highest VCN.
            HasImplicitHighestVcn = true;
            LastVcn = vcn - 1;
        }
        else if (LastVcn != vcn - 1)
        {
            throw new IOException("Mapping pairs do not cover the declared VCN interval");
        }
    }
}