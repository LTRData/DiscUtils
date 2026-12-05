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

using System.Collections.Generic;
using System.IO;

using DiscUtils.Streams;

namespace DiscUtils.Ntfs.Internals;
/// <summary>
/// An entry within the Master File Table.
/// </summary>
public sealed class MasterFileTableEntry
{
    private readonly INtfsContext _context;
    private readonly FileRecord _fileRecord;
    private readonly FileRecordReference _reference;

    private FileRecord Record
    {
        get
        {
            _context.State.ThrowIfFaulted();
            if (_fileRecord.Reference != _reference)
            {
                throw new IOException("The inspected FILE record has changed identity");
            }
            return _fileRecord;
        }
    }

    internal MasterFileTableEntry(INtfsContext context, FileRecord fileRecord)
    {
        _context = context;
        _fileRecord = fileRecord;
        _reference = fileRecord.Reference;
    }

    /// <summary>
    /// Gets the identity of the base entry for files split over multiple entries.
    /// </summary>
    /// <remarks>
    /// All entries that form part of the same file have the same value for
    /// this property.
    /// </remarks>
    public MasterFileTableReference BaseRecordReference => new(Record.BaseFile);

    /// <summary>
    /// Gets the flags indicating the nature of the entry.
    /// </summary>
    public MasterFileTableEntryFlags Flags => (MasterFileTableEntryFlags)Record.Flags;

    /// <summary>
    /// Gets the number of hard links referencing this file.
    /// </summary>
    public int HardLinkCount => Record.HardLinkCount;

    /// <summary>
    /// Gets the index of this entry in the Master File Table.
    /// </summary>
    public long Index => _fileRecord.LoadedIndex;

    /// <summary>
    /// Gets the change identifier that is updated each time the file is modified by Windows, relates to the NTFS log file.
    /// </summary>
    /// <remarks>
    /// The NTFS log file provides journalling, preventing meta-data corruption in the event of a system crash.
    /// </remarks>
    public long LogFileSequenceNumber => (long)Record.LogFileSequenceNumber;

    /// <summary>
    /// Gets the next attribute identity that will be allocated.
    /// </summary>
    public int NextAttributeId => Record.NextAttributeId;

    /// <summary>
    /// Gets the index of this entry in the Master File Table (as stored in the entry itself).
    /// </summary>
    /// <remarks>
    /// Note - older versions of Windows did not store this value, so it may be Zero.
    /// </remarks>
    public long SelfIndex => Record.MasterFileTableIndex;

    /// <summary>
    /// Gets the revision number of the entry.
    /// </summary>
    /// <remarks>
    /// Each time an entry is allocated or de-allocated, this number is incremented by one.
    /// </remarks>
    public int SequenceNumber => Record.SequenceNumber;

    /// <summary>
    /// Gets the attributes contained in this entry.
    /// </summary>
    public ICollection<GenericAttribute> Attributes =>
        Record.Attributes
            .ConvertAll(attr => GenericAttribute.FromAttributeRecord(_context, attr, IsDetached))
            .AsReadOnly();

    public bool HasAttributes() => Record.Attributes.Count > 0;

    public bool HasAttributes(AttributeType type) =>
        Record.Attributes.FindIndex(attr => attr.AttributeType == type) >= 0;

    public IEnumerable<GenericAttribute> EnumerateAttributes(params AttributeType[] types)
    {
        foreach (var attr in Record.Attributes)
        {
            if (System.Array.Exists(types, t => t == attr.AttributeType))
            {
                GenericAttribute attribute = null;

                try
                {
                    attribute = GenericAttribute.FromAttributeRecord(_context, attr, IsDetached);
                }
                catch when (!_context.State.IsFaulted)
                {
                }

                if (attribute != null)
                {
                    yield return attribute;
                    _context.State.ThrowIfFaulted();
                }
            }
        }
    }

    public IEnumerable<GenericAttribute> EnumerateAttributes(AttributeType type)
    {
        foreach (var attr in Record.Attributes)
        {
            if (type == attr.AttributeType)
            {
                GenericAttribute attribute = null;

                try
                {
                    attribute = GenericAttribute.FromAttributeRecord(_context, attr, IsDetached);
                }
                catch when (!_context.State.IsFaulted)
                {
                }

                if (attribute != null)
                {
                    yield return attribute;
                    _context.State.ThrowIfFaulted();
                }
            }
        }
    }

    /// <summary>
    /// Opens an attribute stream for the specified access. Extension and unused records permit read access only.
    /// </summary>
    /// <param name="attr">Attribute to open</param>
    /// <param name="access">The requested stream access.</param>
    /// <returns>The attribute stream, or null if the allocated file has no directory entry.</returns>
    public SparseStream Open(IAttributeLocator attr, FileAccess access)
    {
        if (IsDetached)
        {
            if (access != FileAccess.Read)
            {
                throw new IOException("Detached MFT record streams are read-only");
            }
            return new BufferStream(GetRawBuffer(attr), FileAccess.Read);
        }
        var directoryEntry = File.DirectoryEntry;

        if (directoryEntry is null)
        {
            return null;
        }

        return NtfsFileStream.Open(File, directoryEntry.Value, attr.AttributeType, attr.Identifier, access);
    }

    public IEnumerable<Range<long, long>> GetClusters(IAttributeLocator attr) =>
        _context.State.GuardEnumeration(File.GetClusters(attr.Identifier, attr.AttributeType));

    public IEnumerable<CookedDataRuns> GetCookedDataRuns(IAttributeLocator attr) =>
        _context.State.GuardEnumeration(File.GetCookedDataRuns(attr.Identifier, attr.AttributeType));

    public long? GetInitializedDataSize(IAttributeLocator attr) =>
        File.GetInitializedDataSize(attr.Identifier, attr.AttributeType);

    /// <summary>
    /// Gets the attribute buffer from the owning file, or a read-only record view for an extension or unused slot.
    /// </summary>
    /// <param name="attr">The attribute locator from this entry.</param>
    /// <returns>The selected attribute buffer.</returns>
    /// <remarks>After conversion or extent replacement, reacquire the locator and buffer from the current file.
    /// After deletion or slot reuse, acquire a new entry and verify its identity first.</remarks>
    public IBuffer GetRawBuffer(IAttributeLocator attr)
    {
        if (!IsDetached)
        {
            return File.GetRawBuffer(attr.Identifier, attr.AttributeType);
        }
        var record = Record.GetAttribute(attr.Identifier);
        if (record == null || record.AttributeType != attr.AttributeType)
        {
            throw new FileNotFoundException();
        }
        return record.GetInspectionBuffer(_context, detached: true);
    }

    private bool IsDetached => Record.BaseFile.Value != 0 || (Record.Flags & FileRecordFlags.InUse) == 0;

    internal File File
    {
        get
        {
            if (!IsDetached)
            {
                var current = _context.GetFileByRef(_reference);
                if (current == null || current.MftReference != _reference)
                {
                    throw new IOException("The inspected file is no longer available");
                }
                return current;
            }

            return field ??= new File(_context, _fileRecord);
        }
    }

    public AttributeFlags GetAttributeFlags(IAttributeLocator attr)
    {
        var attribute = File.GetAttribute(attr.Identifier, attr.AttributeType);
        if (attribute != null)
        {
            return attribute.Flags;
        }

        throw new FileNotFoundException();
    }
}