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
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using DiscUtils.Internal;
using DiscUtils.Streams;
using DiscUtils.Streams.Compatibility;

namespace DiscUtils.Partitions;

/// <summary>
/// Represents a GUID Partition Table.
/// </summary>
public sealed class GuidPartitionTable : PartitionTable
{
    /// <summary>The LBA of the primary GPT header (UEFI 2.10, 5.3.1).</summary>
    private const long PrimaryHeaderLba = 1;

    private Stream _diskData;
    private Geometry _diskGeometry;
    private byte[] _entryBuffer;
    private GptHeader _primaryHeader;
    private GptHeader _secondaryHeader;

    /// <inheritdoc/>
    public override Geometry? DiskGeometry => _diskGeometry;

    /// <summary>
    /// Initializes a new instance of the GuidPartitionTable class.
    /// </summary>
    /// <param name="disk">The disk containing the partition table.</param>
    public GuidPartitionTable(VirtualDisk disk)
    {
        Init(disk.Content, disk.Geometry
            ?? throw new InvalidOperationException("Unknown disk geometry"));
    }

    /// <summary>
    /// Initializes a new instance of the GuidPartitionTable class.
    /// </summary>
    /// <param name="disk">The stream containing the disk data.</param>
    /// <param name="diskGeometry">The geometry of the disk.</param>
    public GuidPartitionTable(Stream disk, Geometry diskGeometry)
    {
        Init(disk, diskGeometry);
    }

    /// <summary>
    /// Gets the unique GPT identifier for this disk.
    /// </summary>
    public override Guid DiskGuid => _primaryHeader.DiskGuid;

    /// <summary>
    /// Gets the first sector of the disk available to hold partitions.
    /// </summary>
    public long FirstUsableSector => _primaryHeader.FirstUsable;

    /// <summary>
    /// Gets the last sector of the disk available to hold partitions.
    /// </summary>
    public long LastUsableSector => _primaryHeader.LastUsable;

    /// <summary>
    /// Gets a collection of the partitions for storing Operating System file-systems.
    /// </summary>
    public override ReadOnlyCollection<PartitionInfo> Partitions
        => GetAllEntries().Select(e => new GuidPartitionInfo(this, e) as PartitionInfo).ToList().AsReadOnly();

    /// <summary>
    /// Creates a new partition table on a disk.
    /// </summary>
    /// <param name="disk">The disk to initialize.</param>
    /// <returns>An object to access the newly created partition table.</returns>
    public static GuidPartitionTable Initialize(VirtualDisk disk)
    {
        return Initialize(disk.Content, disk.Geometry
            ?? throw new InvalidOperationException("Unknown disk geometry"));
    }

