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
using DiscUtils.Streams;

namespace DiscUtils.Ntfs;

internal class FileRecord : FixupRecordBase
{
    private readonly NtfsMountState _state;
    private ushort _firstAttributeOffset;

    private bool _haveIndex;
    private uint _index; // Self-reference (on XP+)

    public FileRecord(int sectorSize, NtfsMountState state = null)
        : base("FILE", sectorSize) => _state = state;

    public FileRecord(int sectorSize, int recordLength, uint index, NtfsMountState state = null)
        : base("FILE", sectorSize, recordLength)
    {
        _state = state;
        ReInitialize(sectorSize, recordLength, index);
    }

    public uint AllocatedSize { get; private set; }

    public List<AttributeRecord> Attributes { get; private set; }

    public FileRecordReference BaseFile { get; set; }

    public AttributeRecord FirstAttribute => Attributes.Count > 0 ? Attributes[0] : null;

    public FileRecordFlags Flags { get; set; }

    public ushort HardLinkCount { get; set; }

    public bool IsMftRecord => MasterFileTableIndex == MasterFileTable.MftIndex ||
                   (BaseFile.MftIndex == MasterFileTable.MftIndex && BaseFile.SequenceNumber != 0);

    public uint LoadedIndex { get; set; }

    public ulong LogFileSequenceNumber { get; private set; }

    public uint MasterFileTableIndex => _haveIndex ? _index : LoadedIndex;

    /// <summary>
    /// Replaces the record number a free record's header stores with the number of the slot it was read from.
    /// </summary>
    internal void CorrectStoredIndex(uint index)
    {
        if (_haveIndex)
        {
            _index = index;
        }
    }

    public ushort NextAttributeId { get; private set; }

    public uint RealSize { get; private set; }

    public FileRecordReference Reference => new(MasterFileTableIndex, SequenceNumber);

    public ushort SequenceNumber { get; set; }

    public static NtfsFileAttributes ConvertFlags(FileRecordFlags source)
    {
        var result = NtfsFileAttributes.None;

        if ((source & FileRecordFlags.IsDirectory) != 0)
        {
            result |= NtfsFileAttributes.Directory;
        }

        if ((source & FileRecordFlags.HasViewIndex) != 0)
        {
            result |= NtfsFileAttributes.IndexView;
        }

        if ((source & FileRecordFlags.IsMetaFile) != 0)
        {
            result |= NtfsFileAttributes.Hidden | NtfsFileAttributes.System;
        }

        return result;
    }

    public void ReInitialize(int sectorSize, int recordLength, uint index)
    {
        Initialize("FILE", sectorSize, recordLength);
        SequenceNumber++;
        Flags = FileRecordFlags.None;
        AllocatedSize = (uint)recordLength;
        NextAttributeId = 0;
        _index = index;
        HardLinkCount = 0;
        BaseFile = new FileRecordReference(0);

        Attributes = [];
        _haveIndex = true;
    }

    /// <summary>
    /// Gets an attribute by it's id.
    /// </summary>
    /// <param name="id">The attribute's id.</param>
    /// <returns>The attribute, or <c>null</c>.</returns>
    public AttributeRecord GetAttribute(ushort id)
    {
        foreach (var attrRec in Attributes)
        {
            if (attrRec.AttributeId == id)
            {
                return attrRec;
            }
        }

        return null;
    }

    /// <summary>
    /// Gets an unnamed attribute.
    /// </summary>
    /// <param name="type">The attribute type.</param>
    /// <returns>The attribute, or <c>null</c>.</returns>
    public AttributeRecord GetAttribute(AttributeType type)
    {
        return GetAttribute(type, null);
    }

    /// <summary>
    /// Gets an named attribute.
    /// </summary>
    /// <param name="type">The attribute type.</param>
    /// <param name="name">The name of the attribute.</param>
    /// <returns>The attribute, or <c>null</c>.</returns>
    public AttributeRecord GetAttribute(AttributeType type, string name)
    {
        foreach (var attrRec in Attributes)
        {
            if (attrRec.AttributeType == type && attrRec.Name == name)
            {
                return attrRec;
            }
        }

        return null;
    }

    public override string ToString()
    {
        foreach (var attr in Attributes)
        {
            if (attr.AttributeType == AttributeType.FileName)
            {
                var fnAttr =
                    (StructuredNtfsAttribute<FileNameRecord>)
                    NtfsAttribute.FromRecord(null, new FileRecordReference(0), attr);
                return fnAttr.Content.FileName;
            }
        }

        return "No Name";
    }

