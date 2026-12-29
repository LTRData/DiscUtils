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

using DiscUtils.Internal;
using DiscUtils.Ntfs.Internals;
using DiscUtils.Streams;
using DiscUtils.Streams.Compatibility;
using LTRData.Extensions.Buffers;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Buffer = DiscUtils.Streams.Buffer;

namespace DiscUtils.Ntfs;

internal class File
{
    private readonly List<NtfsAttribute> _attributes;
    protected INtfsContext _context;

    private readonly ObjectCache<string, Index> _indexCache;

    private readonly MasterFileTable _mft;
    private readonly List<FileRecord> _records;

    public File(INtfsContext context, FileRecord baseRecord)
    {
        _context = context;
        State = context.State;
        HeldClusters = new HeldClusters(State);
        _mft = _context.Mft;
        _records = [baseRecord];
        _indexCache = new ObjectCache<string, Index>();
        _attributes = [];

        LoadAttributes();
    }

    /// <summary>
    /// Gets an enumeration of all the attributes.
    /// </summary>
    internal IEnumerable<NtfsAttribute> AllAttributes => _attributes;

    public IEnumerable<NtfsStream> AllStreams
    {
        get
        {
            foreach (var attr in _attributes)
            {
                yield return new NtfsStream(this, attr);
            }
        }
    }

    public string BestName
    {
        get
        {
            var attrs = GetAttributes(AttributeType.FileName).GetEnumerator();

            string bestName = null;

            if (attrs.MoveNext())
            {
                bestName = attrs.Current.ToString();

                while (attrs.MoveNext())
                {
                    var name = attrs.Current.ToString();

                    if (Utilities.Is8Dot3(bestName, ignoreCase: false))
                    {
                        bestName = name;
                    }
                }
            }

            return bestName;
        }
    }

    public FileNameAttribute BestNameAttribute
    {
        get
        {
            FileNameAttribute bestName = null;

            foreach (var attr in _records[0].Attributes
                .Where(attr => attr.AttributeType == AttributeType.FileName)
                .Select(attr => (FileNameAttribute)GenericAttribute.FromAttributeRecord(_context, attr)))
            {
                if (bestName is null || bestName.FileNameNamespace == NtfsNamespace.Dos)
                {
                    bestName = attr;
                }
            }

            return bestName;
        }
    }

    internal INtfsContext Context => _context;

    internal NtfsMountState State { get; }

    public DirectoryEntry? DirectoryEntry
    {
        get
        {
            if (_context.GetDirectoryByRef == null)
            {
                return null;
            }

            var stream = GetStream(AttributeType.FileName, null);
            if (stream == null)
            {
                return null;
            }

            var record = stream.Value.GetContent<FileNameRecord>();

            // Root dir is stored without root directory flag set in FileNameRecord, simulate it.
            if (_records[0].MasterFileTableIndex == MasterFileTable.RootDirIndex)
            {
                record.Flags |= NtfsFileAttributes.Directory;
            }

            var parentDir = _context.GetDirectoryByRef(record.ParentDirectory);

            if (parentDir is null)
            {
                return null;
            }

            return new DirectoryEntry(parentDir, MftReference, record);
        }
    }

    public ushort HardLinkCount
    {
        get => _records[0].HardLinkCount;
        set
        {
            State.ThrowIfFaulted();
            _records[0].HardLinkCount = value;
        }
    }

    public bool HasWin32OrDosName
    {
        get
        {
            foreach (StructuredNtfsAttribute<FileNameRecord> attr in GetAttributes(AttributeType.FileName))
            {
                var fnr = attr.Content;
                if (fnr.FileNameNamespace != FileNameNamespace.Posix)
                {
                    return true;
                }
            }

            return false;
        }
    }

    public uint IndexInMft => _records[0].MasterFileTableIndex;

    public bool IsDirectory => (_records[0].Flags & FileRecordFlags.IsDirectory) != 0;

    public uint MaxMftRecordSize => _records[0].AllocatedSize;

    public bool MftRecordIsDirty { get; private set; }

    public FileRecordReference MftReference => _records[0].Reference;

    public IEnumerable<string> Names
    {
        get
        {
            if (IndexInMft == MasterFileTable.RootDirIndex)
            {
                yield return string.Empty;
            }
            else
            {
                foreach (StructuredNtfsAttribute<FileNameRecord> attr in GetAttributes(AttributeType.FileName))
                {
                    if (_context.Options.HideDosFileNames &&
                        attr.Content.FileNameNamespace == FileNameNamespace.Dos)
                    {
                        continue;
                    }

                    var name = attr.Content.FileName;

                    var parentDir = _context.GetDirectoryByRef(attr.Content.ParentDirectory);

                    if (parentDir != null)
                    {
                        foreach (var dirName in parentDir.Names)
                        {
                            yield return Utilities.CombinePaths(dirName, name);
                        }
                    }
                }
            }
        }
    }

    public StandardInformation StandardInformation
        => GetStream(AttributeType.StandardInformation, null)?.GetContent<StandardInformation>();

    public static File CreateNew(INtfsContext context, NtfsFileAttributes dirFlags)
    {
        return CreateNew(context, FileRecordFlags.None, dirFlags);
    }

    public static File CreateNew(INtfsContext context, FileRecordFlags flags, NtfsFileAttributes dirFlags)
    {
        var newFile = context.AllocateFile(flags);

        var fileFlags =
            NtfsFileAttributes.Archive
            | FileRecord.ConvertFlags(flags)
            | (dirFlags & NtfsFileAttributes.Compressed);

        var dataAttrFlags = AttributeFlags.None;
        if ((dirFlags & NtfsFileAttributes.Compressed) != 0)
        {
            dataAttrFlags |= AttributeFlags.Compressed;
        }

        StandardInformation.InitializeNewFile(newFile, fileFlags);

        if (context.ObjectIds != null)
        {
            var newId = CreateNewGuid(context);
            var stream = newFile.CreateStream(AttributeType.ObjectId, null);
            var objId = new ObjectId
            {
                Id = newId
            };
            stream.SetContent(objId);
            context.ObjectIds.Add(newId, newFile.MftReference, newId, Guid.Empty, Guid.Empty);
        }

        newFile.CreateAttribute(AttributeType.Data, dataAttrFlags);

        newFile.UpdateRecordInMft();

        return newFile;
    }

    public int MftRecordFreeSpace(AttributeType attrType, string attrName)
    {
        foreach (var record in _records)
        {
            if (record.GetAttribute(attrType, attrName) != null)
            {
                return _mft.RecordSize - record.Size;
            }
        }

        throw new IOException("Attempt to determine free space for non-existent attribute");
    }