    /// <summary>
    /// Creates a new partition table on a disk.
    /// </summary>
    /// <param name="disk">The stream containing the disk data.</param>
    /// <param name="diskGeometry">The geometry of the disk.</param>
    /// <returns>An object to access the newly created partition table.</returns>
    public static GuidPartitionTable Initialize(Stream disk, Geometry diskGeometry)
    {
        // Create the GPT headers, and blank-out the entry areas
        const int EntryCount = 128;
        const int EntrySize = 128;

        var entrySectors = (EntryCount * EntrySize + diskGeometry.BytesPerSector - 1) / diskGeometry.BytesPerSector;

        var entriesBuffer = new byte[EntryCount * EntrySize];

        // Prepare primary header
        var header = new GptHeader(diskGeometry.BytesPerSector)
        {
            HeaderLba = 1,
            AlternateHeaderLba = disk.Length / diskGeometry.BytesPerSector - 1
        };
        header.FirstUsable = header.HeaderLba + entrySectors + 1;
        header.LastUsable = header.AlternateHeaderLba - entrySectors - 1;
        header.DiskGuid = Guid.NewGuid();
        header.PartitionEntriesLba = 2;
        header.PartitionEntryCount = EntryCount;
        header.PartitionEntrySize = EntrySize;
        header.EntriesCrc = CalcEntriesCrc(entriesBuffer);

        // The alternate header mirrors it at the end of the disk, with its entry array just before it
        var alternate = new GptHeader(header)
        {
            HeaderLba = header.AlternateHeaderLba,
            AlternateHeaderLba = header.HeaderLba,
            PartitionEntriesLba = header.AlternateHeaderLba - entrySectors
        };

        var headerBuffer = diskGeometry.BytesPerSector <= 1024
            ? stackalloc byte[diskGeometry.BytesPerSector]
            : StreamUtilities.GetUninitializedArray<byte>(diskGeometry.BytesPerSector);

        // Write the alternate copy before the primary, as UEFI asks and gdisk does, and the protective MBR last, so
        // that an interrupted Initialize leaves the disk's previous table readable. Each header's
        // PartitionEntryArrayCRC32 covers the entry array on disk (UEFI 2.10, 5.3.2), so blank each array before
        // writing the header that describes it: entries left by an earlier table would fail that CRC in both copies.
        foreach (var copy in new[] { alternate, header })
        {
            disk.Position = copy.PartitionEntriesLba * diskGeometry.BytesPerSector;
            disk.Write(entriesBuffer, 0, entriesBuffer.Length);

            copy.WriteTo(headerBuffer);
            disk.Position = copy.HeaderLba * diskGeometry.BytesPerSector;
            disk.Write(headerBuffer);
        }

        // Create the protective MBR partition record.
        var pt = BiosPartitionTable.Initialize(disk, diskGeometry);

        // The UEFI spec ("Protective MBR") requires the 0xEE record to have
        // StartingLBA exactly 1 (the LBA of the GPT header) and SizeInLBA equal
        // to the size of the disk minus one, capped at 0xFFFFFFFF. A cylinder
        // aligned record starts at LBA 63 instead, which the Linux kernel
        // (block/partitions/efi.c pmbr_part_valid, requires starting_lba == 1)
        // and EDK2 firmware (MdeModulePkg PartitionDxe, UNPACK_UINT32(StartingLBA) == 1)
        // reject, causing the whole GPT to be ignored. Use a sector-based record
        // starting at LBA 1 covering the rest of the disk instead.
        var sectorCount = disk.Length / diskGeometry.BytesPerSector;
        pt.CreatePrimaryBySector(1, Math.Min(sectorCount - 1, uint.MaxValue), BiosPartitionTypes.GptProtective, false);

        return new GuidPartitionTable(disk, diskGeometry);
    }

    /// <summary>
    /// Creates a new partition table on a disk containing a single partition.
    /// </summary>
    /// <param name="disk">The disk to initialize.</param>
    /// <param name="type">The partition type for the single partition.</param>
    /// <returns>An object to access the newly created partition table.</returns>
    public static GuidPartitionTable Initialize(VirtualDisk disk, WellKnownPartitionType type)
    {
        var pt = Initialize(disk);
        pt.Create(type, true);
        return pt;
    }

    /// <summary>
    /// Creates a new partition that encompasses the entire disk.
    /// </summary>
    /// <param name="type">The partition type.</param>
    /// <param name="active">Whether the partition is active (bootable).</param>
    /// <returns>The index of the partition.</returns>
    /// <remarks>The partition table must be empty before this method is called,
    /// otherwise IOException is thrown.</remarks>
    public override int Create(WellKnownPartitionType type, bool active)
    {
        var allEntries = GetAllEntries().ToList();

        EstablishReservedPartition(allEntries);

        // Fill the rest of the disk with the requested partition
        var start = FirstAvailableSector(allEntries);
        var end = FindLastFreeSector(start, allEntries);

        return Create(start, end, GuidPartitionTypes.Convert(type), 0, "Data Partition");
    }

