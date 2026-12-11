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

    /// <summary>
    /// Set when the table is read from a valid copy but must be neither repaired nor changed: no copy yields a layout
    /// that can be written without overlapping partitions or leaving the disk, a partition extends over the GPT's own
    /// areas, the only readable copy is where the restored primary would go, or a secondary found away from the last
    /// LBA has nothing to corroborate it.
    /// </summary>
    private bool _layoutUnsafeToWrite;

    private long SectorCount => _diskData.Length / _diskGeometry.BytesPerSector;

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

        // Check the disk can hold the protective MBR, both headers, both entry arrays and at least one usable LBA
        // before anything is written.
        var minimumSectors = 2 * (1 + entrySectors) + 2;
        if (diskGeometry.BytesPerSector < 512 || disk.Length / diskGeometry.BytesPerSector < minimumSectors)
        {
            var sectors = disk.Length / diskGeometry.BytesPerSector;
            throw new ArgumentException(
                $"A GUID Partition Table needs at least {minimumSectors} sectors of at least 512 bytes; "
                + $"the disk has {sectors} of {diskGeometry.BytesPerSector} bytes",
                nameof(disk));
        }

        var entriesBuffer = new byte[EntryCount * EntrySize];

        // Prepare primary header
        var header = new GptHeader(diskGeometry.BytesPerSector)
        {
            HeaderLba = PrimaryHeaderLba,
            AlternateHeaderLba = disk.Length / diskGeometry.BytesPerSector - 1
        };
        header.FirstUsable = header.HeaderLba + entrySectors + 1;
        header.LastUsable = header.AlternateHeaderLba - entrySectors - 1;
        header.DiskGuid = Guid.NewGuid();
        header.PartitionEntriesLba = PrimaryHeaderLba + 1;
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

        // Write the alternate copy before the primary, as UEFI asks and gdisk does, and the protective MBR last. This
        // is the order of the writes to the stream; whether they reach the medium in that order depends on the stream
        // and the device. Each header's PartitionEntryArrayCRC32 covers the entry array on disk (UEFI 2.10, 5.3.2), so
        // blank each array before writing the header that describes it: entries left by an earlier table would fail
        // that CRC in both copies.
        foreach (var copy in new[] { alternate, header })
        {
            disk.Position = copy.PartitionEntriesLba * diskGeometry.BytesPerSector;
            disk.Write(entriesBuffer, 0, entriesBuffer.Length);

            copy.WriteTo(headerBuffer);
            disk.Position = copy.HeaderLba * diskGeometry.BytesPerSector;
            disk.Write(headerBuffer);
        }

        // Create the protective MBR partition record. It is made in a copy of the disk's first sector and written in
        // one piece: BiosPartitionTable writes the sector once to clear its records and again to add this one, and a
        // disk left between the two would have no protective record, and neither the old table nor the new one would be
        // readable.
        var sector0 = new byte[diskGeometry.BytesPerSector];
        disk.Position = 0;
        disk.ReadExactly(sector0, 0, sector0.Length);
        var mbr = new SparseMemoryStream();
        mbr.SetLength(disk.Length);
        mbr.Write(sector0, 0, sector0.Length);
        var pt = BiosPartitionTable.Initialize(mbr, diskGeometry);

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

        mbr.Position = 0;
        mbr.ReadExactly(sector0, 0, sector0.Length);
        disk.Position = 0;
        disk.Write(sector0, 0, sector0.Length);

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
    /// <remarks>The partition fills the usable LBAs after the last partition in them. On a larger disk with neither
    /// a Microsoft Reserved nor a Windows basic data partition, a Microsoft Reserved partition is created first.
    /// IOException is thrown if no usable LBAs are left. When a check fails (no room, no free entry, an unknown type),
    /// neither partition is added.</remarks>
    public override int Create(WellKnownPartitionType type, bool active) => CreateWholeDisk(type, alignmentSectors: 1);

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
    /// <exception cref="ArgumentOutOfRangeException">The alignment isn't positive.</exception>
    /// <remarks>The partition fills the usable LBAs after the last partition in them. On a larger disk with neither
    /// a Microsoft Reserved nor a Windows basic data partition, a Microsoft Reserved partition is created first.
    /// IOException is thrown if no usable LBAs are left. When a check fails (no room, no free entry, an unknown type),
    /// neither partition is added.</remarks>
    /// <remarks>
    /// Traditionally partitions were aligned to the physical structure of the underlying disk,
    /// however with modern storage greater efficiency is acheived by aligning partitions on
    /// large values that are a power of two.
    /// </remarks>
    public override int CreateAligned(WellKnownPartitionType type, bool active, int alignment)
    {
        CheckAlignment(alignment);
        return CreateWholeDisk(type, alignment / _diskGeometry.BytesPerSector);
    }

    /// <summary>
    /// Creates a new aligned partition with a target size.
    /// </summary>
    /// <param name="size">The target size (in bytes).</param>
    /// <param name="type">The partition type.</param>
    /// <param name="active">Whether the partition is active (bootable).</param>
    /// <param name="alignment">The alignment (in bytes).</param>
    /// <returns>The index of the new partition.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The size is less than a sector, or the alignment isn't
    /// positive.</exception>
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

        CheckAlignment(alignment);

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
    /// <param name="name">The name of the partition, at most 36 UTF-16 code units, or null.</param>
    /// <returns>The index of the new partition.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The partition doesn't lie within the usable LBAs,
    /// <see cref="FirstUsableSector"/> to <see cref="LastUsableSector"/>.</exception>
    /// <exception cref="ArgumentException">The end sector is before the start sector, the partition overlaps another
    /// partition, or the partition name exceeds 36 UTF-16 code units.</exception>
    /// <exception cref="IOException">The table can be read but not changed, or has no free partition entry.</exception>
    public int Create(long startSector, long endSector, Guid type, long attributes, string? name)
    {
        var newEntry = CreateEntry(startSector, endSector, type, attributes, name);
        return GetEntryIndex(newEntry.Identity);
    }

    /// <summary>
    /// Deletes a partition at a given index.
    /// </summary>
    /// <param name="index">The index of the partition.</param>
    /// <exception cref="IOException">
    /// The table layout cannot be written safely, or the index does not identify a partition.
    /// </exception>
    /// <exception cref="NotSupportedException">The backing stream does not support writing.</exception>
    public override void Delete(int index)
    {
        ThrowIfUnsafeToWrite();
        var offset = GetPartitionOffset(index);
        ThrowIfDiskReadOnly();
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

        // Decide on the table and the layout it should have before writing anything. The primary at LBA 1 is taken as
        // it is only with a layout UEFI allows (UEFI 2.10, 5.3.2).
        var primary = ReadHeader(PrimaryHeaderLba, out var parsedPrimary);
        var primaryEntries = primary is null ? null : ReadValidEntryArray(primary);
        GptHeader? source = null;
        byte[]? sourceEntries = null;
        GptHeader? newPrimary = null;
        GptHeader? newSecondary = null;
        byte[]? entries = null;
        var writePrimary = false;
        var writeSecondary = false;
        var lastLba = SectorCount - 1;

        if (primary is not null && primaryEntries is not null && IsPrimaryLayout(primary))
        {
            // The secondary at the primary's AlternateLBA. If only its partitions differ (an interrupted update), the
            // primary's are the table, as EDK2 and Linux read it. A secondary that is damaged, or does not mirror the
            // primary's structure, is rebuilt in the place the primary's validated layout reserves for it.
            newPrimary = primary;
            entries = primaryEntries;
            var secondary = ReadHeader(primary.AlternateHeaderLba, out _);
            if (secondary is not null && Mirrors(primary, secondary) && ReadValidEntryArray(secondary) is not null)
            {
                newSecondary = secondary;
            }
            else
            {
                newSecondary = SecondaryFor(primary);
                writeSecondary = true;
            }
        }
        else
        {
            // The primary is damaged, or lays the disk out in a way UEFI does not allow. UEFI looks for the secondary
            // at the last LBA; a disk grown by a tool that isn't partition aware still has it where the primary said,
            // so that LBA is tried next if it is past the primary's usable space. A header counts only if it is valid
            // where it is.
            var candidates = new List<long> { lastLba };
            if (parsedPrimary is not null && parsedPrimary.AlternateHeaderLba != lastLba
                && parsedPrimary.AlternateHeaderLba > parsedPrimary.LastUsable)
            {
                candidates.Add(parsedPrimary.AlternateHeaderLba);
            }

            foreach (var lba in candidates)
            {
                source = ReadHeader(lba, out _);
                sourceEntries = source is null ? null : ReadValidEntryArray(source);
                if (sourceEntries is not null)
                {
                    break;
                }
            }

            if (source is not null && sourceEntries is not null)
            {
                // Restore the primary from it, and the secondary too unless it mirrors that primary already (an older
                // DiscUtils could leave one pointing to itself with its entry array elsewhere: it is only read).
                newPrimary = PrimaryFor(source);
                writePrimary = true;
                if (Mirrors(newPrimary, source))
                {
                    newSecondary = source;
                }
                else
                {
                    newSecondary = SecondaryFor(newPrimary);
                    writeSecondary = true;
                }

                entries = sourceEntries;
            }
        }

        if (newPrimary is not null && newSecondary is not null && entries is not null)
        {
            _primaryHeader = newPrimary;
            _secondaryHeader = newSecondary;
            _entryBuffer = entries;

            // Write only a complete, valid layout whose metadata overlaps no partition. When restoring from the only
            // readable copy, the primary is written first, so the surviving copy stays intact until an independent
            // valid copy exists; if the primary's place overlaps the survivor, nothing is repaired. A secondary found
            // away from the last LBA is trusted for a repair only if a primary header that passed its CRC names the
            // same table, or if the damaged primary's own entry array matches it: the fields of a header that failed
            // its CRC can't vouch for it by themselves.
            if (IsPrimaryLayout(newPrimary)
                && Mirrors(newPrimary, newSecondary)
                && !PartitionsOverlapMetadata()
                && (source is null || !Overlap(CopyRegions(newPrimary), CopyRegions(source)))
                && (source is null
                    || source.HeaderLba == lastLba
                    || (primary is not null && primary.EntriesCrc == source.EntriesCrc)
                    || PrimaryArrayMatches(parsedPrimary, source)))
            {
                if (disk.CanWrite)
                {
                    if (writePrimary)
                    {
                        WritePrimaryHeader();
                    }

                    if (writeSecondary)
                    {
                        // When the primary was just restored, let it reach the device before the survivor may be
                        // overwritten, as far as the stream honors a flush.
                        if (writePrimary)
                        {
                            disk.Flush();
                        }

                        WriteSecondaryHeader();
                    }
                }

                return;
            }
        }

        // No layout that can be written safely. A copy that is valid by itself is still read, as Linux and EDK2 read
        // it, but the table is neither repaired nor changed.
        var (readable, readableEntries) = primary is not null && primaryEntries is not null
            ? (primary, primaryEntries)
            : (source, sourceEntries);
        if (readable is null || readableEntries is null)
        {
            throw new IOException("No valid GUID Partition Table found");
        }

        _primaryHeader = readable;
        _secondaryHeader = readable;
        _entryBuffer = readableEntries;
        _layoutUnsafeToWrite = true;
    }

    /// <summary>
    /// Whether the damaged primary's own entry array matches <paramref name="secondary"/>'s PartitionEntryArrayCRC32:
    /// two copies of one table. Where the damaged header places its array is the credible location if it is one a
    /// primary array may have (after the header, ending before that header's FirstUsableLBA); then only that location
    /// counts, and an older array at LBA 2 can't outweigh a mismatch there. LBA 2, where DiscUtils and most tools put
    /// the array, is tried only when the damaged header names no such location.
    /// </summary>
    private bool PrimaryArrayMatches(GptHeader? damagedPrimary, GptHeader secondary)
    {
        var entrySectors = EntryArraySectors(secondary);
        var place = PrimaryHeaderLba + 1;
        if (damagedPrimary is not null
            && damagedPrimary.FirstUsable > PrimaryHeaderLba
            && damagedPrimary.FirstUsable < SectorCount
            && damagedPrimary.PartitionEntriesLba > PrimaryHeaderLba
            && damagedPrimary.PartitionEntriesLba <= damagedPrimary.FirstUsable - entrySectors)
        {
            place = damagedPrimary.PartitionEntriesLba;
        }

        if (place > SectorCount - entrySectors)
        {
            return false;
        }

        _diskData.Position = place * _diskGeometry.BytesPerSector;
        var array = _diskData.ReadExactly((int)(secondary.PartitionEntrySize * secondary.PartitionEntryCount));
        return CalcEntriesCrc(array) == secondary.EntriesCrc;
    }

    /// <summary>The LBA ranges a copy occupies: its header, and its entry array.</summary>
    private (long First, long Last)[] CopyRegions(GptHeader header) =>
    [
        (header.HeaderLba, header.HeaderLba),
        (header.PartitionEntriesLba, header.PartitionEntriesLba + EntryArraySectors(header) - 1)
    ];

    /// <summary>
    /// Whether any range of <paramref name="a"/> overlaps any of <paramref name="b"/>, the bounds inclusive and, as
    /// LBAs are in UEFI, unsigned.
    /// </summary>
    private static bool Overlap((long First, long Last)[] a, (long First, long Last)[] b) =>
        a.Any(x => b.Any(y => (ulong)x.First <= (ulong)y.Last && (ulong)y.First <= (ulong)x.Last));

    /// <summary>
    /// Whether a partition in the table extends over either copy's header or entry array. UEFI keeps partitions in the
    /// usable range, but a table may not (an older DiscUtils could place one over the secondary array), and writing
    /// the GPT there would overwrite the partition's data.
    /// </summary>
    private bool PartitionsOverlapMetadata()
    {
        var metadata = CopyRegions(_primaryHeader).Concat(CopyRegions(_secondaryHeader)).ToArray();
        return GetAllEntries().Any(e => Overlap([(e.FirstUsedLogicalBlock, e.LastUsedLogicalBlock)], metadata));
    }

    /// <summary>
    /// Reads the GPT header at <paramref name="lba"/>, and returns it if it is a valid one there: signature, HeaderSize
    /// and HeaderCRC32 (in <see cref="GptHeader.ReadFrom"/>), MyLBA equal to <paramref name="lba"/>, an entry size of
    /// at least 128 bytes and a multiple of 8 (UEFI 2.10 asks for 128 x 2^n, and notes that earlier revisions allowed
    /// any multiple of 8), and a usable range inside the disk (UEFI 2.10, 5.3.2).
    /// </summary>
    /// <param name="lba">The LBA to read.</param>
    /// <param name="parsed">The header's fields if it has a GPT signature, even when it is not valid.</param>
    private GptHeader? ReadHeader(long lba, out GptHeader? parsed)
    {
        parsed = null;
        if (lba < PrimaryHeaderLba || lba >= SectorCount)
        {
            return null;
        }

        var sector = new byte[_diskGeometry.BytesPerSector];
        _diskData.Position = lba * _diskGeometry.BytesPerSector;
        _diskData.ReadExactly(sector, 0, sector.Length);

        var header = new GptHeader(_diskGeometry.BytesPerSector);
        var valid = header.ReadFrom(sector);
        if (header.Signature == GptHeader.GptSignature)
        {
            parsed = header;
        }

        var entrySize = header.PartitionEntrySize;
        return valid
               && header.HeaderLba == lba
               && entrySize >= 128 && entrySize % 8 == 0
               && (long)header.PartitionEntryCount * entrySize <= int.MaxValue
               && header.FirstUsable > PrimaryHeaderLba
               && header.FirstUsable <= header.LastUsable
               && header.LastUsable < SectorCount
            ? header
            : null;
    }

    /// <summary>
    /// Whether <paramref name="primary"/> lays the disk out as UEFI 2.10, 5.3.1 and 5.3.2 allow: at LBA 1, its entry
    /// array after it and before FirstUsableLBA, and its AlternateLBA on the disk with room for the secondary's array
    /// between LastUsableLBA and it.
    /// </summary>
    private bool IsPrimaryLayout(GptHeader primary)
    {
        var entrySectors = EntryArraySectors(primary);
        return primary.HeaderLba == PrimaryHeaderLba
               && primary.PartitionEntriesLba > PrimaryHeaderLba
               && primary.PartitionEntriesLba <= primary.FirstUsable - entrySectors
               && primary.AlternateHeaderLba > primary.LastUsable + entrySectors
               && primary.AlternateHeaderLba < SectorCount;
    }

    /// <summary>
    /// Whether <paramref name="secondary"/> is the mirror of <paramref name="primary"/>: at its AlternateLBA, pointing
    /// back to it, describing the same disk, usable range and entry array structure, with its own array between
    /// LastUsableLBA and itself (UEFI 2.10, 5.3.1 and 5.3.2). Its partitions may differ.
    /// </summary>
    private bool Mirrors(GptHeader primary, GptHeader secondary) =>
        secondary.HeaderLba == primary.AlternateHeaderLba
        && secondary.AlternateHeaderLba == primary.HeaderLba
        && secondary.Version == primary.Version
        && secondary.HeaderSize == primary.HeaderSize
        && secondary.DiskGuid == primary.DiskGuid
        && secondary.FirstUsable == primary.FirstUsable
        && secondary.LastUsable == primary.LastUsable
        && secondary.PartitionEntryCount == primary.PartitionEntryCount
        && secondary.PartitionEntrySize == primary.PartitionEntrySize
        && secondary.PartitionEntriesLba > secondary.LastUsable
        && secondary.PartitionEntriesLba <= secondary.HeaderLba - EntryArraySectors(secondary);

    private long EntryArraySectors(GptHeader header) =>
        MathUtilities.Ceil((long)header.PartitionEntryCount * header.PartitionEntrySize, _diskGeometry.BytesPerSector);

    /// <summary>
    /// Reads the entry array <paramref name="header"/> describes, if it lies on the disk and matches the header's
    /// PartitionEntryArrayCRC32.
    /// </summary>
    private byte[]? ReadValidEntryArray(GptHeader header)
    {
        if (header.PartitionEntriesLba < PrimaryHeaderLba
            || header.PartitionEntriesLba > SectorCount - EntryArraySectors(header))
        {
            return null;
        }

        _diskData.Position = header.PartitionEntriesLba * _diskGeometry.BytesPerSector;
        var buffer = _diskData.ReadExactly((int)(header.PartitionEntrySize * header.PartitionEntryCount));
        return header.EntriesCrc == CalcEntriesCrc(buffer) ? buffer : null;
    }

    /// <summary>
    /// The primary for <paramref name="secondary"/>: at LBA 1, pointing to the secondary, with its entry array at
    /// LBA 2 (as EDK2's PartitionRestoreGptTable places it).
    /// </summary>
    private static GptHeader PrimaryFor(GptHeader secondary) =>
        new(secondary)
        {
            HeaderLba = PrimaryHeaderLba,
            AlternateHeaderLba = secondary.HeaderLba,
            PartitionEntriesLba = PrimaryHeaderLba + 1
        };

    /// <summary>
    /// The secondary for <paramref name="primary"/>: at its AlternateLBA, pointing back to it (UEFI 2.10, 5.3.2), with
    /// its entry array in the sectors just before it. UEFI requires the array between LastUsableLBA and the header;
    /// just before the header is where Initialize puts it too.
    /// </summary>
    private GptHeader SecondaryFor(GptHeader primary) =>
        new(primary)
        {
            HeaderLba = primary.AlternateHeaderLba,
            AlternateHeaderLba = primary.HeaderLba,
            PartitionEntriesLba = primary.AlternateHeaderLba - EntryArraySectors(primary)
        };

    /// <summary>
    /// Creates the whole-disk partition, after a Microsoft Reserved partition when one is due (see
    /// <see cref="PlanReservedPartition"/>). Both are planned and checked, entry slots included, before the table
    /// changes, so a failure leaves it as it was, in memory and on disk.
    /// </summary>
    private int CreateWholeDisk(WellKnownPartitionType type, long alignmentSectors)
    {
        ThrowIfUnsafeToWrite();
        var partitionType = GuidPartitionTypes.Convert(type);

        var existing = GetAllEntries().ToList();
        var added = new List<GptEntry>();
        var start = FirstAvailableSector(existing);
        if (PlanReservedPartition(existing, start) is { } reserved)
        {
            added.Add(reserved);
            start = reserved.LastUsedLogicalBlock + 1;
        }

        // Fill the rest of the disk with the requested partition
        start = MathUtilities.RoundUp(start, alignmentSectors);
        var end = MathUtilities.RoundDown(_primaryHeader.LastUsable + 1, alignmentSectors) - 1;
        if (end < start)
        {
            throw new IOException("No available space");
        }

        var data = new GptEntry
        {
            PartitionType = partitionType,
            Identity = Guid.NewGuid(),
            FirstUsedLogicalBlock = start,
            LastUsedLogicalBlock = end,
            Attributes = 0,
            Name = "Data Partition"
        };
        added.Add(data);

        // Both ranges are free usable LBAs by construction (FirstAvailableSector and LastUsableLBA), so they need
        // none of the checks an explicit range gets.
        AddEntries(added);
        return GetEntryIndex(data.Identity);
    }

    /// <summary>
    /// The Microsoft Reserved partition Windows expects on a GPT disk, planned but not added: when the table has
    /// neither one nor a Windows basic data partition, and more than 512 MiB are free from <paramref name="start"/>
    /// (so the disk is larger than 512 MiB). It is 32 MiB on a disk under 16 GiB, 128 MiB on a larger one. The disk's
    /// size is its length, not its BIOS geometry (which <see cref="BiosPartitionTable.DetectGeometry"/> caps at
    /// 7.8 GiB for a GPT disk with 512-byte sectors).
    /// </summary>
    private GptEntry? PlanReservedPartition(List<GptEntry> existing, long start)
    {
        const long HalfGiB = 512 * 1024 * 1024;
        var diskBytes = _diskData.Length;
        if (CountEntries(existing, static e => e.PartitionType == GuidPartitionTypes.MicrosoftReserved) != 0
            || CountEntries(existing, static e => e.PartitionType == GuidPartitionTypes.WindowsBasicData) != 0
            || (_primaryHeader.LastUsable - start + 1) * _diskGeometry.BytesPerSector <= HalfGiB)
        {
            return null;
        }

        long size = (diskBytes < 16 * 1024L * 1024 * 1024 ? 32 : 128) * 1024 * 1024;
        return new GptEntry
        {
            PartitionType = GuidPartitionTypes.MicrosoftReserved,
            Identity = Guid.NewGuid(),
            FirstUsedLogicalBlock = start,
            LastUsedLogicalBlock = start + size / _diskGeometry.BytesPerSector - 1,
            Attributes = 0,
            Name = "Microsoft reserved partition"
        };
    }

    /// <summary>An alignment (in bytes) must be positive and a multiple of the sector size.</summary>
    private void CheckAlignment(int alignment)
    {
        if (alignment <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(alignment), alignment, "The alignment must be positive");
        }

        if (alignment % _diskGeometry.BytesPerSector != 0)
        {
            throw new ArgumentException("Alignment is not a multiple of the sector size");
        }
    }

    private GptEntry CreateEntry(long startSector, long endSector, Guid type, long attributes, string? name)
    {
        ThrowIfUnsafeToWrite();
        CheckNewPartition(startSector, endSector, GetAllEntries());

        var newEntry = new GptEntry
        {
            PartitionType = type,
            Identity = Guid.NewGuid(),
            FirstUsedLogicalBlock = startSector,
            LastUsedLogicalBlock = endSector,
            Attributes = (ulong)attributes,
            Name = name
        };
        AddEntries([newEntry]);
        return newEntry;
    }

    /// <summary>
    /// Adds <paramref name="entries"/> to free slots of a copy of the entry array; only when all of them fit does the
    /// copy become the table, and the table is written. A failure before that (a disk that can't be written, no free
    /// slot, a name that doesn't fit) leaves the table as it was, in memory and on disk.
    /// </summary>
    private void AddEntries(IReadOnlyList<GptEntry> entries)
    {
        ThrowIfDiskReadOnly();

        var buffer = (byte[])_entryBuffer.Clone();
        foreach (var entry in entries)
        {
            entry.WriteTo(buffer.AsSpan(FreeEntryOffset(buffer)));
        }

        _entryBuffer = buffer;

        // Commit changes to disk
        Write();
    }

    /// <summary>
    /// The checks a new partition must pass: its end not before its start, within the usable LBAs, and over no other
    /// partition in <paramref name="others"/>.
    /// </summary>
    private void CheckNewPartition(long startSector, long endSector, IEnumerable<GptEntry> others)
    {
        if (endSector < startSector)
        {
            throw new ArgumentException("The end sector is before the start sector");
        }

        // UEFI 2.10, 5.3.1 and 5.3.2: a partition lies within FirstUsableLBA and LastUsableLBA. In a table that can
        // be written, that range holds neither copy's header nor entry array (checked when it was opened), so the next
        // GPT write can't overwrite the partition.
        if (startSector < _primaryHeader.FirstUsable)
        {
            throw new ArgumentOutOfRangeException(nameof(startSector), startSector,
                $"A partition can't start before the first usable LBA, {_primaryHeader.FirstUsable}");
        }

        if (endSector > _primaryHeader.LastUsable)
        {
            throw new ArgumentOutOfRangeException(nameof(endSector), endSector,
                $"A partition can't end after the last usable LBA, {_primaryHeader.LastUsable}");
        }

        // UEFI 2.10, 5.3.1: no partition overlaps another.
        var partitions = others.Select(e => (e.FirstUsedLogicalBlock, e.LastUsedLogicalBlock)).ToArray();
        if (Overlap([(startSector, endSector)], partitions))
        {
            throw new ArgumentException("A partition can't overlap another partition");
        }
    }

    /// <summary>
    /// The first start, a multiple of <paramref name="alignmentSectors"/>, of <paramref name="numSectors"/> LBAs that
    /// are usable and in no partition. UEFI 2.10 keeps partitions within FirstUsableLBA and LastUsableLBA (5.3.1 and
    /// 5.3.2) and apart (5.3.1), each from its StartingLBA to its EndingLBA inclusive (5.3.3). LBAs are compared
    /// unsigned, as in <see cref="Overlap"/>.
    /// </summary>
    private long FindGap(long numSectors, long alignmentSectors)
    {
        var lastUsable = (ulong)_primaryHeader.LastUsable;
        var start = (ulong)MathUtilities.RoundUp(_primaryHeader.FirstUsable, alignmentSectors);

        var partitions = GetAllEntries()
            .Select(e => (First: (ulong)e.FirstUsedLogicalBlock, Last: (ulong)e.LastUsedLogicalBlock))
            .OrderBy(p => p.First);
        foreach (var (first, last) in partitions)
        {
            if (last < start)
            {
                // Before the candidate, like a partition in the LBAs alignment skips: a later one may still be in the
                // way.
                continue;
            }

            if (first > start && first - start >= (ulong)numSectors)
            {
                // The candidate ends before this partition, and so before every later one.
                break;
            }

            if (last >= lastUsable)
            {
                start = lastUsable + 1;
                break;
            }

            start = (ulong)MathUtilities.RoundUp((long)last + 1, alignmentSectors);
        }

        if (start > lastUsable || lastUsable - start + 1 < (ulong)numSectors)
        {
            throw new IOException($"Unable to find free space of {numSectors} sectors");
        }

        return (long)start;
    }

    /// <summary>
    /// The first LBA from which the rest of the usable range overlaps no partition, as <see cref="Overlap"/> compares
    /// them (unsigned, bounds inclusive); LastUsableLBA + 1 if there is none. A partition that starts past
    /// LastUsableLBA leaves the usable range free.
    /// </summary>
    private long FirstAvailableSector(List<GptEntry> allEntries)
    {
        var lastUsable = (ulong)_primaryHeader.LastUsable;
        var start = (ulong)_primaryHeader.FirstUsable;
        foreach (var entry in allEntries)
        {
            var first = (ulong)entry.FirstUsedLogicalBlock;
            var last = (ulong)entry.LastUsedLogicalBlock;
            if (first <= lastUsable && last >= start)
            {
                start = Math.Min(last, lastUsable) + 1;
            }
        }

        return (long)start;
    }

    private void ThrowIfUnsafeToWrite()
    {
        if (_layoutUnsafeToWrite)
        {
            throw new IOException(
                "This GUID Partition Table can be read but not changed: writing it could overwrite partitions, the "
                + "only readable copy, or data outside the disk, or its secondary copy can't be confirmed");
        }
    }

    private void Write()
    {
        ThrowIfUnsafeToWrite();

        // The secondary copy first, as UEFI asks and gdisk does. That orders the writes to the stream, not necessarily
        // their arrival on the medium.
        WriteSecondaryHeader();
        WritePrimaryHeader();
    }

    private void WritePrimaryHeader() => WriteCopy(_primaryHeader);

    private void WriteSecondaryHeader() => WriteCopy(_secondaryHeader);

    /// <summary>
    /// Writes the entry array and then the header of one copy, each where the header says (UEFI 2.10, 5.3.2), as
    /// gdisk does: the header that describes the array comes second.
    /// </summary>
    private void WriteCopy(GptHeader header)
    {
        var buffer = _diskGeometry.BytesPerSector <= 1024
            ? stackalloc byte[_diskGeometry.BytesPerSector]
            : StreamUtilities.GetUninitializedArray<byte>(_diskGeometry.BytesPerSector);

        _diskData.Position = header.PartitionEntriesLba * _diskGeometry.BytesPerSector;
        _diskData.Write(_entryBuffer, 0, _entryBuffer.Length);

        header.EntriesCrc = CalcEntriesCrc(_entryBuffer);
        header.WriteTo(buffer);
        _diskData.Position = header.HeaderLba * _diskGeometry.BytesPerSector;
        _diskData.Write(buffer);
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

    /// <summary>The offset of the first unused entry in <paramref name="entries"/>, an entry array of this table.</summary>
    private int FreeEntryOffset(byte[] entries)
    {
        for (var i = 0; i < _primaryHeader.PartitionEntryCount; ++i)
        {
            var entry = new GptEntry();
            entry.ReadFrom(entries.AsSpan(i * _primaryHeader.PartitionEntrySize));

            if (entry.PartitionType == Guid.Empty)
            {
                return i * _primaryHeader.PartitionEntrySize;
            }
        }

        throw new IOException("No free partition entries available");
    }

    private void ThrowIfDiskReadOnly()
    {
        if (!_diskData.CanWrite)
        {
            throw new NotSupportedException("The disk can't be written to");
        }
    }
}