    public void Modified()
    {
        var now = DateTime.UtcNow;

        var siStream = GetStream(AttributeType.StandardInformation, null).Value;
        var si = siStream.GetContent<StandardInformation>();
        si.LastAccessTime = now;
        si.ModificationTime = now;
        siStream.SetContent(si);

        MarkMftRecordDirty();
    }

    public void Accessed()
    {
        var now = DateTime.UtcNow;

        var siStream = GetStream(AttributeType.StandardInformation, null).Value;
        var si = siStream.GetContent<StandardInformation>();
        si.LastAccessTime = now;
        siStream.SetContent(si);

        MarkMftRecordDirty();
    }

    public void MarkMftRecordDirty()
    {
        _context.State.ThrowIfFaulted();
        MftRecordIsDirty = true;
    }

    /// <summary>
    /// Gets the clusters this file no longer maps but whose volume bitmap bits are still set.
    /// </summary>
    /// <remarks>
    /// A file record on disk can map a cluster after the attribute has let go of it. Clearing its bit then would let
    /// another file take storage that record still describes. The bits are cleared once this file's records have
    /// been written. Until then only this file may allocate the clusters again.
    /// </remarks>
    internal HeldClusters HeldClusters { get; }

    private bool _physicalOwnershipChecked;

    // Check the file's loaded physical ownership once, before the first detach. A second live
    // attribute must not still own a cluster taken back from the held list after that detach.
    internal void CheckPhysicalOwnership()
    {
        if (_physicalOwnershipChecked)
        {
            return;
        }
        var owned = new HeldClusters(State);
        var limit = _context.ClusterBitmap.TotalClusters;
        foreach (var attribute in _attributes)
        {
            if (!attribute.IsNonResident)
            {
                continue;
            }
            foreach (var range in attribute.GetClusters())
            {
                if (range.Offset < 0 || range.Count <= 0 || range.Offset > limit - range.Count)
                {
                    var error = new IOException("File maps clusters outside the volume");
                    State.SetFault("file cluster ownership", error);
                    throw error;
                }
                owned.Add(range.Offset, range.Count);
            }
        }
        owned.Validate();
        _physicalOwnershipChecked = true;
    }

    // Verifies that the volume bitmap has the clusters allocated, then keeps them for this file.
    internal void HoldClusters(long start, long count)
    {
        for (long offset = 0; offset < count;)
        {
            using var edit = _context.ClusterBitmap.PrepareRelease(start + offset, (int)Math.Min(int.MaxValue, count - offset));
            HeldClusters.Add(start + offset, edit.Count);
            offset += edit.Count;
        }

        MftRecordIsDirty = true;
    }

    // A cancelled reservation gives back what it took. The next publication frees it.
    internal void ReturnHeldClusters(Range<long, long> range)
    {
        HeldClusters.Add(range.Offset, range.Count);
        MftRecordIsDirty = true;
    }

    // Call only when no record of this file on disk maps the held clusters any more.
    private void ReleaseHeldClusters()
    {
        if (HeldClusters.IsEmpty)
        {
            return;
        }

        try
        {
            _context.ClusterBitmap.ReleaseHeld(HeldClusters);
        }
        catch when (!_context.State.IsFaulted)
        {
            // Nothing was submitted for the remainder. The next publication tries again.
            MftRecordIsDirty = true;
            throw;
        }
    }

#if DEBUG
    private int maxRecordSizeSeen;
#endif

    public void UpdateRecordInMft()
    {
        _context.State.ThrowIfFaulted();
        if (MftRecordIsDirty)
        {
            if (NtfsTransaction.CurrentFor(_context) is { } transaction)
            {
                var stream = GetStream(AttributeType.StandardInformation, null).Value;
                var si = stream.GetContent<StandardInformation>();
                si.MftChangedTime = transaction.Timestamp;
                stream.SetContent(si);
            }

            var fixesApplied = true;

            while (fixesApplied)
            {
                fixesApplied = false;

                foreach (var record in _records)
                {
                    while (record.Size > _mft.RecordSize)
                    {
#if DEBUG
                        var recordSize = record.Size;

                        if (recordSize > maxRecordSizeSeen)
                        {
                            maxRecordSizeSeen = recordSize;

                            Trace.WriteLine($"Largest MFT record so far: {recordSize} bytes ({record.MasterFileTableIndex})");
                        }
#endif

                        var fixedAttribute = false;

                        if (!record.IsMftRecord)
                        {
                            foreach (var attr in record.Attributes)
                            {
                                if (!attr.IsNonResident &&
                                    !_context.AttributeDefinitions.MustBeResident(attr.AttributeType))
                                {
                                    MakeAttributeNonResident(new AttributeReference(record.Reference, attr.AttributeId), (int)attr.DataLength);

                                    fixedAttribute = true;

                                    break;
                                }
                            }
                        }

                        if (!fixedAttribute)
                        {
                            foreach (var attr in record.Attributes)
                            {
                                if (attr.AttributeType == AttributeType.IndexRoot
                                    && ShrinkIndexRoot(attr.Name))
                                {
                                    fixedAttribute = true;

                                    break;
                                }
                            }
                        }

                        if (!fixedAttribute)
                        {
                            if (record.Attributes.Count == 1)
                            {
                                fixedAttribute = SplitAttribute(record);
                            }
                            else
                            {
                                if (_records.Count == 1)
                                {
                                    CreateAttributeList();
                                }

                                fixedAttribute = ExpelAttribute(record);
                            }
                        }

                        if (!fixedAttribute)
                        {
                            throw CreateMftRecordOverflowException(record);
                        }

                        fixesApplied = true;
                    }

                    if (fixesApplied)
                    {
                        break;
                    }
                }
            }

            MftRecordIsDirty = false;

            try
            {
                foreach (var record in _records)
                {
                    _mft.WriteRecord(record);
                }
            }
            catch
            {
                // In-memory records remain complete. Preserve the whole set for a publication retry.
                MftRecordIsDirty = true;
                throw;
            }

            ReleaseHeldClusters();
        }
    }

    private IOException CreateMftRecordOverflowException(FileRecord record)
    {
        var attributes = string.Join(
            ", ",
            record.Attributes.Select(
                attr =>
                    $"{attr.AttributeType}" +
                    $" id={attr.AttributeId}" +
                    $" size={attr.Size}" +
                    $" resident={!attr.IsNonResident}" +
                    (attr is NonResidentAttributeRecord nonResident
                        ? $" runs={nonResident.DataRuns.Count}"
                        : string.Empty)));

        return new IOException(
            $"Unable to reduce MFT record " +
            $"{record.MasterFileTableIndex} to the configured size. " +
            $"Actual size: {record.Size}, " +
            $"maximum size: {_mft.RecordSize}. " +
            $"Attributes: {attributes}");
    }

    internal void ReleaseIndexes(NtfsResourceRelease release)
    {
        foreach (var index in _indexCache.LiveValues)
            release.Close(index);
        _indexCache.Clear();
    }