    /// <summary>
    /// Creates a new primary partition with a target size.
    /// </summary>
    /// <param name="size">The target size (in bytes).</param>
    /// <param name="type">The partition type.</param>
    /// <param name="active">Whether the partition is active (bootable).</param>
    /// <returns>The index of the new partition.</returns>
    public override int Create(long size, WellKnownPartitionType type, bool active)
    {
        if (size < _diskGeometry.BytesPerSector)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "size must be at least one sector");
        }

        var sectorLength = size / _diskGeometry.BytesPerSector;
        var start = FindGap(size / _diskGeometry.BytesPerSector, 1);

        return Create(start, start + sectorLength - 1, GuidPartitionTypes.Convert(type), 0, "Data Partition");
    }

    /// <summary>
    /// Creates a new aligned partition that encompasses the entire disk.
    /// </summary>
    /// <param name="type">The partition type.</param>
    /// <param name="active">Whether the partition is active (bootable).</param>
    /// <param name="alignment">The alignment (in bytes).</param>
    /// <returns>The index of the partition.</returns>
    /// <remarks>The partition table must be empty before this method is called,
    /// otherwise IOException is thrown.</remarks>
    /// <remarks>
    /// Traditionally partitions were aligned to the physical structure of the underlying disk,
    /// however with modern storage greater efficiency is acheived by aligning partitions on
    /// large values that are a power of two.
    /// </remarks>
    public override int CreateAligned(WellKnownPartitionType type, bool active, int alignment)
    {
        if (alignment % _diskGeometry.BytesPerSector != 0)
        {
            throw new ArgumentException("Alignment is not a multiple of the sector size");
        }

        var allEntries = GetAllEntries().ToList();

        EstablishReservedPartition(allEntries);

        // Fill the rest of the disk with the requested partition
        var start = MathUtilities.RoundUp(FirstAvailableSector(allEntries), alignment / _diskGeometry.BytesPerSector);
        var end = MathUtilities.RoundDown(FindLastFreeSector(start, allEntries) + 1,
            alignment / _diskGeometry.BytesPerSector);

        if (end <= start)
        {
            throw new IOException("No available space");
        }

        return Create(start, end - 1, GuidPartitionTypes.Convert(type), 0, "Data Partition");
    }

    /// <summary>
    /// Creates a new aligned partition with a target size.
    /// </summary>
    /// <param name="size">The target size (in bytes).</param>
    /// <param name="type">The partition type.</param>
    /// <param name="active">Whether the partition is active (bootable).</param>
    /// <param name="alignment">The alignment (in bytes).</param>
    /// <returns>The index of the new partition.</returns>
    /// <remarks>
    /// Traditionally partitions were aligned to the physical structure of the underlying disk,
    /// however with modern storage greater efficiency is achieved by aligning partitions on
    /// large values that are a power of two.
    /// </remarks>
    public override int CreateAligned(long size, WellKnownPartitionType type, bool active, int alignment)
    {
        if (size < _diskGeometry.BytesPerSector)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "size must be at least one sector");
        }

        if (alignment % _diskGeometry.BytesPerSector != 0)
        {
            throw new ArgumentException("Alignment is not a multiple of the sector size");
        }

        if (size % alignment != 0)
        {
            throw new ArgumentException("Size is not a multiple of the alignment");
        }

        var sectorLength = size / _diskGeometry.BytesPerSector;
        var start = FindGap(size / _diskGeometry.BytesPerSector, alignment / _diskGeometry.BytesPerSector);

        return Create(start, start + sectorLength - 1, GuidPartitionTypes.Convert(type), 0, "Data Partition");
    }

    /// <summary>
    /// Creates a new GUID partition on the disk.
    /// </summary>
    /// <param name="startSector">The first sector of the partition.</param>
    /// <param name="endSector">The last sector of the partition.</param>
    /// <param name="type">The partition type.</param>
    /// <param name="attributes">The partition attributes.</param>
    /// <param name="name">The name of the partition.</param>
    /// <returns>The index of the new partition.</returns>
    /// <remarks>No checking is performed on the parameters, the caller is
    /// responsible for ensuring that the partition does not overlap other partitions.</remarks>
    public int Create(long startSector, long endSector, Guid type, long attributes, string? name)
    {
        var newEntry = CreateEntry(startSector, endSector, type, attributes, name);
        return GetEntryIndex(newEntry.Identity);
    }

    /// <summary>
    /// Deletes a partition at a given index.
    /// </summary>
    /// <param name="index">The index of the partition.</param>
    public override void Delete(int index)
    {
        var offset = GetPartitionOffset(index);
        Array.Clear(_entryBuffer, offset, _primaryHeader.PartitionEntrySize);
        Write();
    }

    internal SparseStream Open(GptEntry entry)
    {
        var start = entry.FirstUsedLogicalBlock * _diskGeometry.BytesPerSector;
        var end = (entry.LastUsedLogicalBlock + 1) * _diskGeometry.BytesPerSector;
        return new SubStream(_diskData, start, end - start);
    }

    private static uint CalcEntriesCrc(ReadOnlySpan<byte> buffer)
    {
        return Crc32LittleEndian.Compute(Crc32Algorithm.Common, buffer);
    }

    private static int CountEntries<T>(ICollection<T> values, Func<T, bool> pred)
    {
        var count = 0;

        foreach (var val in values)
        {
            if (pred(val))
            {
                ++count;
            }
        }

        return count;
    }

    [MemberNotNull(nameof(_diskData), nameof(_diskGeometry), nameof(_primaryHeader), nameof(_secondaryHeader), nameof(_entryBuffer))]
    private void Init(Stream disk, Geometry diskGeometry)
    {
        BiosPartitionTable bpt;
        try
        {
            bpt = new BiosPartitionTable(disk, diskGeometry);
        }
        catch (IOException ioe)
        {
            throw new IOException("Invalid GPT disk, protective MBR table not present or invalid", ioe);
        }

        if (bpt.Count < 1 || bpt[0].BiosType != BiosPartitionTypes.GptProtective)
        {
            throw new IOException("Invalid GPT disk, protective MBR table is not valid");
        }

        _diskData = disk;
        _diskGeometry = diskGeometry;

        disk.Position = diskGeometry.BytesPerSector;

        var sector = diskGeometry.BytesPerSector <= 1024
            ? stackalloc byte[diskGeometry.BytesPerSector]
            : StreamUtilities.GetUninitializedArray<byte>(diskGeometry.BytesPerSector);

        disk.ReadExactly(sector);

        _primaryHeader = new GptHeader(diskGeometry.BytesPerSector);

        // A header is valid only where it says it is (UEFI 2.10, 5.3.2: MyLBA), and the primary is at LBA 1.
        if (!_primaryHeader.ReadFrom(sector)
            || _primaryHeader.HeaderLba != PrimaryHeaderLba
            || !ReadEntries(_primaryHeader))
        {
            // Since we have a valid primary header, try to read the secondary header based
            // on where the primary header thinks it should be. This is notably not necessarily
            // the end of the disk - an example is if the disk was recently grown by a tool
            // that isn't partition aware.
            var secondaryLba = _primaryHeader.AlternateHeaderLba;
            disk.Position = secondaryLba * diskGeometry.BytesPerSector;

            disk.ReadExactly(sector);

            _secondaryHeader = new GptHeader(diskGeometry.BytesPerSector);

            if (!_secondaryHeader.ReadFrom(sector)
                || _secondaryHeader.HeaderLba != secondaryLba
                || !ReadEntries(_secondaryHeader))
            {
                throw new IOException("No valid GUID Partition Table found");
            }

            // Generate the primary table from the secondary one: at LBA 1, pointing to the secondary, with its entry
            // array at LBA 2.
            _primaryHeader = new GptHeader(_secondaryHeader)
            {
                HeaderLba = PrimaryHeaderLba,
                AlternateHeaderLba = _secondaryHeader.HeaderLba,
                PartitionEntriesLba = PrimaryHeaderLba + 1
            };

            // If the disk is writable, fix up the primary partition table based on the
            // (valid) secondary table.
            if (disk.CanWrite)
            {
                WritePrimaryHeader();
            }

            // A secondary that does not mirror the primary would keep steering writes to the wrong place.
            if (!MirrorsPrimary(_secondaryHeader))
            {
                RebuildSecondary(disk);
            }
        }

        if (_secondaryHeader is null)
        {
            _secondaryHeader = new GptHeader(diskGeometry.BytesPerSector);

            disk.Position = _primaryHeader.AlternateHeaderLba * diskGeometry.BytesPerSector;

            disk.ReadExactly(sector);

            // The primary's entries stay the table's, as EDK2 and Linux read it; the secondary's are only checked.
            if (!_secondaryHeader.ReadFrom(sector) || !MirrorsPrimary(_secondaryHeader)
                || _secondaryHeader.EntriesCrc != CalcEntriesCrc(ReadEntryArray(_secondaryHeader)))
            {
                RebuildSecondary(disk);
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="secondary"/> is where the primary says it is, points back to the primary, and keeps its
    /// entry array between the primary's last usable LBA and itself (UEFI 2.10, 5.3.1 and 5.3.2).
    /// </summary>
    private bool MirrorsPrimary(GptHeader secondary) =>
        secondary.HeaderLba == _primaryHeader.AlternateHeaderLba
        && secondary.AlternateHeaderLba == _primaryHeader.HeaderLba
        && secondary.PartitionEntriesLba > _primaryHeader.LastUsable
        && secondary.PartitionEntriesLba + EntryArraySectors(secondary) <= secondary.HeaderLba;

    private long EntryArraySectors(GptHeader header) =>
        MathUtilities.Ceil(header.PartitionEntryCount * header.PartitionEntrySize, _diskGeometry.BytesPerSector);

    /// <summary>
    /// Generates the secondary table from the primary one, and writes it if <paramref name="disk"/> is writable: the
    /// secondary header at the primary's AlternateLBA, pointing back to the primary, with its entry array in the
    /// sectors just before it (UEFI 2.10, 5.3.2).
    /// </summary>
    private void RebuildSecondary(Stream disk)
    {
        _secondaryHeader = new GptHeader(_primaryHeader)
        {
            HeaderLba = _primaryHeader.AlternateHeaderLba,
            AlternateHeaderLba = _primaryHeader.HeaderLba,
            PartitionEntriesLba = _primaryHeader.AlternateHeaderLba - EntryArraySectors(_primaryHeader)
        };

        if (disk.CanWrite)
        {
            WriteSecondaryHeader();
        }
    }

    private void EstablishReservedPartition(List<GptEntry> allEntries)
    {
        // If no MicrosoftReserved partition, and no Microsoft Data partitions, and the disk
        // has a 'reasonable' size free, create a Microsoft Reserved partition.
        if (CountEntries(allEntries, static e => e.PartitionType == GuidPartitionTypes.MicrosoftReserved) == 0
            && CountEntries(allEntries, static e => e.PartitionType == GuidPartitionTypes.WindowsBasicData) == 0
            && _diskGeometry.Capacity > 512 * 1024 * 1024)
        {
            var reservedStart = FirstAvailableSector(allEntries);
            var reservedEnd = FindLastFreeSector(reservedStart, allEntries);

            if ((reservedEnd - reservedStart + 1) * _diskGeometry.BytesPerSector > 512 * 1024 * 1024)
            {
                long size = (_diskGeometry.Capacity < 16 * 1024L * 1024 * 1024 ? 32 : 128) * 1024 * 1024;
                reservedEnd = reservedStart + size / _diskGeometry.BytesPerSector - 1;

                var reservedOffset = GetFreeEntryOffset();
                var newReservedEntry = new GptEntry
                {
                    PartitionType = GuidPartitionTypes.MicrosoftReserved,
                    Identity = Guid.NewGuid(),
                    FirstUsedLogicalBlock = reservedStart,
                    LastUsedLogicalBlock = reservedEnd,
                    Attributes = 0,
                    Name = "Microsoft reserved partition"
                };
                newReservedEntry.WriteTo(_entryBuffer.AsSpan(reservedOffset));
                allEntries.Add(newReservedEntry);
            }
        }
    }

    private GptEntry CreateEntry(long startSector, long endSector, Guid type, long attributes, string? name)
    {
        if (endSector < startSector)
        {
            throw new ArgumentException("The end sector is before the start sector");
        }

        var offset = GetFreeEntryOffset();
        var newEntry = new GptEntry
        {
            PartitionType = type,
            Identity = Guid.NewGuid(),
            FirstUsedLogicalBlock = startSector,
            LastUsedLogicalBlock = endSector,
            Attributes = (ulong)attributes,
            Name = name
        };
        newEntry.WriteTo(_entryBuffer.AsSpan(offset));

        // Commit changes to disk
        Write();

        return newEntry;
    }

    private long FindGap(long numSectors, long alignmentSectors)
    {
        var list = GetAllEntries().ToList();
        list.Sort();

        var startSector = MathUtilities.RoundUp(_primaryHeader.FirstUsable, alignmentSectors);
        foreach (var entry in list)
        {
            if (
                !BufferUtilities.RangesOverlap(startSector, startSector + numSectors - 1, entry.FirstUsedLogicalBlock,
                    entry.LastUsedLogicalBlock))
            {
                break;
            }

            startSector = MathUtilities.RoundUp(entry.LastUsedLogicalBlock + 1, alignmentSectors);
        }

        if (_diskGeometry.TotalSectorsLong - startSector < numSectors)
        {
            throw new IOException($"Unable to find free space of {numSectors} sectors");
        }

        return startSector;
    }

    private long FirstAvailableSector(List<GptEntry> allEntries)
    {
        var start = _primaryHeader.FirstUsable;

        foreach (var entry in allEntries)
        {
            if (entry.LastUsedLogicalBlock >= start)
            {
                start = entry.LastUsedLogicalBlock + 1;
            }
        }

        return start;
    }

    private long FindLastFreeSector(long start, List<GptEntry> allEntries)
    {
        var end = _primaryHeader.LastUsable;

        foreach (var entry in allEntries)
        {
            if (entry.LastUsedLogicalBlock > start && entry.FirstUsedLogicalBlock <= end)
            {
                end = entry.FirstUsedLogicalBlock - 1;
            }
        }

        return end;
    }

    private void Write()
    {
        // The secondary copy first, as UEFI asks and gdisk does: an interrupted update leaves the primary intact.
        WriteSecondaryHeader();
        WritePrimaryHeader();
    }

    private void WritePrimaryHeader()
    {
        var buffer = _diskGeometry.BytesPerSector <= 1024
            ? stackalloc byte[_diskGeometry.BytesPerSector]
            : StreamUtilities.GetUninitializedArray<byte>(_diskGeometry.BytesPerSector);

        _primaryHeader.EntriesCrc = CalcEntriesCrc(_entryBuffer);
        _primaryHeader.WriteTo(buffer);
        _diskData.Position = _diskGeometry.BytesPerSector;
        _diskData.Write(buffer);

        _diskData.Position = 2 * _diskGeometry.BytesPerSector;
        _diskData.Write(_entryBuffer, 0, _entryBuffer.Length);
    }

    private void WriteSecondaryHeader()
    {
        var buffer = _diskGeometry.BytesPerSector <= 1024
            ? stackalloc byte[_diskGeometry.BytesPerSector]
            : StreamUtilities.GetUninitializedArray<byte>(_diskGeometry.BytesPerSector);

        _secondaryHeader.EntriesCrc = CalcEntriesCrc(_entryBuffer);
        _secondaryHeader.WriteTo(buffer);
        _diskData.Position = _secondaryHeader.HeaderLba * _diskGeometry.BytesPerSector;
        _diskData.Write(buffer);

        _diskData.Position = _secondaryHeader.PartitionEntriesLba * _diskGeometry.BytesPerSector;
        _diskData.Write(_entryBuffer, 0, _entryBuffer.Length);
    }

    [MemberNotNullWhen(true, nameof(_entryBuffer))]
    private bool ReadEntries(GptHeader header)
    {
        var buffer = ReadEntryArray(header);

        if (header.EntriesCrc != CalcEntriesCrc(buffer))
        {
            return false;
        }

        _entryBuffer = buffer;
        return true;
    }

    private byte[] ReadEntryArray(GptHeader header)
    {
        _diskData.Position = header.PartitionEntriesLba * _diskGeometry.BytesPerSector;
        return _diskData.ReadExactly((int)(header.PartitionEntrySize * header.PartitionEntryCount));
    }

    private IEnumerable<GptEntry> GetAllEntries()
    {
        for (var i = 0; i < _primaryHeader.PartitionEntryCount; ++i)
        {
            var entry = new GptEntry();
            entry.ReadFrom(_entryBuffer.AsSpan(i * _primaryHeader.PartitionEntrySize));
            if (entry.PartitionType != Guid.Empty)
            {
                yield return entry;
            }
        }
    }

    private int GetPartitionOffset(int index)
    {
        var found = false;
        var entriesSoFar = 0;
        var position = 0;

        while (!found && position < _primaryHeader.PartitionEntryCount)
        {
            var entry = new GptEntry();
            entry.ReadFrom(_entryBuffer.AsSpan(position * _primaryHeader.PartitionEntrySize));
            if (entry.PartitionType != Guid.Empty)
            {
                if (index == entriesSoFar)
                {
                    found = true;
                    break;
                }

                entriesSoFar++;
            }

            position++;
        }

        if (found)
        {
            return position * _primaryHeader.PartitionEntrySize;
        }

        throw new IOException($"No such partition: {index}");
    }

    private int GetEntryIndex(Guid identity)
    {
        var index = 0;

        for (var i = 0; i < _primaryHeader.PartitionEntryCount; ++i)
        {
            var entry = new GptEntry();
            entry.ReadFrom(_entryBuffer.AsSpan(i * _primaryHeader.PartitionEntrySize));

            if (entry.Identity == identity)
            {
                return index;
            }

            if (entry.PartitionType != Guid.Empty)
            {
                index++;
            }
        }

        throw new IOException("No such partition");
    }

    private int GetFreeEntryOffset()
    {
        for (var i = 0; i < _primaryHeader.PartitionEntryCount; ++i)
        {
            var entry = new GptEntry();
            entry.ReadFrom(_entryBuffer.AsSpan(i * _primaryHeader.PartitionEntrySize));

            if (entry.PartitionType == Guid.Empty)
            {
                return i * _primaryHeader.PartitionEntrySize;
            }
        }

        throw new IOException("No free partition entries available");
    }
}