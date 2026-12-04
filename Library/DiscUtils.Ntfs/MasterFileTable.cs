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
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using DiscUtils.Internal;
using DiscUtils.Streams;
using DiscUtils.Streams.Compatibility;

namespace DiscUtils.Ntfs;

/// <summary>
/// Class representing the $MFT file on disk, including mirror.
/// </summary>
/// <remarks>This class only understands basic record structure, and is
/// ignorant of files that span multiple records.  This class should only
/// be used by the NtfsFileSystem and File classes.</remarks>
internal class MasterFileTable : IDiagnosticTraceable, IDisposable
{
    /// <summary>
    /// MFT index of the MFT file itself.
    /// </summary>
    public const long MftIndex = 0;

    /// <summary>
    /// MFT index of the MFT Mirror file.
    /// </summary>
    public const long MftMirrorIndex = 1;

    /// <summary>
    /// MFT Index of the Log file.
    /// </summary>
    public const long LogFileIndex = 2;

    /// <summary>
    /// MFT Index of the Volume file.
    /// </summary>
    public const long VolumeIndex = 3;

    /// <summary>
    /// MFT Index of the Attribute Definition file.
    /// </summary>
    public const long AttrDefIndex = 4;

    /// <summary>
    /// MFT Index of the Root Directory.
    /// </summary>
    public const long RootDirIndex = 5;

    /// <summary>
    /// MFT Index of the Bitmap file.
    /// </summary>
    public const long BitmapIndex = 6;

    /// <summary>
    /// MFT Index of the Boot sector(s).
    /// </summary>
    public const long BootIndex = 7;

    /// <summary>
    /// MFT Index of the Bad Bluster file.
    /// </summary>
    public const long BadClusIndex = 8;

    /// <summary>
    /// MFT Index of the Security Descriptor file.
    /// </summary>
    public const long SecureIndex = 9;

    /// <summary>
    /// MFT Index of the Uppercase mapping file.
    /// </summary>
    public const long UpCaseIndex = 10;

    /// <summary>
    /// MFT Index of the Optional Extensions directory.
    /// </summary>
    public const long ExtendIndex = 11;

    /// <summary>
    /// First MFT Index available for 'normal' files.
    /// </summary>
    private const uint FirstAvailableMftIndex = 24;

    private static readonly int FILE_MAGIC = EndianUtilities.ToInt32LittleEndian("FILE"u8);

    private Bitmap _bitmap;
    private int _bytesPerSector;
    private int _sectorsPerCluster;
    private long BytesPerCluster => (long)_bytesPerSector * _sectorsPerCluster;
    private readonly ObjectCache<long, FileRecord> _recordCache;
    private readonly NtfsOptions _options;
    private readonly NtfsMountState _state;

    private SparseStream _recordStream;

    private File _self;

    // Until $MFT is open as a file, the parts of it that its extents have described so far. An extent of $MFT
    // can sit in any record, so reading the later ones takes the mapping the earlier ones gave.
    private readonly Stream _rawStream;
    private readonly long _mftStart;
    private readonly long _volumeClusters;
    private NonResidentAttributeRecord _bootstrapPrimary;
    internal bool IsBootstrapping => _bootstrapPrimary != null && _self == null;
    private readonly List<(long Vcn, long Lcn, long Count)> _bootstrapRuns = [];

    public NtfsAttribute DataAttribute => field ??= _self.GetAttribute(AttributeType.Data, null);

    public MasterFileTable(INtfsContext context)
    {
        var bpb = context.BiosParameterBlock;

        _recordCache = new ObjectCache<long, FileRecord>();
        RecordSize = bpb.MftRecordSize;
        _bytesPerSector = bpb.BytesPerSector;
        _sectorsPerCluster = bpb.SectorsPerCluster;

        // Temporary record stream - until we've bootstrapped the MFT properly
        _mftStart = bpb.MftCluster;
        _volumeClusters = Math.Min(bpb.TotalSectors64 / _sectorsPerCluster, context.RawStream.Length / BytesPerCluster);
        _recordStream = new SubStream(context.RawStream, checked(_mftStart * BytesPerCluster), RecordSize);

        _options = context.Options;
        _state = context.State;
        _rawStream = context.RawStream;
    }