    public Index CreateIndex(string name, AttributeType attrType, AttributeCollationRule collRule)
    {
        Index.Create(attrType, collRule, this, name);
        return GetIndex(name);
    }

    public Index GetIndex(string name)
    {
        State.ThrowIfFaulted();
        var idx = _indexCache[name];

        if (idx == null)
        {
            idx = new Index(this, name, _context.BiosParameterBlock, _context.UpperCase);
            _indexCache[name] = idx;
        }

        return idx;
    }

    public void Delete()
    {
        _context.State.ThrowIfFaulted();
        if (_records[0].HardLinkCount != 0)
        {
            throw new InvalidOperationException($"Attempt to delete in-use file: {ToString()}");
        }

        State.CheckCanUnlink(MftReference, 0);
        _context.ForgetFile(this);

        var objIdStream = GetStream(AttributeType.ObjectId, null);
        if (objIdStream != null)
        {
            var objId = objIdStream.Value.GetContent<ObjectId>();
            Context.ObjectIds.Remove(objId.Id);
        }

        // Truncate attributes, allowing for truncation silently removing the AttributeList attribute
        // in some cases (large file with all attributes first extent in the first MFT record).  This
        // releases all allocated clusters in most cases.
        var truncateAttrs = new List<NtfsAttribute>(_attributes.Count);
        foreach (var attr in _attributes)
        {
            if (attr.Type != AttributeType.AttributeList)
            {
                truncateAttrs.Add(attr);
            }
        }

        foreach (var attr in truncateAttrs)
        {
            attr.GetDataBuffer().SetCapacity(0);
            attr.PrimaryRecord.Retired = true;
            attr.IsDeleted = true;
        }

        // If the attribute list record remains, free any possible clusters it owns.  We've now freed
        // all clusters.
        var attrList = GetAttribute(AttributeType.AttributeList, null);
        if (attrList != null)
        {
            attrList.GetDataBuffer().SetCapacity(0);
            attrList.PrimaryRecord.Retired = true;
            attrList.IsDeleted = true;
        }

        // Now go through the MFT records, freeing them up
        foreach (var mftRecord in _records)
        {
            _context.Mft.RemoveRecord(mftRecord.Reference);
        }

        // Only now does no record on disk map the clusters the truncation above let go of.
        _context.ClusterBitmap.ReleaseHeld(HeldClusters);

        _attributes.Clear();
        _records.Clear();
    }

    public bool StreamExists(AttributeType attrType, string name)
    {
        return _attributes
            .Any(attr => attr.Type == attrType && attr.Name == name);
    }

    public NtfsStream? GetStream(AttributeType attrType, string name)
    {
        foreach (var stream in GetStreams(attrType, name))
        {
            return stream;
        }

        return null;
    }

    public IEnumerable<NtfsStream> GetStreams(AttributeType attrType, string name)
    {
        foreach (var attr in _attributes)
        {
            if (attr.Type == attrType && attr.Name == name)
            {
                yield return new NtfsStream(this, attr);
            }
        }
    }

    public NtfsStream CreateStream(AttributeType attrType, string name)
    {
        return new NtfsStream(this, CreateAttribute(attrType, name, AttributeFlags.None));
    }

    public NtfsStream CreateStream(AttributeType attrType, string name, long firstCluster, ulong numClusters,
                                   uint bytesPerCluster)
    {
        return new NtfsStream(this,
            CreateAttribute(attrType, name, AttributeFlags.None, firstCluster, numClusters, bytesPerCluster));
    }

    public SparseStream OpenStream(AttributeType attrType, string name, FileAccess access)
    {
        var attr = GetAttribute(attrType, name);
        if (attr != null)
        {
            return new FileStream(this, attr, access);
        }

        return null;
    }

    public SparseStream OpenStream(ushort attributeid, AttributeType type, FileAccess access)
    {
        var attr = GetAttribute(attributeid, type);
        if (attr != null)
        {
            return new FileStream(this, attr, access);
        }

        return null;
    }

    public IEnumerable<Range<long, long>> GetClusters(ushort attributeid, AttributeType type)
    {
        var attr = GetAttribute(attributeid, type);

        foreach (var record in attr.Records)
        {
            foreach (var cluster in record.GetClusters())
            {
                yield return cluster;
            }
        }
    }

    public IEnumerable<CookedDataRuns> GetCookedDataRuns(ushort attributeid, AttributeType type)
    {
        var attr = GetAttribute(attributeid, type);

        foreach (var record in attr.Records)
        {
            yield return record.GetCookedDataRuns();
        }
    }

    public Buffer GetRawBuffer(ushort attributeid, AttributeType type)
    {
        var attr = GetAttribute(attributeid, type);

        return attr.RawBuffer;
    }

    public long? GetInitializedDataSize(ushort attributeid, AttributeType type)
    {
        var attr = GetAttribute(attributeid, type);

        return attr.Records.FirstOrDefault()?.InitializedDataLength;
    }

    public void RemoveStream(NtfsStream stream)
    {
        _context.State.ThrowIfFaulted();
        RemoveAttribute(stream.Attribute);
    }

    public FileNameRecord GetFileNameRecord(string name, bool freshened)
    {
        StructuredNtfsAttribute<FileNameRecord> attr = null;
        if (string.IsNullOrEmpty(name))
        {
            attr = GetAttributes(AttributeType.FileName)
                .OfType<StructuredNtfsAttribute<FileNameRecord>>()
                .FirstOrDefault();
        }
        else
        {
            var attrs = GetAttributes(AttributeType.FileName);
            foreach (StructuredNtfsAttribute<FileNameRecord> a in attrs)
            {
                if (_context.UpperCase.Compare(a.Content.FileName, name) == 0)
                {
                    attr = a;
                }
            }

            if (attr == null)
            {
                throw new FileNotFoundException("File name not found on file", name);
            }
        }

        var fnr = attr == null ? new FileNameRecord() : new FileNameRecord(attr.Content);

        if (freshened)
        {
            FreshenFileName(fnr, false);
        }

        return fnr;
    }

    public virtual void Dump(TextWriter writer, string indent)
    {
        writer.WriteLine($"{indent}FILE ({ToString()})");
        writer.WriteLine($"{indent}  File Number: {_records[0].MasterFileTableIndex}");

        _records[0].Dump(writer, $"{indent}  ");

        foreach (var attrRec in _records[0].Attributes)
        {
            NtfsAttribute.FromRecord(this, MftReference, attrRec).Dump(writer, $"{indent}  ");
        }
    }

    public override string ToString()
    {
        var bestName = BestName;
        if (bestName == null)
        {
            return "?????";
        }

        return bestName;
    }

    internal void RemoveAttributeExtents(NtfsAttribute attr)
    {
        attr.GetDataBuffer().SetCapacity(0);

        foreach (var extent in attr.Extents)
        {
            extent.Value.Retired = true;
            RemoveAttributeExtent(extent.Key);
        }
    }