    /// <summary>
    /// Creates a new attribute.
    /// </summary>
    /// <param name="type">The type of the new attribute.</param>
    /// <param name="name">The name of the new attribute.</param>
    /// <param name="indexed">Whether the attribute is marked as indexed.</param>
    /// <param name="flags">Flags for the new attribute.</param>
    /// <returns>The id of the new attribute.</returns>
    public ushort CreateAttribute(AttributeType type, string name, bool indexed, AttributeFlags flags)
    {
        var id = NextAttributeId++;
        Attributes.Add(
            new ResidentAttributeRecord(
                type,
                name,
                id,
                indexed,
                flags,
                _state));
        Attributes.Sort();
        return id;
    }

    /// <summary>
    /// Creates a new non-resident attribute.
    /// </summary>
    /// <param name="type">The type of the new attribute.</param>
    /// <param name="name">The name of the new attribute.</param>
    /// <param name="flags">Flags for the new attribute.</param>
    /// <returns>The id of the new attribute.</returns>
    public ushort CreateNonResidentAttribute(AttributeType type, string name, AttributeFlags flags)
    {
        var id = NextAttributeId++;
        Attributes.Add(
            new NonResidentAttributeRecord(
                type,
                name,
                id,
                flags,
                0,
                []));
        Attributes.Sort();
        return id;
    }

    /// <summary>
    /// Creates a new attribute.
    /// </summary>
    /// <param name="type">The type of the new attribute.</param>
    /// <param name="name">The name of the new attribute.</param>
    /// <param name="flags">Flags for the new attribute.</param>
    /// <param name="firstCluster">The first cluster to assign to the attribute.</param>
    /// <param name="numClusters">The number of sequential clusters to assign to the attribute.</param>
    /// <param name="bytesPerCluster">The number of bytes in each cluster.</param>
    /// <returns>The id of the new attribute.</returns>
    public ushort CreateNonResidentAttribute(AttributeType type, string name, AttributeFlags flags,
                                             long firstCluster, ulong numClusters, uint bytesPerCluster)
    {
        var id = NextAttributeId++;
        Attributes.Add(
            new NonResidentAttributeRecord(
                type,
                name,
                id,
                flags,
                firstCluster,
                numClusters,
                bytesPerCluster));
        Attributes.Sort();
        return id;
    }

    /// <summary>
    /// Adds an existing attribute.
    /// </summary>
    /// <param name="attrRec">The attribute to add.</param>
    /// <returns>The new Id of the attribute.</returns>
    /// <remarks>This method is used to move an attribute between different MFT records.</remarks>
    public ushort AddAttribute(AttributeRecord attrRec)
    {
        attrRec.AttributeId = NextAttributeId++;
        Attributes.Add(attrRec);
        Attributes.Sort();
        return attrRec.AttributeId;
    }

    /// <summary>
    /// Removes an attribute by it's id.
    /// </summary>
    /// <param name="id">The attribute's id.</param>
    public void RemoveAttribute(ushort id)
    {
        for (var i = 0; i < Attributes.Count; ++i)
        {
            if (Attributes[i].AttributeId == id)
            {
                Attributes.RemoveAt(i);
                break;
            }
        }
    }

    public void Reset()
    {
        Attributes.Clear();
        Flags = FileRecordFlags.None;
        HardLinkCount = 0;
        NextAttributeId = 0;
        RealSize = 0;
    }

    internal long GetAttributeOffset(ushort id)
    {
        int firstAttrPos = (ushort)MathUtilities.RoundUp((_haveIndex ? 0x30 : 0x2A) + UpdateSequenceSize, 8);

        var offset = firstAttrPos;
        foreach (var attr in Attributes)
        {
            if (attr.AttributeId == id)
            {
                return offset;
            }

            offset += attr.Size;
        }

        return -1;
    }

    internal void Dump(TextWriter writer, string indent)
    {
        writer.WriteLine($"{indent}FILE RECORD ({ToString()})");
        writer.WriteLine($"{indent}              Magic: {Magic}");
        writer.WriteLine($"{indent}  Update Seq Offset: {UpdateSequenceOffset}");
        writer.WriteLine($"{indent}   Update Seq Count: {UpdateSequenceCount}");
        writer.WriteLine($"{indent}  Update Seq Number: {UpdateSequenceNumber}");
        writer.WriteLine($"{indent}   Log File Seq Num: {LogFileSequenceNumber}");
        writer.WriteLine($"{indent}    Sequence Number: {SequenceNumber}");
        writer.WriteLine($"{indent}    Hard Link Count: {HardLinkCount}");
        writer.WriteLine($"{indent}              Flags: {Flags}");
        writer.WriteLine($"{indent}   Record Real Size: {RealSize}");
        writer.WriteLine($"{indent}  Record Alloc Size: {AllocatedSize}");
        writer.WriteLine($"{indent}          Base File: {BaseFile}");
        writer.WriteLine($"{indent}  Next Attribute Id: {NextAttributeId}");
        writer.WriteLine($"{indent}    Attribute Count: {Attributes.Count}");
        writer.WriteLine($"{indent}   Index (Self Ref): {_index}");
    }