    /// <summary>
    /// Gets the MFT records directly from the MFT stream - bypassing the record cache.
    /// </summary>
    public IEnumerable<FileRecord> Records
    {
        get
        {
            using var mftStream = _self.OpenStream(AttributeType.Data, null, FileAccess.Read);
            uint index = 0;
            var recordData = ArrayPool<byte>.Shared.Rent(RecordSize);
            try
            {
                while (mftStream.Position < mftStream.Length)
                {
                    mftStream.ReadExactly(recordData, 0, RecordSize);

                    // Every slot has a number, also one that holds no FILE record.
                    var slot = index++;
                    if (EndianUtilities.ToInt32LittleEndian(recordData, 0) != FILE_MAGIC)
                    {
                        continue;
                    }

                    var record = new FileRecord(_bytesPerSector, _state);
                    record.FromBytes(recordData.AsSpan(0, RecordSize));
                    record.LoadedIndex = slot;

                    yield return record;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(recordData);
            }
        }
    }

    public int RecordSize { get; private set; }

    public void Dump(TextWriter writer, string indent)
    {
        writer.WriteLine($"{indent}MASTER FILE TABLE");
        writer.WriteLine($"{indent}  Record Length: {RecordSize}");

        foreach (var record in Records)
        {
            record.Dump(writer, $"{indent}  ");

            foreach (var attr in record.Attributes)
            {
                attr.Dump(writer, $"{indent}     ");
            }
        }
    }

    public void Dispose()
    {
        if (_state.IsFaulted)
        {
            var release = new NtfsResourceRelease(_state);
            release.Close(_recordStream);
            _recordStream = null;
            release.Close(_bitmap);
            _bitmap = null;
            release.ThrowIfFailed();
            return;
        }
        if (_recordStream != null)
        {
            _recordStream.Dispose();
            _recordStream = null;
        }

        if (_bitmap != null)
        {
            _bitmap.Dispose();
            _bitmap = null;
        }

        GC.SuppressFinalize(this);
    }

    public FileRecord GetBootstrapRecord()
    {
        _recordStream.Position = 0;
        var mftSelfRecord = new FileRecord(_bytesPerSector, _state);
        mftSelfRecord.FromStream(_recordStream, RecordSize);
        return StartBootstrap(mftSelfRecord);
    }

    internal FileRecord StartBootstrap(FileRecord root)
    {
        if (root.MasterFileTableIndex != 0 || root.BaseFile.Value != 0 || root.SequenceNumber == 0 ||
            (root.Flags & FileRecordFlags.InUse) == 0 ||
            root.Attributes.Count(attr => attr.AttributeType == AttributeType.Data && attr.Name == null && attr.StartVcn == 0) != 1 ||
            root.GetAttribute(AttributeType.Data, null) is not NonResidentAttributeRecord data ||
            data.StartVcn != 0 || data.DataLength < RecordSize || data.DataLength % RecordSize != 0 ||
            data.InitializedDataLength < RecordSize || data.InitializedDataLength % RecordSize != 0 ||
            data.InitializedDataLength > data.DataLength ||
            data.AllocatedLength < data.DataLength || data.AllocatedLength % BytesPerCluster != 0)
        {
            throw new IOException("Corrupt $MFT base FILE record or unnamed DATA lengths");
        }

        data.ValidateImplicitCoverage(BytesPerCluster, 1);
        _bootstrapPrimary = data;
        AddBootstrapExtent(data);
        if (_bootstrapRuns.Count == 0 || _bootstrapRuns[0].Lcn != _mftStart)
        {
            throw new IOException("The first $MFT run disagrees with the boot sector");
        }
        _recordCache[MftIndex] = root;
        return root;
    }

    private void AddBootstrapExtent(NonResidentAttributeRecord extent)
    {
        if (extent.Flags != AttributeFlags.None || extent.DataRuns.Count == 0 || extent.StartVcn < 0 ||
            extent.LastVcn >= _bootstrapPrimary.AllocatedLength / BytesPerCluster)
        {
            throw new IOException("Unsupported or invalid $MFT DATA extent");
        }

        var vcn = extent.StartVcn;
        long lcn = 0;
        foreach (var run in extent.DataRuns)
        {
            if (run.IsSparse || run.RunLength <= 0 || run.RunOffset < -lcn || run.RunOffset > long.MaxValue - lcn)
            {
                throw new IOException("Invalid physical $MFT run");
            }
            lcn += run.RunOffset;
            if (lcn > _volumeClusters - run.RunLength ||
                vcn > _bootstrapPrimary.AllocatedLength / BytesPerCluster - run.RunLength)
            {
                throw new IOException("$MFT run exceeds volume or allocation bounds");
            }

            _bootstrapRuns.Add((vcn, lcn, run.RunLength));
            vcn += run.RunLength;
        }
        if (extent.LastVcn != vcn - 1)
        {
            throw new IOException("Incorrect $MFT extent coverage");
        }

        long virtualEnd = 0, physicalEnd = 0;
        foreach (var run in _bootstrapRuns.OrderBy(run => run.Lcn))
        {
            if (run.Lcn < physicalEnd)
            {
                throw new IOException("Overlapping physical $MFT runs");
            }
            physicalEnd = run.Lcn + run.Count;
        }
        _bootstrapRuns.Sort(static (a, b) => a.Vcn.CompareTo(b.Vcn));
        foreach (var run in _bootstrapRuns)
        {
            if (run.Vcn < virtualEnd)
            {
                throw new IOException("Overlapping virtual $MFT runs");
            }
            virtualEnd = run.Vcn + run.Count;
        }
    }

    internal static AttributeRecord ValidateListedRecord(FileRecord root, FileRecord carrier, AttributeListRecord entry)
    {
        var attr = carrier?.GetAttribute(entry.AttributeId);
        if (carrier == null || carrier.Reference != entry.BaseFileReference ||
            (carrier.Flags & FileRecordFlags.InUse) == 0 ||
            (carrier != root && carrier.BaseFile != root.Reference) ||
            attr == null || attr.AttributeType != entry.Type || attr.Name != entry.Name ||
            (ulong)attr.StartVcn != entry.StartVcn)
        {
            throw new IOException($"Corrupt $MFT: its attribute list names record {entry.BaseFileReference.MftIndex} that is not a record of $MFT with the listed identity");
        }
        return attr;
    }

    internal void ResolveBootstrapExtents(FileRecord root, AttributeList list)
    {
        var pending = list.Where(entry => entry.Type == AttributeType.Data && entry.Name == null).ToList();
        if (pending.Count(entry => entry.StartVcn == 0) != 1 ||
            root.Attributes.Any(attr => attr.AttributeType == AttributeType.Data && attr.Name == null &&
                !pending.Any(entry => entry.BaseFileReference == root.Reference && entry.AttributeId == attr.AttributeId)))
        {
            throw new IOException("Missing or repeated primary $MFT DATA extent");
        }

        while (pending.Count != 0)
        {
            var count = pending.Count;
            for (var i = pending.Count - 1; i >= 0; --i)
            {
                var entry = pending[i];
                var slot = entry.BaseFileReference.MftIndex;
                var carrier = slot == 0 ? root : GetRecord(slot, false);
                if (carrier == null)
                {
                    continue;
                }
                if (ValidateListedRecord(root, carrier, entry) is not NonResidentAttributeRecord extent)
                {
                    throw new IOException("Resident $MFT DATA extent");
                }
                if (entry.StartVcn == 0)
                {
                    if (extent != _bootstrapPrimary)
                    {
                        throw new IOException("Conflicting primary $MFT DATA extent");
                    }
                }
                else
                {
                    AddBootstrapExtent(extent);
                }
                pending.RemoveAt(i);
            }
            if (count == pending.Count)
            {
                throw new IOException($"Corrupt $MFT: record {pending[0].BaseFileReference.MftIndex} cannot be read from its known extents");
            }
        }
    }

    private FileRecord ReadBootstrapRecord(long index, bool ignoreMagic)
    {
        if (index < 0 || index >= _bootstrapPrimary.InitializedDataLength / RecordSize || index > uint.MaxValue)
        {
            return null;
        }
        var buffer = new byte[RecordSize];
        var start = index * RecordSize;
        var done = 0;
        while (done < RecordSize)
        {
            var vcn = (start + done) / BytesPerCluster;
            var inCluster = (start + done) % BytesPerCluster;

            (long Vcn, long Lcn, long Count)? found = null;
            foreach (var run in _bootstrapRuns)
            {
                if (vcn >= run.Vcn && vcn - run.Vcn < run.Count)
                {
                    found = run;
                    break;
                }
            }

            if (found is not { } mapped)
            {
                // Not described by any extent read so far.
                return null;
            }

            var available = ((mapped.Count - (vcn - mapped.Vcn)) * BytesPerCluster) - inCluster;
            var count = (int)Math.Min(RecordSize - done, available);
            _rawStream.Position = ((mapped.Lcn + (vcn - mapped.Vcn)) * BytesPerCluster) + inCluster;
            _rawStream.ReadExactly(buffer, done, count);
            done += count;
        }

        var record = new FileRecord(_bytesPerSector, _state);
        record.FromBytes(buffer, ignoreMagic);
        return record;
    }

    public void Initialize(File file)
    {
        if (_bootstrapPrimary == null || file.AllAttributes.Count(attribute => attribute.Type == AttributeType.Data && attribute.Name == null) != 1 ||
            _bootstrapRuns.Sum(run => run.Count) != _bootstrapPrimary.AllocatedLength / BytesPerCluster)
        {
            throw new IOException("Incomplete $MFT DATA allocation coverage");
        }
        _self = file;
        _bootstrapPrimary = null;
        _recordStream?.Dispose();

        var bitmapStream = _self.GetStream(AttributeType.Bitmap, null).Value;
        _bitmap = new Bitmap(bitmapStream.Open(FileAccess.ReadWrite), long.MaxValue, _state);

        var recordsStream = _self.GetStream(AttributeType.Data, null).Value;
        _recordStream = recordsStream.Open(FileAccess.ReadWrite);
        _bootstrapRuns.Clear();
    }

    public File InitializeNew(INtfsContext context, long firstBitmapCluster, ulong numBitmapClusters,
                              long firstRecordsCluster, ulong numRecordsClusters)
    {
        var bpb = context.BiosParameterBlock;

        var fileRec = new FileRecord(bpb.BytesPerSector, bpb.MftRecordSize, (uint)MftIndex, _state)
        {
            Flags = FileRecordFlags.InUse,
            SequenceNumber = 1
        };
        _recordCache[MftIndex] = fileRec;

        _self = new File(context, fileRec);

        StandardInformation.InitializeNewFile(_self, NtfsFileAttributes.Hidden | NtfsFileAttributes.System);

        var recordsStream = _self.CreateStream(AttributeType.Data, null, firstRecordsCluster,
            numRecordsClusters, (uint)bpb.BytesPerCluster);
        _recordStream = recordsStream.Open(FileAccess.ReadWrite);
        Wipe(_recordStream);

        var bitmapStream = _self.CreateStream(AttributeType.Bitmap, null, firstBitmapCluster,
            numBitmapClusters, (uint)bpb.BytesPerCluster);

        var bitmap = bitmapStream.Open(FileAccess.ReadWrite);
        Wipe(bitmap);
        _bitmap = new Bitmap(bitmap, long.MaxValue, _state);
        _bitmap.SetTotalEntries(_recordStream.Length / bpb.MftRecordSize);

        RecordSize = context.BiosParameterBlock.MftRecordSize;
        _bytesPerSector = context.BiosParameterBlock.BytesPerSector;

        _bitmap.MarkPresentRange(0, 1);

        // Write the MFT's own record to itself
        _recordStream.Position = 0;
        fileRec.ToStream(_recordStream, RecordSize);
        _recordStream.Flush();

        return _self;
    }

    // The MFT bitmap grows in multiples of eight bytes, or 64 records.
    private const long MinimumMftGrowthRecords = 64;

    private const long MaximumMftGrowthBytes = 4 * Sizes.OneMiB;

    private long GetMftGrowthRecords()
    {
        var bitmap = _self.Context.ClusterBitmap;
        var currentRecords = _recordStream.Length / RecordSize;
        var volumeBytes = bitmap.TotalClusters * BytesPerCluster;
        // Rounding up to a whole bitmap batch can exceed the nominal volume-based limit by up to 63 records.
        var maximumGrowthBytes = Math.Min(MaximumMftGrowthBytes, volumeBytes / 128);
        var growthRecords = Math.Min(currentRecords / 8, maximumGrowthBytes / RecordSize);
        if (growthRecords <= MinimumMftGrowthRecords)
        {
            return MinimumMftGrowthRecords;
        }

        // Free space limits enlarged batches. The minimum request is still 64 records, even if fewer fit.
        var availableBytes = (bitmap.TotalClusters - bitmap.GetUsedClustersCount()) * BytesPerCluster;
        var availableRecords = MathUtilities.RoundDown(availableBytes / RecordSize, MinimumMftGrowthRecords);
        return Math.Max(MinimumMftGrowthRecords,
            Math.Min(MathUtilities.RoundUp(growthRecords, MinimumMftGrowthRecords), availableRecords));
    }

    public FileRecord AllocateRecord(FileRecordFlags flags, bool isMft)
    {
        _state.ThrowIfFaulted();
        long index;
        if (isMft)
        {
            // Have to take a lot of care extending the MFT itself, to ensure we never end up unable to
            // bootstrap the file system via the MFT itself - hence why special records are reserved
            // for MFT's own MFT record overflow.
            for (var i = 15; i > 11; --i)
            {
                var r = GetRecord(i, false);
                if (r.BaseFile.SequenceNumber == 0)
                {
                    r.Reset();
                    r.Flags |= FileRecordFlags.InUse;
                    WriteRecord(r);
                    return r;
                }
            }

            throw new IOException("MFT too fragmented - unable to allocate MFT overflow record");
        }

        index = _bitmap.AllocateFirstAvailable(FirstAvailableMftIndex);

        if ((index + 1) * RecordSize > _recordStream.Length)
        {
            long newEndIndex;
            try
            {
                var currentRecordCount = _recordStream.Length / RecordSize;
                var requiredRecordCount = Math.Max(index + 1, currentRecordCount + GetMftGrowthRecords());
                newEndIndex = MathUtilities.RoundUp(requiredRecordCount, MinimumMftGrowthRecords);
                // Every initialized FILE slot needs a bit, including free slots at the end of the batch.
                if (newEndIndex / 8 > _bitmap.Size)
                {
                    _bitmap.MarkAbsentRange(newEndIndex - 1, 1);
                }
                _recordStream.SetLength(newEndIndex * RecordSize);
            }
            catch (Exception error) when (!_state.IsFaulted)
            {
                // Only the bitmap reservation exists for this record. No FILE bytes have been written.
                try
                {
                    using var release = _bitmap.Prepare(index, 1, false);
                    _bitmap.Submit(release, error);
                }
                catch (Exception cleanup)
                {
                    var failure = new AggregateException("Unable to release the MFT record reservation", error, cleanup);
                    _state.SetFault($"releasing MFT record {index}", failure);
                    throw failure;
                }
                throw;
            }

            for (var i = index; i < newEndIndex; ++i)
            {
                var record = new FileRecord(_bytesPerSector, RecordSize, (uint)i, _state);
                WriteRecord(record);
            }
        }

        var newRecord = GetRecord(index, true);
        if ((newRecord.Flags & FileRecordFlags.InUse) != 0)
        {
            // The bitmap lags behind the records. The bit just set stays set, which is what the record says, so
            // the next allocation takes another record and this file is not overwritten.
            throw new IOException($"MFT record {index} is marked free in the MFT bitmap but is still in use");
        }

        newRecord.ReInitialize(_bytesPerSector, RecordSize, (uint)index);

        _recordCache[index] = newRecord;

        newRecord.Flags = FileRecordFlags.InUse | flags;

        WriteRecord(newRecord);
        _self.UpdateRecordInMft();

        return newRecord;
    }

    public FileRecord AllocateRecord(long index, FileRecordFlags flags)
    {
        _state.ThrowIfFaulted();
        _bitmap.MarkPresent(index);

        var newRecord = new FileRecord(_bytesPerSector, RecordSize, (uint)index, _state);
        _recordCache[index] = newRecord;
        newRecord.Flags = FileRecordFlags.InUse | flags;

        WriteRecord(newRecord);
        _self.UpdateRecordInMft();
        return newRecord;
    }

    public void RemoveRecord(FileRecordReference fileRef)
    {
        _state.ThrowIfFaulted();
        var record = GetRecord(fileRef.MftIndex, false);
        record.Reset();
        WriteRecord(record);

        _recordCache.Remove(fileRef.MftIndex);
        _bitmap.MarkAbsent(fileRef.MftIndex);
        _self.UpdateRecordInMft();
    }

    public FileRecord GetRecord(FileRecordReference fileReference)
    {
        var result = GetRecord(fileReference.MftIndex, false);

        if (result != null &&
            _options.UseSafeSequenceNumberChecks &&
            fileReference.SequenceNumber != 0 && result.SequenceNumber != 0 &&
            fileReference.SequenceNumber != result.SequenceNumber)
        {
            Trace.WriteLine($"Attempt to get an MFT record {result.MasterFileTableIndex}:{result.SequenceNumber} with an old reference {fileReference.SequenceNumber}");
            return null;
        }

        return result;
    }

    public FileRecord GetRecord(long index, bool ignoreMagic)
    {
        return GetRecord(index, ignoreMagic, false);
    }

    public FileRecord GetRecord(long index, bool ignoreMagic, bool ignoreBitmap)
    {
        _state.ThrowIfFaulted();
        if (!ignoreBitmap && index < FirstAvailableMftIndex
            && _bitmap is not null && !_bitmap.IsPresent(index))
        {
            Trace.WriteLine($"DiscUtils.Ntfs: Corrupt MFT bitmap, meta file {index} marked as not present.");

            _bitmap.Dispose();
            _bitmap = null;
        }

        if (ignoreBitmap || _bitmap == null || _bitmap.IsPresent(index))
        {
            var result = _recordCache[index];
            if (result != null)
            {
                return result;
            }

            if (IsBootstrapping)
            {
                result = ReadBootstrapRecord(index, ignoreMagic);
                if (result == null)
                {
                    return null;
                }
            }
            else if (index >= 0 && index < _recordStream.Length / RecordSize && index <= uint.MaxValue)
            {
                _recordStream.Position = index * RecordSize;
                result = new FileRecord(_bytesPerSector, _state);
                result.FromStream(_recordStream, RecordSize, ignoreMagic);
            }
            else
            {
                // No record exists past the end of $MFT.
                return null;
            }

            result.LoadedIndex = (uint)index;
            if (result.MasterFileTableIndex != (uint)index)
            {
                // The number in the header decides where the record is written back.
                if ((result.Flags & FileRecordFlags.InUse) != 0)
                {
                    throw new IOException(
                        $"Corrupt MFT record {index}: it identifies itself as record {result.MasterFileTableIndex}");
                }

                result.CorrectStoredIndex((uint)index);
            }

            _recordCache[index] = result;
            return result;
        }

        return null;
    }

    // Whole FILE records in max(4R, min(C, 16R)); divide first to avoid a byte-count overflow.
    internal static int GetMirrorRecordCount(long clusterSize, int recordSize) =>
        (int)Math.Max(4L, Math.Min(16L, clusterSize / recordSize));

    private long? GetMirrorWritePosition(FileRecord record)
    {
        var context = _self.Context;
        var index = record.MasterFileTableIndex;
        if (index >= GetMirrorRecordCount(BytesPerCluster, RecordSize) || context.GetFileByIndex == null)
        {
            // The formatter writes the bootstrap records before installing the file lookup callback.
            return null;
        }

        // Qualify the actual destination before serializing or changing the primary.
        if (_bitmap?.IsPresent(MftMirrorIndex) == false)
        {
            throw new IOException("$MFTMirr base FILE is unallocated.");
        }

        var mirror = index == MftMirrorIndex ? record : GetRecord(MftMirrorIndex, false, true);
        if (mirror == null ||
            mirror.MasterFileTableIndex != MftMirrorIndex || mirror.BaseFile.Value != 0 ||
            (mirror.Flags & (FileRecordFlags.InUse | FileRecordFlags.IsDirectory)) != FileRecordFlags.InUse)
        {
            throw new IOException("Missing or invalid $MFTMirr base FILE.");
        }

        if (mirror.GetAttribute(AttributeType.AttributeList) != null)
        {
            throw new IOException("Writing an $MFTMirr with an attribute list is unsupported.");
        }

        if (mirror.Attributes.Count(a => a.AttributeType == AttributeType.Data && a.Name == null) != 1 ||
            mirror.GetAttribute(AttributeType.Data) is not NonResidentAttributeRecord data ||
            data.StartVcn != 0 || data.Flags != AttributeFlags.None)
        {
            throw new IOException("Missing or unsupported $MFTMirr unnamed data attribute.");
        }

        var clusterSize = BytesPerCluster;
        var start = context.BiosParameterBlock.MftMirrorCluster;
        var allocation = context.ClusterBitmap ?? throw new IOException("Cannot verify $MFTMirr cluster allocation.");
        var volumeClusters = allocation.TotalClusters;
        if (data.InitializedDataLength < 0 || data.DataLength < data.InitializedDataLength ||
            data.AllocatedLength < data.DataLength || data.AllocatedLength % clusterSize != 0 ||
            start <= 0 || start >= volumeClusters)
        {
            throw new IOException("Invalid $MFTMirr lengths or boot-sector location.");
        }

        // On supported layouts the mirror occupies contiguous storage starting at the BPB LCN.
        // Validate the run list itself, including its VCN coverage. Stream length alone can hide a hole.
        long mapped = 0;
        var expectedOffset = start;
        foreach (var run in data.DataRuns)
        {
            if (run.RunOffset != expectedOffset)
            {
                throw new IOException(mapped == 0 ? "$MFTMirr does not start at its boot-sector location."
                    : "Writing a noncontiguous $MFTMirr is unsupported.");
            }

            if (run.IsSparse || run.RunLength <= 0 ||
                run.RunLength > volumeClusters - start - mapped)
            {
                throw new IOException("Invalid $MFTMirr allocation.");
            }

            mapped += run.RunLength;
            expectedOffset = run.RunLength; // Next LCN is relative to the beginning of this run.
        }

        if (mapped != data.AllocatedLength / clusterSize ||
            (data.LastVcn != mapped - 1 && !(mapped == 0 && data.LastVcn == 0)))
        {
            throw new IOException("$MFTMirr mapping disagrees with its declared allocation.");
        }

        if (DataAttribute?.PrimaryRecord is not NonResidentAttributeRecord primary ||
            primary.StartVcn != 0 || primary.DataRuns.Count == 0 || primary.DataRuns[0].IsSparse ||
            primary.DataRuns[0].RunOffset != context.BiosParameterBlock.MftCluster)
        {
            throw new IOException("$MFT data does not start at its boot-sector location.");
        }

        // Include the primary allocation bitmap and any nonresident attribute list as well as $MFT:$DATA.
        foreach (var range in _self.AllAttributes.SelectMany(attribute => attribute.GetClusters()))
        {
            if (range.Offset < 0 || range.Count <= 0 || range.Count > volumeClusters - range.Offset ||
                (range.Offset < start + mapped && start < range.Offset + range.Count))
            {
                throw new IOException("$MFT has invalid storage or overlaps $MFTMirr.");
            }
        }

        if (index >= data.InitializedDataLength / RecordSize)
        {
            return null;
        }

        long offset = (long)index * RecordSize;
        for (long cluster = offset / clusterSize; cluster <= (offset + RecordSize - 1) / clusterSize; cluster++)
        {
            if (!allocation.Bitmap.IsPresent(start + cluster))
            {
                throw new IOException("$MFTMirr destination cluster is marked free.");
            }
        }

        return start * clusterSize + offset;
    }

    public void WriteRecord(FileRecord record)
    {
        _state.ThrowIfFaulted();
        if (record.Size > RecordSize)
        {
            throw new IOException("Attempting to write over-sized MFT record");
        }

        // Serialize the record exactly once and write the identical bytes to both
        // $MFT and $MFTMirr. FixupRecordBase.ToBytes calls ProtectBuffer, which
        // increments the update sequence number on every serialization, so calling
        // ToStream twice would store different USNs (and different fixup bytes) in
        // each copy. NTFS implementations compare $MFTMirr to $MFT verbatim at mount
        // time, so ntfs-3g would fail with "$MFTMirr does not match $MFT" and chkdsk
        // would report corruption.
        var mirrorPosition = GetMirrorWritePosition(record);
        byte[] allocated = null;
        var buffer = RecordSize <= 1024
            ? stackalloc byte[RecordSize]
            : (allocated = ArrayPool<byte>.Shared.Rent(RecordSize)).AsSpan(0, RecordSize);
        try
        {
            buffer.Clear();
            record.ToBytes(buffer);

            _recordStream.Position = record.MasterFileTableIndex * RecordSize;
            _recordStream.Write(buffer);
            _recordStream.Flush();

            if (mirrorPosition.HasValue)
            {
                // A fixed physical write cannot initialize, extend or reallocate the mirror.
                var volume = _self.Context.RawStream;
                volume.Position = mirrorPosition.Value;
                volume.Write(buffer);
            }

            // We may have modified our own meta-data by extending the data stream, so
            // make sure our records are up-to-date.
            if (_self.MftRecordIsDirty)
            {
                var dirEntry = _self.DirectoryEntry;
                dirEntry?.UpdateFrom(_self);

                _self.UpdateRecordInMft();
            }
        }
        finally
        {
            if (allocated != null)
            {
                ArrayPool<byte>.Shared.Return(allocated);
            }
        }
    }

    public long GetRecordOffset(FileRecordReference fileReference)
    {
        return fileReference.MftIndex * RecordSize;
    }

    public ClusterMap GetClusterMap()
    {
        _state.ThrowIfFaulted();
        var totalClusters =
            (int)
            MathUtilities.Ceil(_self.Context.BiosParameterBlock.TotalSectors64,
                _self.Context.BiosParameterBlock.SectorsPerCluster);

        var clusterToRole = new ClusterRoles[totalClusters];
        var clusterToFile = new Dictionary<long, long>();
        var fileToPaths = new Dictionary<long, IList<string>>();

        for (var i = 0; i < totalClusters; ++i)
        {
            clusterToRole[i] = ClusterRoles.Free;
        }

        foreach (var fr in Records)
        {
            if (fr.BaseFile.Value != 0 || (fr.Flags & FileRecordFlags.InUse) == 0)
            {
                continue;
            }

            var f = new File(_self.Context, fr);

            foreach (var stream in f.AllStreams)
            {
                long fileId;

                if (stream.AttributeType == AttributeType.Data && string.IsNullOrEmpty(stream.Name))
                {
                    fileId = f.IndexInMft;
                    fileToPaths[fileId] = f.Names.ToArray();
                }
                else
                {
                    fileId = f.IndexInMft | ((long)stream.Attribute.Id << 32);
                    fileToPaths[fileId] = f.Names.Select(n => $"{n}:{stream.Name}:{_self.Context.AttributeDefinitions.ToString(stream.AttributeType)}").ToArray();
                }

                var roles = ClusterRoles.None;
                if (f.IndexInMft < FirstAvailableMftIndex)
                {
                    roles |= ClusterRoles.SystemFile;

                    if (f.IndexInMft == BootIndex)
                    {
                        roles |= ClusterRoles.BootArea;
                    }
                }
                else
                {
                    roles |= ClusterRoles.DataFile;
                }

                if (stream.AttributeType != AttributeType.Data)
                {
                    roles |= ClusterRoles.Metadata;
                }

                foreach (var range in stream.GetClusters())
                {
                    for (var cluster = range.Offset; cluster < range.Offset + range.Count; ++cluster)
                    {
                        clusterToRole[cluster] = roles;
                        clusterToFile[cluster] = fileId;
                    }
                }
            }
        }

        return new ClusterMap(clusterToRole, clusterToFile, fileToPaths);
    }

    public (uint IndexInMft, ushort AttributeId)[] GetClusterList()
    {
        _state.ThrowIfFaulted();
        var totalClusters =
            (int)
            MathUtilities.Ceil(_self.Context.BiosParameterBlock.TotalSectors64,
                _self.Context.BiosParameterBlock.SectorsPerCluster);

        var clusters = new (uint IndexInMft, ushort AttributeId)[totalClusters];

        foreach (var fr in Records)
        {
            if (fr.BaseFile.Value != 0 || (fr.Flags & FileRecordFlags.InUse) == 0)
            {
                continue;
            }

            var f = new File(_self.Context, fr);

            foreach (var stream in f.AllStreams)
            {
                foreach (var range in stream.GetClusters())
                {
                    for (var cluster = range.Offset; cluster < range.Offset + range.Count; ++cluster)
                    {
                        clusters[cluster] = (f.IndexInMft, stream.Attribute.Id);
                    }
                }
            }
        }

        return clusters;
    }

    public ClusterRoles[] GetClusterRoles()
    {
        _state.ThrowIfFaulted();
        var totalClusters =
            (int)
            MathUtilities.Ceil(_self.Context.BiosParameterBlock.TotalSectors64,
                _self.Context.BiosParameterBlock.SectorsPerCluster);

        var clusterToRole = new ClusterRoles[totalClusters];

        for (var i = 0; i < totalClusters; ++i)
        {
            clusterToRole[i] = ClusterRoles.Free;
        }

        foreach (var fr in Records)
        {
            if (fr.BaseFile.Value != 0 || (fr.Flags & FileRecordFlags.InUse) == 0)
            {
                continue;
            }

            var f = new File(_self.Context, fr);

            foreach (var stream in f.AllStreams)
            {
                var roles = ClusterRoles.None;
                if (f.IndexInMft < FirstAvailableMftIndex)
                {
                    roles |= ClusterRoles.SystemFile;

                    if (f.IndexInMft == BootIndex)
                    {
                        roles |= ClusterRoles.BootArea;
                    }
                }
                else
                {
                    roles |= ClusterRoles.DataFile;
                }

                if (stream.AttributeType != AttributeType.Data)
                {
                    roles |= ClusterRoles.Metadata;
                }

                foreach (var range in stream.GetClusters())
                {
                    for (var cluster = range.Offset; cluster < range.Offset + range.Count; ++cluster)
                    {
                        clusterToRole[cluster] = roles;
                    }
                }
            }
        }

        return clusterToRole;
    }

    public AllocationBitmap GetAllocationBitMap()
    {
        _state.ThrowIfFaulted();
        var totalClusterBytes =
            (int)
            MathUtilities.Ceil(_self.Context.BiosParameterBlock.TotalSectors64,
                _self.Context.BiosParameterBlock.SectorsPerCluster * 8);

        var clusterBytes = new byte[totalClusterBytes];

        var clusterBitmap = new AllocationBitmap(clusterBytes, 0, totalClusterBytes);

        foreach (var fr in Records)
        {
            if (fr.BaseFile.Value != 0 || (fr.Flags & FileRecordFlags.InUse) == 0)
            {
                continue;
            }

            var f = new File(_self.Context, fr);

            foreach (var stream in f.AllStreams)
            {
                foreach (var range in stream.GetClusters())
                {
                    if (range.Offset >= 0)
                    {
                        clusterBitmap.MarkBitsAllocated(range.Offset, range.Count);
                    }
                }
            }
        }

        return clusterBitmap;
    }

    private static void Wipe(SparseStream s)
    {
        s.Position = 0;

        var bufferSize = 64 * Sizes.OneKiB;
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            Array.Clear(buffer, 0, bufferSize);
            var numWiped = 0;
            while (numWiped < s.Length)
            {
                var toWrite = (int)Math.Min(bufferSize, s.Length - s.Position);
                s.Write(buffer, 0, toWrite);
                numWiped += toWrite;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