    internal void RemoveAttributeExtent(AttributeReference extentRef)
    {
        var fileRec = GetFileRecord(extentRef.File);
        if (fileRec != null)
        {
            fileRec.RemoveAttribute(extentRef.AttributeId);

            // Remove empty non-primary MFT records
            if (fileRec.Attributes.Count == 0 && fileRec.BaseFile.Value != 0)
            {
                RemoveFileRecord(extentRef.File);
            }
        }
    }

    /// <summary>
    /// Gets an attribute by reference.
    /// </summary>
    /// <param name="attrRef">Reference to the attribute.</param>
    /// <returns>The attribute.</returns>
    internal NtfsAttribute GetAttribute(AttributeReference attrRef)
    {
        foreach (var attr in _attributes)
        {
            if (attr.Reference.Equals(attrRef))
            {
                return attr;
            }
        }

        return null;
    }

    /// <summary>
    ///  Gets the first (if more than one) instance of a named attribute.
    /// </summary>
    /// <param name="type">The attribute type.</param>
    /// <param name="name">The attribute's name.</param>
    /// <returns>The attribute of <c>null</c>.</returns>
    internal NtfsAttribute GetAttribute(AttributeType type, string name)
    {
        foreach (var attr in _attributes)
        {
            if (attr.PrimaryRecord.AttributeType == type && attr.Name == name)
            {
                return attr;
            }
        }

        return null;
    }

    /// <summary>
    ///  Gets an attribute instance by unique identifier.
    /// </summary>
    /// <param name="identifier">Attribute id.</param>
    /// <param name="type"></param>
    /// <returns>The attribute of <c>null</c>.</returns>
    internal NtfsAttribute GetAttribute(ushort identifier, AttributeType type)
    {
        foreach (var attr in _attributes)
        {
            if (attr.PrimaryRecord.AttributeId == identifier &&
                attr.PrimaryRecord.AttributeType == type)
            {
                return attr;
            }
        }

        return null;
    }

    /// <summary>
    ///  Gets all instances of an unnamed attribute.
    /// </summary>
    /// <param name="type">The attribute type.</param>
    /// <returns>The attributes.</returns>
    internal IEnumerable<NtfsAttribute> GetAttributes(AttributeType type)
    {
        foreach (var attr in _attributes)
        {
            if (attr.PrimaryRecord.AttributeType == type && string.IsNullOrEmpty(attr.Name))
            {
                yield return attr;
            }
        }
    }

    internal void MakeAttributeNonResident(AttributeReference attrRef, int maxData, CancellationToken token = default)
    {
        _context.State.ThrowIfFaulted();
        var attr = GetAttribute(attrRef);
        if (attr.IsNonResident)
        {
            throw new InvalidOperationException("Attribute is already non-resident");
        }

        ChangeResidency(attr, maxData, false, token);
    }

    internal void FreshenFileName(FileNameRecord fileName, bool updateMftRecord)
    {
        //
        // Freshen the record from the definitive info in the other attributes
        //
        var si = StandardInformation;
        var anonDataAttr = GetAttribute(AttributeType.Data, null);

        fileName.CreationTime = si.CreationTime;
        fileName.ModificationTime = si.ModificationTime;
        fileName.MftChangedTime = si.MftChangedTime;
        fileName.LastAccessTime = si.LastAccessTime;
        fileName.Flags = si.FileAttributes;

        if (MftRecordIsDirty && NtfsTransaction.CurrentFor(_context) is { } transaction)
        {
            fileName.MftChangedTime = transaction.Timestamp;
        }

        // Directories don't have directory flag set in StandardInformation, so set from MFT record
        if ((_records[0].Flags & FileRecordFlags.IsDirectory) != 0)
        {
            fileName.Flags |= NtfsFileAttributes.Directory;
        }

        if (anonDataAttr != null)
        {
            fileName.RealSize = (ulong)anonDataAttr.PrimaryRecord.DataLength;
            fileName.AllocatedSize = (ulong)anonDataAttr.PrimaryRecord.AllocatedLength;
        }

        if (updateMftRecord)
        {
            foreach (var stream in GetStreams(AttributeType.FileName, null))
            {
                var fnr = stream.GetContent<FileNameRecord>();
                if (fnr.Equals(fileName))
                {
                    fnr = new FileNameRecord(fileName);
                    fnr.Flags &= ~NtfsFileAttributes.ReparsePoint;
                    stream.SetContent(fnr);
                }
            }
        }
    }

    internal long GetAttributeOffset(AttributeReference attrRef)
    {
        var recordOffset = _mft.GetRecordOffset(attrRef.File);

        var frs = GetFileRecord(attrRef.File);
        return recordOffset + frs.GetAttributeOffset(attrRef.AttributeId);
    }

    private static Guid CreateNewGuid(INtfsContext context)
    {
        var rng = context.Options.RandomNumberGenerator;
        if (rng != null)
        {
            Span<byte> buffer = stackalloc byte[16];
            rng.NextBytes(buffer);
            return MemoryMarshal.Read<Guid>(buffer);
        }

        return Guid.NewGuid();
    }