    protected override void Read(ReadOnlySpan<byte> buffer)
    {
        LogFileSequenceNumber = EndianUtilities.ToUInt64LittleEndian(buffer[0x08..]);
        SequenceNumber = EndianUtilities.ToUInt16LittleEndian(buffer[0x10..]);
        HardLinkCount = EndianUtilities.ToUInt16LittleEndian(buffer[0x12..]);
        _firstAttributeOffset = EndianUtilities.ToUInt16LittleEndian(buffer[0x14..]);
        Flags = (FileRecordFlags)EndianUtilities.ToUInt16LittleEndian(buffer[0x16..]);
        RealSize = EndianUtilities.ToUInt32LittleEndian(buffer[0x18..]);
        AllocatedSize = EndianUtilities.ToUInt32LittleEndian(buffer[0x1C..]);
        BaseFile = new FileRecordReference(EndianUtilities.ToUInt64LittleEndian(buffer[0x20..]));
        NextAttributeId = EndianUtilities.ToUInt16LittleEndian(buffer[0x28..]);

        if (UpdateSequenceOffset >= 0x30)
        {
            _index = EndianUtilities.ToUInt32LittleEndian(buffer[0x2C..]);
            _haveIndex = true;
        }

        Attributes = [];
        try
        {
            ReadAttributes(buffer);
        }
        catch (IOException) when ((Flags & FileRecordFlags.InUse) == 0)
        {
            // A free record keeps whatever its last owner left. Its attributes are replaced before it is used.
            Attributes.Clear();
        }
    }

    private void ReadAttributes(ReadOnlySpan<byte> buffer)
    {
        if (RealSize > AllocatedSize || AllocatedSize > buffer.Length ||
            _firstAttributeOffset < UpdateSequenceOffset + UpdateSequenceSize ||
            (_firstAttributeOffset & 7) != 0 || _firstAttributeOffset > (long)RealSize - 4)
        {
            throw new IOException("Corrupt file record, invalid attribute boundaries");
        }
        buffer = buffer[..(int)RealSize];
        int focus = _firstAttributeOffset;
        while (true)
        {
            // Every attribute, and the end marker after the last one, lies inside the record.
            if (focus > buffer.Length - 4)
            {
                throw new IOException("Corrupt file record, attributes are not terminated");
            }

            AttributeRecord attr;
            int length;
            try
            {
                attr = AttributeRecord.FromBytes(buffer[focus..], out length, _state);
            }
            catch (ArgumentOutOfRangeException e)
            {
                throw new IOException("Corrupt file record, attribute outside of record", e);
            }

            if (attr == null)
            {
                break;
            }

            Attributes.Add(attr);
            focus += length;
        }
    }

    protected override ushort Write(Span<byte> buffer)
    {
        var headerEnd = (ushort)(_haveIndex ? 0x30 : 0x2A);

        _firstAttributeOffset = (ushort)MathUtilities.RoundUp(headerEnd + UpdateSequenceSize, 0x08);
        RealSize = (uint)CalcSize();

        EndianUtilities.WriteBytesLittleEndian(LogFileSequenceNumber, buffer[0x08..]);
        EndianUtilities.WriteBytesLittleEndian(SequenceNumber, buffer[0x10..]);
        EndianUtilities.WriteBytesLittleEndian(HardLinkCount, buffer[0x12..]);
        EndianUtilities.WriteBytesLittleEndian(_firstAttributeOffset, buffer[0x14..]);
        EndianUtilities.WriteBytesLittleEndian((ushort)Flags, buffer[0x16..]);
        EndianUtilities.WriteBytesLittleEndian(RealSize, buffer[0x18..]);
        EndianUtilities.WriteBytesLittleEndian(AllocatedSize, buffer[0x1C..]);
        EndianUtilities.WriteBytesLittleEndian(BaseFile.Value, buffer[0x20..]);
        EndianUtilities.WriteBytesLittleEndian(NextAttributeId, buffer[0x28..]);

        if (_haveIndex)
        {
            EndianUtilities.WriteBytesLittleEndian((ushort)0, buffer[0x2A..]); // Alignment field
            EndianUtilities.WriteBytesLittleEndian(_index, buffer[0x2C..]);
        }

        int pos = _firstAttributeOffset;
        foreach (var attr in Attributes)
        {
            pos += attr.Write(buffer[pos..]);
        }

        EndianUtilities.WriteBytesLittleEndian(uint.MaxValue, buffer[pos..]);

        return headerEnd;
    }

    protected override int CalcSize()
    {
        int firstAttrPos = (ushort)MathUtilities.RoundUp((_haveIndex ? 0x30 : 0x2A) + UpdateSequenceSize, 8);

        var size = firstAttrPos;
        foreach (var attr in Attributes)
        {
            size += attr.Size;
        }

        return MathUtilities.RoundUp(size + 4, 8); // 0xFFFFFFFF terminator on attributes
    }
}