    private void LoadAttributes()
    {
        var extraFileRecords = new Dictionary<long, FileRecord>();

        // A piece of $MFT that is left out cuts the table short, so for $MFT nothing listed may be missing.
        var isMft = _records[0].MasterFileTableIndex == MasterFileTable.MftIndex;

        var attrListRec = _records[0].GetAttribute(AttributeType.AttributeList);
        if (attrListRec != null)
        {
            NtfsAttribute lastAttr = null;

            var attrListAttr =
                (StructuredNtfsAttribute<AttributeList>)NtfsAttribute.FromRecord(this, MftReference, attrListRec);
            var attrList = attrListAttr.Content;
            _attributes.Add(attrListAttr);

            if (isMft && _mft.IsBootstrapping)
            {
                _mft.ResolveBootstrapExtents(_records[0], attrList);
            }
            IEnumerable<AttributeListRecord> entries = isMft
                ? attrList.OrderBy(r => r.Type).ThenBy(r => r.Name, StringComparer.Ordinal).ThenBy(r => r.StartVcn)
                : attrList;
            foreach (var record in entries)
            {
                var attrFileRecord = _records[0];
                if (record.BaseFileReference.MftIndex != _records[0].MasterFileTableIndex)
                {
                    if (!extraFileRecords.TryGetValue(record.BaseFileReference.MftIndex, out attrFileRecord))
                    {
                        attrFileRecord = _context.Mft.GetRecord(record.BaseFileReference);
                        if (attrFileRecord != null)
                        {
                            extraFileRecords[attrFileRecord.MasterFileTableIndex] = attrFileRecord;
                        }
                    }
                }

                if (attrFileRecord != null)
                {
                    var attrRec = isMft ? MasterFileTable.ValidateListedRecord(_records[0], attrFileRecord, record)
                        : attrFileRecord.GetAttribute(record.AttributeId);

                    if (attrRec != null)
                    {
                        if (record.StartVcn == 0)
                        {
                            lastAttr = NtfsAttribute.FromRecord(this, record.BaseFileReference, attrRec);
                            _attributes.Add(lastAttr);
                        }
                        else if (lastAttr != null && (!isMft || (lastAttr.Type == record.Type && lastAttr.Name == record.Name)))
                        {
                            lastAttr.AddExtent(record.BaseFileReference, attrRec);
                        }
                        else
                        {
                            throw new InvalidDataException("Attribute listed in AttributeList not found");
                        }

                    }
                    else if (isMft)
                    {
                        throw new IOException(
                            $"Corrupt $MFT: its attribute list names attribute {record.AttributeId} in record {record.BaseFileReference.MftIndex}, which has no such attribute");
                    }
                }
                else if (isMft)
                {
                    throw new IOException(
                        $"Corrupt $MFT: its attribute list names record {record.BaseFileReference.MftIndex}, which cannot be read");
                }
            }

            foreach (var extraFileRecord in extraFileRecords)
            {
                _records.Add(extraFileRecord.Value);
            }
        }
        else
        {
            foreach (var record in _records[0].Attributes)
            {
                _attributes.Add(NtfsAttribute.FromRecord(this, MftReference, record));
            }
        }

        foreach (var attribute in _attributes)
        {
            if (attribute.PrimaryRecord is NonResidentAttributeRecord { HasImplicitHighestVcn: true } primary)
            {
                primary.ValidateImplicitCoverage(_context.BiosParameterBlock.BytesPerCluster, attribute.Extents.Count);
            }
        }
    }

    private bool SplitAttribute(FileRecord record)
    {
        if (record.Attributes.Count != 1)
        {
            throw new InvalidOperationException(
                "Attempting to split attribute in MFT record containing multiple attributes");
        }

        return SplitAttribute(record, (NonResidentAttributeRecord)record.FirstAttribute, false);
    }

    private bool SplitAttribute(FileRecord record, NonResidentAttributeRecord targetAttr, bool atStart)
    {
        if (targetAttr.DataRuns.Count <= 1)
        {
            return false;
        }

        var splitIndex = 1;
        if (!atStart)
        {
            var runs = targetAttr.DataRuns;

            splitIndex = runs.Count - 1;
            var saved = runs[splitIndex].Size;
            while (splitIndex > 1 && record.Size - saved > record.AllocatedSize)
            {
                --splitIndex;
                saved += runs[splitIndex].Size;
            }
        }

        var reference = new AttributeReference(record.Reference, targetAttr.AttributeId);
        var owner = _attributes.FirstOrDefault(attr => attr.Extents.ContainsKey(reference))
            ?? throw new IOException($"Cannot locate the owner of attribute extent {reference}");

        try
        {
            var newAttr = targetAttr.Split(splitIndex);

            // Find a home for the new attribute record
            FileRecord newAttrHome = null;
            foreach (var targetRecord in _records)
            {
                if (!targetRecord.IsMftRecord && _mft.RecordSize - targetRecord.Size >= newAttr.Size)
                {
                    targetRecord.AddAttribute(newAttr);
                    newAttrHome = targetRecord;
                    break;
                }
            }

            if (newAttrHome == null)
            {
                newAttrHome = _mft.AllocateRecord(_records[0].Flags & ~FileRecordFlags.InUse, record.IsMftRecord);
                newAttrHome.BaseFile = record.BaseFile.IsNull ? record.Reference : record.BaseFile;
                _records.Add(newAttrHome);
                newAttrHome.AddAttribute(newAttr);
            }

            owner.AddExtent(newAttrHome.Reference, newAttr);
            UpdateAttributeList();

            return true;
        }
        catch (Exception error)
        {
            _context.State.SetFault($"splitting attribute {targetAttr.AttributeId} on MFT record {IndexInMft}", error);
            throw;
        }
    }

    private bool ExpelAttribute(FileRecord record)
    {
        var attrs = record.Attributes;

        if (record.MasterFileTableIndex == MasterFileTable.MftIndex)
        {
            // Special case for MFT - can't fully expel attributes, instead split most of the data runs off.
            var mftCandidate = attrs
                .OfType<NonResidentAttributeRecord>()
                .Where(attr => attr.DataRuns.Count > 1
                    && attr.AttributeType is AttributeType.Data or AttributeType.Bitmap)
                .MaxBy(attr => attr.Size);

            var result = mftCandidate is not null
                && SplitAttribute(record, mftCandidate, atStart: true);

            if (result)
            {
                _indexCache.Clear();
            }

            return result;
        }

        for (var i = attrs.Count - 1; i >= 0; --i)
        {
            var attr = attrs[i];
            if (attr.AttributeType > AttributeType.AttributeList)
            {
                foreach (var targetRecord in _records)
                {
                    if (_mft.RecordSize - targetRecord.Size >= attr.Size)
                    {
                        MoveAttribute(record, attr, targetRecord);

                        _indexCache.Clear();

                        return true;
                    }
                }

                var newFileRecord = _mft.AllocateRecord(FileRecordFlags.None, record.IsMftRecord);

                // The overflowing record may itself be an extension record.
                newFileRecord.BaseFile = record.BaseFile.IsNull ? record.Reference : record.BaseFile;
                
                _records.Add(newFileRecord);
                
                MoveAttribute(record, attr, newFileRecord);

                _indexCache.Clear();

                return true;
            }
        }

        return false;
    }

    private void MoveAttribute(FileRecord record, AttributeRecord attrRec, FileRecord targetRecord)
    {
        var oldRef = new AttributeReference(record.Reference, attrRec.AttributeId);

        try
        {
            record.RemoveAttribute(attrRec.AttributeId);
            targetRecord.AddAttribute(attrRec);

            var newRef = new AttributeReference(targetRecord.Reference, attrRec.AttributeId);

            foreach (var attr in _attributes)
            {
                attr.ReplaceExtent(oldRef, newRef, attrRec);
            }

            UpdateAttributeList();
        }
        catch (Exception error)
        {
            _context.State.SetFault($"moving attribute {oldRef} between MFT records", error);
            throw;
        }
    }

    private void CreateAttributeList()
    {
        var id = _records[0].CreateAttribute(AttributeType.AttributeList, null, false, AttributeFlags.None);

        var newAttr =
            (StructuredNtfsAttribute<AttributeList>)
            NtfsAttribute.FromRecord(this, MftReference, _records[0].GetAttribute(id));
        _attributes.Add(newAttr);
        UpdateAttributeList();
    }

    internal void UpdateAttributeList()
    {
        if (_records.Count > 1)
        {
            var attrList = new AttributeList();

            foreach (var attr in _attributes)
            {
                if (attr.Type != AttributeType.AttributeList)
                {
                    foreach (var extent in attr.Extents)
                    {
                        attrList.Add(AttributeListRecord.FromAttribute(extent.Value, extent.Key.File));
                    }
                }
            }

            var alAttr = (StructuredNtfsAttribute<AttributeList>)GetAttribute(AttributeType.AttributeList, null);

            if (alAttr is null)
            {
                CreateAttributeList();

                alAttr = (StructuredNtfsAttribute<AttributeList>)GetAttribute(AttributeType.AttributeList, null);
            }

            alAttr.Content = attrList;
            
            alAttr.Save();
        }
    }

    /// <summary>
    /// Creates a new unnamed attribute.
    /// </summary>
    /// <param name="type">The type of the new attribute.</param>
    /// <param name="flags">The flags of the new attribute.</param>
    /// <returns>The new attribute.</returns>
    private NtfsAttribute CreateAttribute(AttributeType type, AttributeFlags flags)
    {
        return CreateAttribute(type, null, flags);
    }

    /// <summary>
    /// Creates a new attribute.
    /// </summary>
    /// <param name="type">The type of the new attribute.</param>
    /// <param name="name">The name of the new attribute.</param>
    /// <param name="flags">The flags of the new attribute.</param>
    /// <returns>The new attribute.</returns>
    private NtfsAttribute CreateAttribute(AttributeType type, string name, AttributeFlags flags)
    {
        var indexed = _context.AttributeDefinitions.IsIndexed(type);
        State.ThrowIfFaulted();
        var id = _records[0].CreateAttribute(type, name, indexed, flags);

        var newAttrRecord = _records[0].GetAttribute(id);
        var newAttr = NtfsAttribute.FromRecord(this, MftReference, newAttrRecord);

        _attributes.Add(newAttr);
        UpdateAttributeList();

        MarkMftRecordDirty();

        return newAttr;
    }

    /// <summary>
    /// Creates a new attribute at a fixed cluster.
    /// </summary>
    /// <param name="type">The type of the new attribute.</param>
    /// <param name="name">The name of the new attribute.</param>
    /// <param name="flags">The flags of the new attribute.</param>
    /// <param name="firstCluster">The first cluster to assign to the attribute.</param>
    /// <param name="numClusters">The number of sequential clusters to assign to the attribute.</param>
    /// <param name="bytesPerCluster">The number of bytes in each cluster.</param>
    /// <returns>The new attribute.</returns>
    private NtfsAttribute CreateAttribute(AttributeType type, string name, AttributeFlags flags, long firstCluster,
                                          ulong numClusters, uint bytesPerCluster)
    {
        var indexed = _context.AttributeDefinitions.IsIndexed(type);
        var id = _records[0].CreateNonResidentAttribute(type, name, flags, firstCluster, numClusters,
            bytesPerCluster);

        var newAttrRecord = _records[0].GetAttribute(id);
        var newAttr = NtfsAttribute.FromRecord(this, MftReference, newAttrRecord);

        _attributes.Add(newAttr);
        UpdateAttributeList();
        MarkMftRecordDirty();
        return newAttr;
    }

    private void RemoveAttribute(NtfsAttribute attr)
    {
        if (attr != null)
        {
            if (attr.PrimaryRecord.AttributeType == AttributeType.IndexRoot)
            {
                _indexCache.Remove(attr.PrimaryRecord.Name);
            }

            RemoveAttributeExtents(attr);

            _attributes.Remove(attr);
            attr.IsDeleted = true;
            MarkMftRecordDirty();
            UpdateAttributeList();
        }
    }

    private bool ShrinkIndexRoot(string indexName)
    {
        var attr = GetAttribute(AttributeType.IndexRoot, indexName);

        // Nothing to win, can't make IndexRoot smaller than this
        // 8 = min size of entry that points to IndexAllocation...
        if (attr.Length <= IndexRoot.HeaderOffset + IndexHeader.Size + 8)
        {
            return false;
        }

        var idx = GetIndex(indexName);
        return idx.ShrinkRoot();
    }

    private void MakeAttributeResident(AttributeReference attrRef, int maxData)
    {
        var attr = GetAttribute(attrRef);
        if (!attr.IsNonResident)
        {
            throw new InvalidOperationException("Attribute is already resident");
        }

        ChangeResidency(attr, maxData, true);
    }

    private void ChangeResidency(NtfsAttribute attr, int maxData, bool resident, CancellationToken token = default)
    {
        var reference = attr.Reference;
        var home = GetFileRecord(reference.File);
        int slot = home.Attributes.IndexOf(attr.PrimaryRecord);
        if (slot < 0) throw new IOException("Missing primary attribute in its containing MFT record");

        var oldExtents = attr.Extents.ToArray();
        if (attr.IsNonResident)
        {
            CheckPhysicalOwnership();
        }
        var retired = attr.GetClusters().ToArray();
        var source = attr.GetDataBuffer();
        var data = source.ReadExactly(0, (int)Math.Min(maxData, source.Capacity));
        ClusterReservation receipt = null;
        bool installing = false;
        try
        {
            AttributeRecord replacement;
            if (resident)
            {
                var record = new ResidentAttributeRecord(attr.Type, attr.Name, attr.Id,
                    _context.AttributeDefinitions.IsIndexed(attr.Type), attr.Flags, State);
                record.DataBuffer.Write(0, data);
                // Demotion is optional. A later SetLength can still truncate the old mapping.
                if (home.Size - attr.PrimaryRecord.Size + record.Size > MaxMftRecordSize) return;
                replacement = record;
            }
            else
            {
                replacement = PrepareNonResident(attr, data, ref receipt, token);
            }

            // Same record, type, name, starting VCN and identifier preserve sort order
            // and existing locators. Only the logical attribute follows this replacement.
            token.ThrowIfCancellationRequested();
            installing = true;
            if (receipt != null) receipt.State = ClusterReservation.Ownership.Installing;
            home.Attributes[slot] = replacement;
            attr.SetExtent(home.Reference, replacement);
            foreach (var old in oldExtents)
            {
                old.Value.Retired = true;
                if (!old.Key.Equals(reference)) RemoveAttributeExtent(old.Key);
            }
            MarkMftRecordDirty();
            if (receipt != null) receipt.State = ClusterReservation.Ownership.Transferred;
            UpdateAttributeList();
            foreach (var run in retired)
            {
                HoldClusters(run.Offset, run.Count);
            }
        }
        catch (Exception error)
        {
            if (installing)
            {
                if (receipt?.State == ClusterReservation.Ownership.Installing)
                    receipt.State = ClusterReservation.Ownership.Indeterminate;
                State.SetFault($"changing residency of attribute {reference} on MFT record {IndexInMft}", error);
            }
            else if (receipt != null)
            {
                _context.ClusterBitmap.CancelReservation(receipt, error);
            }
            throw;
        }
    }

    private NonResidentAttributeRecord PrepareNonResident(NtfsAttribute attr, byte[] data, ref ClusterReservation receipt, CancellationToken token)
    {
        var record = new NonResidentAttributeRecord(attr.Type, attr.Name, attr.Id, attr.Flags, 0, []);
        if (data.Length == 0) return record;

        int cluster = _context.BiosParameterBlock.BytesPerCluster;
        int dataClusters = MathUtilities.Ceil(data.Length, cluster);
        bool compressed = (attr.Flags & AttributeFlags.Compressed) != 0;
        bool hasStoredSize = (attr.Flags & (AttributeFlags.Compressed | AttributeFlags.Sparse)) != 0;
        int coverage = hasStoredSize ? MathUtilities.RoundUp(dataClusters, record.CompressionUnitSize) : dataClusters;
        int group = compressed ? record.CompressionUnitSize : coverage;
        var lengths = new int[coverage / group];
        var payload = new byte[checked((compressed ? coverage : dataClusters) * cluster)];
        data.CopyTo(payload, 0);
        int physical = dataClusters;
        if (compressed)
        {
            physical = 0;
            var encoded = new byte[checked(group * cluster)];
            for (int i = 0; i < lengths.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var unit = payload.AsSpan(i * encoded.Length, encoded.Length);
                int stored = CompressedClusterStream.PrepareUnit(_context, unit, encoded);
                lengths[i] = stored;
                var source = stored == group ? unit : encoded.AsSpan(0, stored * cluster);
                source.CopyTo(payload.AsSpan(physical * cluster));
                physical += stored;
            }
        }
        else lengths[0] = dataClusters;

        if (physical != 0)
        {
            token.ThrowIfCancellationRequested();
            receipt = _context.ClusterBitmap.AllocateClusters(physical, -1, IndexInMft == MasterFileTable.MftIndex, 0, this);
        }
        long previous = 0;
        var cursor = new ClusterReservation.Cursor(receipt);
        foreach (int stored in lengths)
        {
            for (long left = stored; left > 0;)
            {
                var part = cursor.Take(left);
                record.DataRuns.Add(new DataRun(part.Offset - previous, part.Count, false));
                previous = part.Offset;
                left -= part.Count;
            }
            if (stored < group) record.DataRuns.Add(new DataRun(0, group - stored, true));
        }
        record.LastVcn = coverage - 1;
        record.AllocatedLength = (long)coverage * cluster;
        record.DataLength = record.InitializedDataLength = data.Length;
        if (hasStoredSize) record.CompressedDataSize = (long)physical * cluster;
        receipt?.Populate(_context, payload.AsSpan(0, physical * cluster), token);
        return record;
    }

    private FileRecord GetFileRecord(FileRecordReference fileReference)
    {
        foreach (var record in _records)
        {
            if (record.MasterFileTableIndex == fileReference.MftIndex)
            {
                return record;
            }
        }

        return null;
    }

    private void RemoveFileRecord(FileRecordReference fileReference)
    {
        for (var i = 0; i < _records.Count; ++i)
        {
            if (_records[i].MasterFileTableIndex == fileReference.MftIndex)
            {
                var record = _records[i];

                if (record.Attributes.Count > 0)
                {
                    throw new IOException("Attempting to remove non-empty MFT record");
                }

                _context.Mft.RemoveRecord(fileReference);
                _records.Remove(record);

                if (_records.Count == 1)
                {
                    var attrListAttr = GetAttribute(AttributeType.AttributeList, null);
                    if (attrListAttr != null)
                    {
                        RemoveAttribute(attrListAttr);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Wrapper for Resident/Non-Resident attribute streams, that remains valid
    /// despite the attribute oscillating between resident and not.
    /// </summary>
    internal sealed class FileStream : SparseStream, IFlushGuard
    {
        private readonly NtfsAttribute _attr;
        private readonly File _file;
        private readonly SparseStream _wrapped;
        private readonly FileAccess _access;
        private bool _disposed;
        private IDisposable _lease;

        internal static SparseStream OpenPublic(File file, NtfsAttribute attribute, FileAccess access, bool append = false)
        {
            var lease = file.State.Acquire(file.MftReference, attribute);
            FileStream stream = null;
            try
            {
                stream = new FileStream(file, attribute, access) { _lease = lease };
                if (append)
                {
                    stream.Position = stream.Length;
                }

                return stream;
            }
            catch (Exception failure)
            {
                try
                {
                    stream?.Dispose();
                }
                catch (Exception cleanup)
                {
                    throw new AggregateException(failure, cleanup);
                }
                finally
                {
                    lease.Dispose();
                }

                throw;
            }
        }

        public FileStream(File file, NtfsAttribute attr, FileAccess access)
        {
            file.State.ThrowIfFaulted();
            _file = file;
            _access = access;
            _attr = attr;

            // Reparse plugins
            if (file.StandardInformation is { } info
                && info.FileAttributes.HasFlag(NtfsFileAttributes.ReparsePoint)
                && file.GetStream(AttributeType.ReparsePoint, null) is { } reparseStream
                && reparseStream.GetContent<ReparsePointRecord>() is { } reparsePoint
                && NtfsFileSystem.ReparsePlugins.TryGetValue(reparsePoint.Tag, out var reparseHandler)
                && reparseHandler(file, info, attr, access, reparseStream, reparsePoint) is { } reparseResult)
            {
                _wrapped = reparseResult;
                return;
            }

            // Workaround to expose allocated data in VSC meta files that have InitializedDataLength = 0
            if (attr.PrimaryRecord.InitializedDataLength == 0
                && string.IsNullOrWhiteSpace(attr.PrimaryRecord.Name)
                && _file.StandardInformation.FileAttributes.HasFlag(NtfsFileAttributes.System)
                && _file.BestNameAttribute is { } nameAttr
                && nameAttr.AllocatedSize > 0
                && nameAttr.RealSize == 0)
            {
                attr.PrimaryRecord.InitializedDataLength = attr.PrimaryRecord.DataLength;
            }

            _wrapped = new BufferStream(attr.GetDataBuffer(), access);
            HasAttributeCursor = true;
        }

        // Only this construction path has BufferStream's field-backed cursor and
        // NtfsAttributeBuffer's in-memory capacity. Reparse handlers supply their own stream.
        internal bool HasAttributeCursor { get; }

        public override long? GetPositionInBaseStream(Stream baseStream, long virtualPosition)
        {
            CheckMount();
            if (ReferenceEquals(baseStream, this))
            {
                return virtualPosition;
            }

            if (_wrapped.GetPositionInBaseStream(baseStream, virtualPosition) is { } basePos)
            {
                return basePos;
            }

            return _attr.OffsetToAbsolutePos(virtualPosition);
        }

        private bool IsUsable => !_disposed && !_file.State.IsUnavailable && !_attr.IsDeleted;

        public override bool CanRead => IsUsable && (_access & FileAccess.Read) != 0 && _wrapped.CanRead;

        public override bool CanSeek => IsUsable && _wrapped.CanSeek;

        public override bool CanWrite => IsUsable && (_access & FileAccess.Write) != 0 && !_file.Context.ReadOnly && _wrapped.CanWrite;

        public override IEnumerable<StreamExtent> Extents => _file.State.GuardEnumeration(CheckedStream.Extents, CheckMount);

        public override long Length => CheckedStream.Length;

        public override long Position
        {
            get => CheckedStream.Position;

            set => CheckedStream.Position = value;
        }

        protected override void Dispose(bool disposing)
        {
            if (!disposing || _disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _wrapped.Dispose();
            }
            catch (IOException error) when (_file.State.IsFaultRejection(error))
            {
                // The selected handler tried to publish into a faulted mount.
            }
            finally
            {
                _lease?.Dispose();
                _lease = null;
                base.Dispose(disposing);
            }
        }

        public override void Flush()
        {
            CheckedStream.Flush();
        }

        void IFlushGuard.ValidateFlush() => CheckMount();

        public override int Read(byte[] buffer, int offset, int count)
        {
            AssertReadable();
            return _wrapped.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            AssertReadable();
            return _wrapped.Read(buffer);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            CheckMount();
            StreamUtilities.AssertBufferParameters(buffer, offset, count);
            AssertReadable();
            return cancellationToken.IsCancellationRequested
                ? Task.FromCanceled<int>(cancellationToken)
                : _wrapped.ReadAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            AssertReadable();
            return cancellationToken.IsCancellationRequested
                ? new(Task.FromCanceled<int>(cancellationToken))
                : _wrapped.ReadAsync(buffer, cancellationToken);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            return CheckedStream.Seek(offset, origin);
        }

        internal void TruncateOnOpen()
        {
            CheckMount();
            if (HasAttributeCursor)
            {
                // The open mode authorizes this initialization even for a read handle.
                ChangeAttributeResidencyByLength(0);
                _attr.GetDataBuffer().SetCapacity(0);
            }
            else
            {
                // A handler may expose independent data or write back to this attribute.
                var hadNonResidentData = _attr.IsNonResident && _attr.Length != 0;
                _wrapped.SetLength(0);
                if (hadNonResidentData && _attr.Length == 0)
                {
                    ChangeAttributeResidencyByLength(0);
                }
            }
        }

        public override void SetLength(long value)
        {
            AssertWritable();
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            ChangeAttributeResidencyByLength(value);
            _wrapped.SetLength(value);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            AssertWritable();
            StreamUtilities.AssertBufferParameters(buffer, offset, count);
            if (count == 0)
            {
                return;
            }

            PrepareWrite(count);

            _wrapped.Write(buffer, offset, count);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            AssertWritable();
            StreamUtilities.AssertBufferParameters(buffer, offset, count);
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled(cancellationToken);
            }
            if (count == 0)
            {
                return Task.CompletedTask;
            }

            PrepareWrite(count, cancellationToken);

            return _wrapped.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            AssertWritable();
            if (buffer.IsEmpty)
            {
                return;
            }

            PrepareWrite(buffer.Length);

            _wrapped.Write(buffer);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            AssertWritable();
            if (cancellationToken.IsCancellationRequested)
            {
                return new(Task.FromCanceled(cancellationToken));
            }
            if (buffer.IsEmpty)
            {
                return default;
            }

            PrepareWrite(buffer.Length, cancellationToken);

            return _wrapped.WriteAsync(buffer, cancellationToken);
        }

#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP
        public override void CopyTo(Stream destination, int bufferSize)
        {
            CheckMount();
            base.CopyTo(destination, bufferSize);
        }
#endif

        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            CheckMount();
            return base.CopyToAsync(destination, bufferSize, cancellationToken);
        }

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            CheckedStream.FlushAsync(cancellationToken);

        private void PrepareWrite(int count, CancellationToken token = default)
        {
            var end = checked(_wrapped.Position + count);
            if (end > Length)
            {
                ChangeAttributeResidencyByLength(end, token);
            }
        }

        public override void Clear(int count)
        {
            AssertWritable();
            if (count < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(count));
            }
            if (count == 0)
            {
                return;
            }

            PrepareWrite(count);

            _wrapped.Clear(count);
        }

        public override async ValueTask ClearAsync(int count, CancellationToken cancellationToken)
        {
            AssertWritable();
            if (count < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(count));
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (count == 0)
            {
                return;
            }

            PrepareWrite(count, cancellationToken);
            await _wrapped.ClearAsync(count, cancellationToken).ConfigureAwait(false);
        }

        private SparseStream CheckedStream
        {
            get
            {
                CheckMount();
                return _wrapped;
            }
        }

        private void CheckMount()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(FileStream));
            }

            _file.State.ThrowIfFaulted();
            if (_attr.IsDeleted)
            {
                throw new IOException("The open NTFS attribute has been removed.");
            }
        }

        private void AssertReadable()
        {
            CheckMount();
            if (!CanRead)
            {
                throw new IOException("Attempt to read from write-only stream");
            }
        }

        private void AssertWritable()
        {
            CheckMount();
            if (!CanWrite)
            {
                throw new IOException("Attempt to write to read-only stream");
            }
        }

        public override string ToString()
        {
            return $"{_file}.attr[{_attr.Id}]";
        }

        /// <summary>
        /// Change attribute residency if it gets too big (or small).
        /// </summary>
        /// <param name="value">The new (anticipated) length of the stream.</param>
        /// <param name="token">Cancellation before handing off a prepared replacement.</param>
        /// <remarks>Has hysteresis - the decision is based on the input and the current
        /// state, not the current state alone.</remarks>
        private void ChangeAttributeResidencyByLength(long value, CancellationToken token = default)
        {
            // This is a bit of a hack - but it's really important the bitmap file remains non-resident
            if (_file._records[0].MasterFileTableIndex == MasterFileTable.BitmapIndex)
            {
                return;
            }

            if (!_attr.IsNonResident && value >= _file.MaxMftRecordSize)
            {
                _file.MakeAttributeNonResident(_attr.Reference, (int)Math.Min(value, _wrapped.Length), token);
            }
            else if (_attr.IsNonResident && value <= _file.MaxMftRecordSize / 4)
            {
                // Use of 1/4 of record size here is just a heuristic - the important thing is not to end up with
                // zero-length non-resident attributes
                _file.MakeAttributeResident(_attr.Reference, (int)value);
            }
        }
    }
}