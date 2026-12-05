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
using DiscUtils;
using DiscUtils.Partitions;
using DiscUtils.Streams;
using DiscUtils.Vdi;

namespace LibraryTests.Partitions;

public class GuidPartitionTableTest
{
    [Fact]
    public void Initialize()
    {
        var ms = new MemoryStream();
        using var disk = Disk.InitializeDynamic(ms, Ownership.Dispose, 3 * 1024 * 1024);
        var table = GuidPartitionTable.Initialize(disk);

        Assert.Equal(0, table.Count);
    }

    [Fact]
    public void CreateSmallWholeDisk()
    {
        var ms = new MemoryStream();
        using var disk = Disk.InitializeDynamic(ms, Ownership.Dispose, 3 * 1024 * 1024);
        var table = GuidPartitionTable.Initialize(disk);

        var idx = table.Create(WellKnownPartitionType.WindowsFat, true);

        // Make sure the partition fills from first to last usable.
        Assert.Equal(table.FirstUsableSector, table[idx].FirstSector);
        Assert.Equal(table.LastUsableSector, table[idx].LastSector);
    }

    [Fact]
    public void CreateMediumWholeDisk()
    {
        var ms = new MemoryStream();
        using var disk = Disk.InitializeDynamic(ms, Ownership.Dispose, 2 * 1024L * 1024 * 1024);
        var table = GuidPartitionTable.Initialize(disk);

        var idx = table.Create(WellKnownPartitionType.WindowsFat, true);

        Assert.Equal(2, table.Partitions.Count);
        Assert.Equal(GuidPartitionTypes.MicrosoftReserved, table[0].GuidType);
        Assert.Equal(32 * 1024 * 1024, table[0].SectorCount * 512);

        // Make sure the partition fills from first to last usable, allowing for MicrosoftReserved sector.
        Assert.Equal(table[0].LastSector + 1, table[idx].FirstSector);
        Assert.Equal(table.LastUsableSector, table[idx].LastSector);
    }

    [Fact]
    public void CreateLargeWholeDisk()
    {
        var ms = new MemoryStream();
        using var disk = Disk.InitializeDynamic(ms, Ownership.Dispose, 200 * 1024L * 1024 * 1024);
        var table = GuidPartitionTable.Initialize(disk);

        var idx = table.Create(WellKnownPartitionType.WindowsFat, true);

        Assert.Equal(2, table.Partitions.Count);
        Assert.Equal(GuidPartitionTypes.MicrosoftReserved, table[0].GuidType);
        Assert.Equal(128 * 1024 * 1024, table[0].SectorCount * 512);

        // Make sure the partition fills from first to last usable, allowing for MicrosoftReserved sector.
        Assert.Equal(table[0].LastSector + 1, table[idx].FirstSector);
        Assert.Equal(table.LastUsableSector, table[idx].LastSector);
    }

    [Fact]
    public void CreateAlignedWholeDisk()
    {
        var ms = new MemoryStream();
        using var disk = Disk.InitializeDynamic(ms, Ownership.Dispose, 200 * 1024L * 1024 * 1024);
        var table = GuidPartitionTable.Initialize(disk);

        var idx = table.CreateAligned(WellKnownPartitionType.WindowsFat, true, 1024 * 1024);

        Assert.Equal(2, table.Partitions.Count);
        Assert.Equal(GuidPartitionTypes.MicrosoftReserved, table[0].GuidType);
        Assert.Equal(128 * 1024 * 1024, table[0].SectorCount * 512);

        // Make sure the partition is aligned
        Assert.Equal(0, table[idx].FirstSector % 2048);
        Assert.Equal(0, (table[idx].LastSector + 1) % 2048);

        // Ensure partition fills most of the disk
        Assert.True((table[idx].SectorCount * 512) > disk.Capacity * 0.9);
    }

    [Fact]
    public void CreateBySize()
    {
        var ms = new MemoryStream();
        using var disk = Disk.InitializeDynamic(ms, Ownership.Dispose, 3 * 1024 * 1024);
        var table = GuidPartitionTable.Initialize(disk);

        var idx = table.Create(2 * 1024 * 1024, WellKnownPartitionType.WindowsFat, false);

        // Make sure the partition is within 10% of the size requested.
        Assert.True((2 * 1024 * 2) * 0.9 < table[idx].SectorCount);

        Assert.Equal(table.FirstUsableSector, table[idx].FirstSector);
    }

    [Fact]
    public void CreateBySizeInGap()
    {
        var ms = new MemoryStream();
        using var disk = Disk.InitializeDynamic(ms, Ownership.Dispose, 300 * 1024 * 1024);
        var table = GuidPartitionTable.Initialize(disk);

        table.Create(10 * 1024 * 1024, WellKnownPartitionType.WindowsFat, false);

        table.Create((20 * 1024 * 1024) / 512, ((30 * 1024 * 1024) / 512) - 1, GuidPartitionTypes.WindowsBasicData, 0, "Data Partition");

        table.Create((60 * 1024 * 1024) / 512, ((70 * 1024 * 1024) / 512) - 1, GuidPartitionTypes.WindowsBasicData, 0, "Data Partition");

        var idx = table.Create(20 * 1024 * 1024, WellKnownPartitionType.WindowsFat, false);
        Assert.Equal(((30 * 1024 * 1024) / 512), table[idx].FirstSector);
        Assert.Equal(((50 * 1024 * 1024) / 512) - 1, table[idx].LastSector);
    }

    [Fact]
    public void CreateBySizeInGapAligned()
    {
        var ms = new MemoryStream();
        using var disk = Disk.InitializeDynamic(ms, Ownership.Dispose, 300 * 1024 * 1024);
        var table = GuidPartitionTable.Initialize(disk);

        table.Create(10 * 1024 * 1024, WellKnownPartitionType.WindowsFat, false);

        // Note: end is unaligned
        table.Create((20 * 1024 * 1024) / 512, ((30 * 1024 * 1024) / 512) - 5, GuidPartitionTypes.WindowsBasicData, 0, "Data Partition");

        table.Create((60 * 1024 * 1024) / 512, ((70 * 1024 * 1024) / 512) - 1, GuidPartitionTypes.WindowsBasicData, 0, "Data Partition");

        var idx = table.CreateAligned(20 * 1024 * 1024, WellKnownPartitionType.WindowsFat, false, 64 * 1024);
        Assert.Equal(((30 * 1024 * 1024) / 512), table[idx].FirstSector);
        Assert.Equal(((50 * 1024 * 1024) / 512) - 1, table[idx].LastSector);
    }

    [Fact]
    public void Delete()
    {
        var ms = new MemoryStream();
        using var disk = Disk.InitializeDynamic(ms, Ownership.Dispose, 10 * 1024 * 1024);
        var table = GuidPartitionTable.Initialize(disk);

        Assert.Equal(0, table.Create(1 * 1024 * 1024, WellKnownPartitionType.WindowsFat, false));
        Assert.Equal(1, table.Create(2 * 1024 * 1024, WellKnownPartitionType.WindowsFat, false));
        Assert.Equal(2, table.Create(3 * 1024 * 1024, WellKnownPartitionType.WindowsFat, false));

        var sectorCount = new long[] { table[0].SectorCount, table[1].SectorCount, table[2].SectorCount };

        table.Delete(1);

        Assert.Equal(2, table.Count);
        Assert.Equal(sectorCount[2], table[1].SectorCount);
    }

    [Fact]
    public void ProtectiveMbrIsSpecCompliant()
    {
        var ms = new MemoryStream();
        ms.SetLength(3 * 1024 * 1024);
        GuidPartitionTable.Initialize(ms, Geometry.FromCapacity(ms.Length));

        ms.Position = 0;
        var sector = new byte[512];
        ms.ReadExactly(sector, 0, sector.Length);

        // Boot signature.
        Assert.Equal(0x55, sector[510]);
        Assert.Equal(0xAA, sector[511]);

        // Exactly one of the four partition records must be the 0xEE protective
        // record; the other three must be empty (type 0x00).
        var protectiveIndex = -1;
        var protectiveCount = 0;
        var emptyCount = 0;
        for (var i = 0; i < 4; ++i)
        {
            var type = sector[0x1BE + 16 * i + 4];
            if (type == 0xEE)
            {
                protectiveIndex = i;
                ++protectiveCount;
            }
            else if (type == 0x00)
            {
                ++emptyCount;
            }
        }

        Assert.Equal(1, protectiveCount);
        Assert.Equal(3, emptyCount);

        var record = sector.AsSpan(0x1BE + 16 * protectiveIndex, 16);

        // Status byte must be non-bootable.
        Assert.Equal(0, record[0]);

        // UEFI spec: StartingLBA == 1 and SizeInLBA == disk size in sectors - 1.
        var startingLba = EndianUtilities.ToUInt32LittleEndian(record.Slice(8));
        var sizeInLba = EndianUtilities.ToUInt32LittleEndian(record.Slice(12));

        Assert.Equal(1U, startingLba);
        Assert.Equal((uint)(ms.Length / 512 - 1), sizeInLba);
    }

    /// <summary>Which partition entry arrays still hold an earlier disk's bytes when the table is initialized.</summary>
    public enum StaleEntryArrays
    {
        /// <summary>Only the primary array, after LBA 1.</summary>
        Primary,

        /// <summary>Only the backup array, before the last LBA.</summary>
        Backup,

        /// <summary>Both arrays.</summary>
        Both,
    }

    /// <summary>
    /// <see cref="GuidPartitionTable.Initialize(Stream, Geometry)"/> writes two headers whose PartitionEntryArrayCRC32
    /// is that of an empty entry array (UEFI 2.10, 5.3.2), so it must also blank both arrays on the disk. A disk that
    /// held a GPT, or any other data, keeps those bytes otherwise. With both arrays stale neither header was valid:
    /// Initialize failed reading the table back ("No valid GUID Partition Table found"), after it had overwritten the
    /// MBR and both headers. With only one stale array, opening repaired that copy from the other, so those cases passed
    /// before too; they pin down the result. Every case must end with an empty table whose arrays are zero, whose
    /// backup is valid on its own, and which takes new partitions.
    /// </summary>
    [Theory]
    [InlineData(512, StaleEntryArrays.Both, true)]
    [InlineData(512, StaleEntryArrays.Primary, true)]
    [InlineData(512, StaleEntryArrays.Backup, true)]
    [InlineData(512, StaleEntryArrays.Both, false)]
    [InlineData(512, StaleEntryArrays.Primary, false)]
    [InlineData(512, StaleEntryArrays.Backup, false)]
    [InlineData(4096, StaleEntryArrays.Both, true)]
    [InlineData(4096, StaleEntryArrays.Primary, true)]
    [InlineData(4096, StaleEntryArrays.Backup, true)]
    [InlineData(4096, StaleEntryArrays.Both, false)]
    [InlineData(4096, StaleEntryArrays.Primary, false)]
    [InlineData(4096, StaleEntryArrays.Backup, false)]
    public void InitializeBlanksBothEntryArrays(int sectorSize, StaleEntryArrays stale, bool earlierTable)
    {
        const long Capacity = 16 * 1024 * 1024;
        var geometry = Geometry.FromCapacity(Capacity, sectorSize);
        var ms = new MemoryStream();
        ms.SetLength(Capacity);

        var primaryEntries = 2L * sectorSize;
        var backupEntries = Capacity - sectorSize - EntryArrayBytes;

        if (earlierTable)
        {
            // An earlier table with three partitions, both entry arrays listing them.
            var earlier = GuidPartitionTable.Initialize(ms, geometry);
            earlier.Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false);
            earlier.Create(1024 * 1024, WellKnownPartitionType.Linux, false);
            earlier.Create(1024 * 1024, WellKnownPartitionType.WindowsFat, false);
            Assert.Equal(3, new GuidPartitionTable(ms, geometry).Count);
        }
        else
        {
            // Whatever else a reused disk held.
            var garbage = ms.GetBuffer();
            for (var i = 0; i < Capacity; i++)
            {
                garbage[i] = (byte)(0xA5 ^ (i * 31));
            }
        }

        // Keep the earlier bytes only in the arrays the case names.
        if (stale == StaleEntryArrays.Primary)
        {
            Array.Clear(ms.GetBuffer(), (int)backupEntries, EntryArrayBytes);
        }
        else if (stale == StaleEntryArrays.Backup)
        {
            Array.Clear(ms.GetBuffer(), (int)primaryEntries, EntryArrayBytes);
        }

        var table = GuidPartitionTable.Initialize(ms, geometry);

        Assert.Equal(0, table.Count);
        var blank = new byte[EntryArrayBytes];
        Assert.Equal(blank, ms.GetBuffer().AsSpan((int)primaryEntries, EntryArrayBytes).ToArray());
        Assert.Equal(blank, ms.GetBuffer().AsSpan((int)backupEntries, EntryArrayBytes).ToArray());

        // The backup copy alone: a primary header with a broken CRC (one DiskGuid byte changed) sends the reader to it.
        var backupOnly = ms.ToArray();
        backupOnly[sectorSize + 56] ^= 0xFF;
        Assert.Equal(0, new GuidPartitionTable(new MemoryStream(backupOnly), geometry).Count);

        // The new table takes partitions, and a reader opening the disk afresh sees them.
        var index = table.Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false);
        var reopened = new GuidPartitionTable(ms, geometry);
        Assert.Equal(1, reopened.Count);
        Assert.Equal(GuidPartitionTypes.WindowsBasicData, reopened[index].GuidType);
        Assert.Equal(table[index].FirstSector, reopened[index].FirstSector);
    }

    /// <summary>
    /// The rest of a GPT header's block after HeaderSize is reserved and must be zero (UEFI 2.10, 5.3.2). A header read
    /// back from disk caches only its HeaderSize bytes, and sectors larger than 1024 bytes were written from an
    /// uninitialized array, so a header written after the table was read back (to create or delete a partition, or to
    /// repair the other copy) could carry old process memory there. Writing into a buffer full of other bytes shows it
    /// on every target framework.
    /// </summary>
    [Theory]
    [InlineData(512)]
    [InlineData(4096)]
    public void HeaderWritesZeroTheRestOfTheBlock(int sectorSize)
    {
        var written = new byte[sectorSize];
        new GptHeader(sectorSize) { HeaderLba = 1, AlternateHeaderLba = 99, PartitionEntriesLba = 2 }.WriteTo(written);

        var header = new GptHeader(sectorSize);
        Assert.True(header.ReadFrom(written));

        var block = new byte[sectorSize];
        block.AsSpan().Fill(0xCC);
        header.WriteTo(block);

        Assert.Equal(written, block);
        Assert.Equal(new byte[sectorSize - header.HeaderSize], block.AsSpan(header.HeaderSize).ToArray());
    }

    /// <summary>Which copy of a GPT is damaged, and where.</summary>
    public enum GptDamage
    {
        /// <summary>A changed byte in the backup header, so its HeaderCRC32 fails.</summary>
        BackupHeader,

        /// <summary>A changed byte in the backup entry array, so the backup's PartitionEntryArrayCRC32 fails.</summary>
        BackupEntries,

        /// <summary>A changed byte in the primary header (its fields still lead to the backup).</summary>
        PrimaryHeader,

        /// <summary>A changed byte in the primary entry array.</summary>
        PrimaryEntries,
    }

    /// <summary>
    /// Opening a writable disk with one damaged copy of its GPT rebuilds that copy from the other, where UEFI puts it
    /// (UEFI 2.10, 5.3.2): the primary at LBA 1 with its entry array at LBA 2, the backup at the primary's AlternateLBA
    /// with its array just before it, each pointing at the other. Nothing else on the disk may change. Rebuilding the
    /// backup used to put its array 16384 sectors before the header, over the data there, or before the start of a
    /// small disk with 4096-byte sectors, and its header pointed to itself.
    /// </summary>
    [Theory]
    [InlineData(512, GptDamage.BackupHeader)]
    [InlineData(512, GptDamage.BackupEntries)]
    [InlineData(512, GptDamage.PrimaryHeader)]
    [InlineData(512, GptDamage.PrimaryEntries)]
    [InlineData(4096, GptDamage.BackupHeader)]
    [InlineData(4096, GptDamage.BackupEntries)]
    [InlineData(4096, GptDamage.PrimaryHeader)]
    [InlineData(4096, GptDamage.PrimaryEntries)]
    public void OpeningRebuildsADamagedCopyInPlace(int sectorSize, GptDamage damage)
    {
        const long Capacity = 16 * 1024 * 1024;
        var lastLba = (Capacity / sectorSize) - 1;
        var ms = PatternDisk(Capacity);
        var geometry = Geometry.FromCapacity(Capacity, sectorSize);
        var table = GuidPartitionTable.Initialize(ms, geometry);
        table.Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false);
        table.Create(1024 * 1024, WellKnownPartitionType.Linux, false);
        var intact = ms.ToArray();

        var damaged = damage switch
        {
            GptDamage.BackupHeader => (lastLba * sectorSize) + 56,
            GptDamage.BackupEntries => ((lastLba - (EntryArrayBytes / sectorSize)) * sectorSize) + 32,
            GptDamage.PrimaryHeader => sectorSize + 56,
            _ => (2 * sectorSize) + 32,
        };
        ms.GetBuffer()[damaged] ^= 0xFF;

        Assert.Equal(2, new GuidPartitionTable(ms, geometry).Count);
        AssertSameBytes(intact, ms.ToArray());
        AssertMirroredHeaders(ms.GetBuffer(), sectorSize, lastLba);
    }

    /// <summary>
    /// Writing the table keeps the backup header at its own LBA, the primary's AlternateLBA, as the entry array that
    /// header describes. That is not the last sector of the stream on a disk grown without moving its backup (the case
    /// opening already allows for), nor on a stream whose length is not a whole number of sectors. The header used to
    /// be written to the end of the stream, leaving the real backup stale and the one at the end pointing elsewhere.
    /// </summary>
    [Theory]
    [InlineData(512, true)]
    [InlineData(512, false)]
    [InlineData(4096, true)]
    [InlineData(4096, false)]
    public void WritesKeepTheBackupAtItsOwnLba(int sectorSize, bool grown)
    {
        const long Capacity = 16 * 1024 * 1024;
        var lastLba = (Capacity / sectorSize) - 1;
        var geometry = Geometry.FromCapacity(Capacity, sectorSize);
        var ms = PatternDisk(grown ? Capacity : Capacity + (sectorSize / 2));
        GuidPartitionTable.Initialize(ms, geometry).Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false);
        if (grown)
        {
            var before = ms.ToArray();
            ms = PatternDisk(Capacity + (8 * 1024 * 1024));
            Array.Copy(before, ms.GetBuffer(), before.Length);
        }

        var tail = ms.ToArray().AsSpan((int)((lastLba + 1) * sectorSize)).ToArray();
        var table = new GuidPartitionTable(ms, Geometry.FromCapacity(ms.Length, sectorSize));
        table.Create(1024 * 1024, WellKnownPartitionType.Linux, false);

        AssertMirroredHeaders(ms.GetBuffer(), sectorSize, lastLba);
        Assert.Equal(tail, ms.ToArray().AsSpan((int)((lastLba + 1) * sectorSize)).ToArray());

        // The backup copy alone: a primary header with a broken CRC (one DiskGuid byte changed) sends the reader to it.
        var backupOnly = ms.ToArray();
        backupOnly[sectorSize + 56] ^= 0xFF;
        Assert.Equal(2, new GuidPartitionTable(new MemoryStream(backupOnly, false), geometry).Count);
    }

    /// <summary>How a backup GPT that is valid by its own CRCs fails to mirror the primary.</summary>
    public enum BackupFault
    {
        /// <summary>What the old rebuild wrote: pointing to itself, its entry array 16384 sectors before it.</summary>
        OldRebuild,

        /// <summary>Pointing to itself, with its entry array in place.</summary>
        PointsToItself,

        /// <summary>Pointing back to the primary, its entry array 16384 sectors before it, in usable space.</summary>
        ArrayInUsableSpace,
    }

    /// <summary>
    /// A backup that is valid by its own CRCs but does not mirror the primary (it does not point back to it, or keeps
    /// its entry array outside the space between the last usable LBA and itself, UEFI 2.10, 5.3.1 and 5.3.2) is rebuilt
    /// from the primary. The old rebuild left such a backup on disks with 512-byte sectors; kept, it made every later
    /// write put the array over the data there again, and an array in the usable space would steer writes into
    /// partitions. When the primary is damaged too, the primary rebuilt from that backup must still be at LBA 1.
    /// </summary>
    [Theory]
    [InlineData(BackupFault.OldRebuild, false)]
    [InlineData(BackupFault.OldRebuild, true)]
    [InlineData(BackupFault.PointsToItself, false)]
    [InlineData(BackupFault.PointsToItself, true)]
    [InlineData(BackupFault.ArrayInUsableSpace, false)]
    [InlineData(BackupFault.ArrayInUsableSpace, true)]
    public void OpeningRepairsABackupThatDoesNotMirrorThePrimary(BackupFault fault, bool primaryDamaged)
    {
        const int SectorSize = 512;
        const long Capacity = 16 * 1024 * 1024;
        var lastLba = (Capacity / SectorSize) - 1;
        var geometry = Geometry.FromCapacity(Capacity, SectorSize);
        var ms = PatternDisk(Capacity);
        GuidPartitionTable.Initialize(ms, geometry).Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false);

        // The faulty backup, its CRCs valid: an array copied 16384 sectors before the header, and the header pointing
        // there, or to itself, or both.
        var disk = ms.GetBuffer();
        var backup = HeaderAt(disk, lastLba, SectorSize);
        if (fault != BackupFault.PointsToItself)
        {
            var array = (int)((lastLba - (EntryArrayBytes / SectorSize)) * SectorSize);
            Array.Copy(disk, array, disk, (int)((lastLba - 16384) * SectorSize), EntryArrayBytes);
            backup.PartitionEntriesLba = lastLba - 16384;
        }

        if (fault != BackupFault.ArrayInUsableSpace)
        {
            backup.AlternateHeaderLba = lastLba;
        }

        backup.WriteTo(disk.AsSpan((int)(lastLba * SectorSize), SectorSize));
        if (primaryDamaged)
        {
            disk[SectorSize + 56] ^= 0xFF;
        }

        var stray = disk.AsSpan((int)((lastLba - 16384) * SectorSize), EntryArrayBytes).ToArray();

        var table = new GuidPartitionTable(ms, geometry);
        Assert.Equal(1, table.Count);
        AssertMirroredHeaders(ms.GetBuffer(), SectorSize, lastLba);

        table.Create(1024 * 1024, WellKnownPartitionType.Linux, false);
        AssertMirroredHeaders(ms.GetBuffer(), SectorSize, lastLba);
        Assert.Equal(stray, ms.GetBuffer().AsSpan((int)((lastLba - 16384) * SectorSize), EntryArrayBytes).ToArray());
        Assert.Equal(2, new GuidPartitionTable(ms, geometry).Count);
    }

    /// <summary>
    /// A primary header is valid only at the LBA it names (UEFI 2.10, 5.3.2: MyLBA), and the primary is at LBA 1. The
    /// old rebuild of a primary from a backup that pointed to itself wrote one at LBA 1 naming the last LBA, which
    /// firmware and Linux reject; opening rebuilds it from the backup.
    /// </summary>
    [Fact]
    public void OpeningRepairsAPrimaryThatIsNotAtItsOwnLba()
    {
        const int SectorSize = 512;
        const long Capacity = 16 * 1024 * 1024;
        var lastLba = (Capacity / SectorSize) - 1;
        var geometry = Geometry.FromCapacity(Capacity, SectorSize);
        var ms = PatternDisk(Capacity);
        GuidPartitionTable.Initialize(ms, geometry).Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false);
        var intact = ms.ToArray();

        var primary = HeaderAt(ms.GetBuffer(), 1, SectorSize);
        primary.HeaderLba = lastLba;
        primary.WriteTo(ms.GetBuffer().AsSpan(SectorSize, SectorSize));

        Assert.Equal(1, new GuidPartitionTable(ms, geometry).Count);
        AssertSameBytes(intact, ms.ToArray());
    }

    /// <summary>
    /// When both copies are valid but list different partitions, as after an interrupted update, the table is the
    /// primary's, as EDK2 and Linux read it. The backup's entries used to replace the primary's (under the primary's
    /// header), and the next write copied them into the primary.
    /// </summary>
    [Fact]
    public void OpeningKeepsThePrimaryEntriesWhenBothCopiesAreValid()
    {
        const int SectorSize = 512;
        const long Capacity = 16 * 1024 * 1024;
        var geometry = Geometry.FromCapacity(Capacity, SectorSize);
        var ms = PatternDisk(Capacity);
        var table = GuidPartitionTable.Initialize(ms, geometry);
        table.Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false);
        var backupStart = (int)(Capacity - SectorSize - EntryArrayBytes);
        var olderBackup = ms.ToArray().AsSpan(backupStart).ToArray();
        table.Create(1024 * 1024, WellKnownPartitionType.Linux, false);
        olderBackup.CopyTo(ms.GetBuffer().AsSpan(backupStart));

        var reopened = new GuidPartitionTable(ms, geometry);
        Assert.Equal(2, reopened.Count);

        reopened.Create(1024 * 1024, WellKnownPartitionType.WindowsFat, false);
        Assert.Equal(3, new GuidPartitionTable(ms, geometry).Count);
        var backupOnly = ms.ToArray();
        backupOnly[SectorSize + 56] ^= 0xFF;
        Assert.Equal(3, new GuidPartitionTable(new MemoryStream(backupOnly, false), geometry).Count);
    }

    /// <summary>
    /// Writes update the backup copy before the primary (UEFI asks for it, and gdisk's SaveGPTData does it), and
    /// Initialize writes the protective MBR last, as gdisk does. An interrupted Initialize or partition change then
    /// leaves the previous primary, and so the previous table, readable.
    /// </summary>
    [Theory]
    [InlineData(512)]
    [InlineData(4096)]
    public void WritesUpdateTheBackupBeforeThePrimary(int sectorSize)
    {
        const long Capacity = 16 * 1024 * 1024;
        var geometry = Geometry.FromCapacity(Capacity, sectorSize);
        var disk = new WriteLog();
        disk.SetLength(Capacity);

        var table = GuidPartitionTable.Initialize(disk, geometry);
        Assert.Equal(new[] { "backup", "primary", "MBR" }, WrittenRegions(disk, sectorSize, Capacity));

        disk.Writes.Clear();
        table.Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false);
        Assert.Equal(new[] { "backup", "primary" }, WrittenRegions(disk, sectorSize, Capacity));
    }

    /// <summary>A read-only disk with a damaged copy is read from the other copy, and nothing is written.</summary>
    [Theory]
    [InlineData(GptDamage.BackupHeader)]
    [InlineData(GptDamage.PrimaryHeader)]
    public void OpeningReadOnlyRepairsNothing(GptDamage damage)
    {
        const long Capacity = 16 * 1024 * 1024;
        var geometry = Geometry.FromCapacity(Capacity, 512);
        var ms = PatternDisk(Capacity);
        GuidPartitionTable.Initialize(ms, geometry).Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false);
        var bytes = ms.ToArray();
        bytes[(damage == GptDamage.BackupHeader ? Capacity - 512 : 512) + 56] ^= 0xFF;
        var damaged = (byte[])bytes.Clone();

        Assert.Equal(1, new GuidPartitionTable(new MemoryStream(bytes, false), geometry).Count);
        AssertSameBytes(damaged, bytes);
    }

    /// <summary>With both copies damaged there is no table to read, and opening writes nothing.</summary>
    [Fact]
    public void OpeningWithBothCopiesDamagedFailsWithoutWriting()
    {
        const long Capacity = 16 * 1024 * 1024;
        var geometry = Geometry.FromCapacity(Capacity, 512);
        var ms = PatternDisk(Capacity);
        GuidPartitionTable.Initialize(ms, geometry).Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false);
        ms.GetBuffer()[512 + 56] ^= 0xFF;
        ms.GetBuffer()[Capacity - 512 + 56] ^= 0xFF;
        var damaged = ms.ToArray();

        Assert.Throws<IOException>(() => new GuidPartitionTable(ms, geometry));
        AssertSameBytes(damaged, ms.ToArray());
    }

    private const int EntryArrayBytes = 128 * 128;

    /// <summary>A disk of <paramref name="length"/> bytes, filled with a pattern that writes would disturb.</summary>
    private static MemoryStream PatternDisk(long length)
    {
        var ms = new MemoryStream();
        ms.SetLength(length);
        var bytes = ms.GetBuffer();
        for (var i = 0; i < length; i++)
        {
            bytes[i] = (byte)(0x5A ^ (i * 7));
        }

        return ms;
    }

    private static GptHeader HeaderAt(byte[] disk, long lba, int sectorSize)
    {
        var header = new GptHeader(sectorSize);
        var block = disk.AsSpan((int)(lba * sectorSize), sectorSize);
        Assert.True(header.ReadFrom(block), $"No valid GPT header at LBA {lba}");
        return header;
    }

    /// <summary>
    /// Both headers where UEFI 2.10, 5.3.2 puts them, each pointing at the other: the primary at LBA 1 with its entry
    /// array at LBA 2, the backup at <paramref name="lastLba"/> with its array in the sectors just before it.
    /// </summary>
    private static void AssertMirroredHeaders(byte[] disk, int sectorSize, long lastLba)
    {
        var primary = HeaderAt(disk, 1, sectorSize);
        var backup = HeaderAt(disk, lastLba, sectorSize);
        Assert.Equal(1, primary.HeaderLba);
        Assert.Equal(lastLba, primary.AlternateHeaderLba);
        Assert.Equal(2, primary.PartitionEntriesLba);
        Assert.Equal(lastLba, backup.HeaderLba);
        Assert.Equal(1, backup.AlternateHeaderLba);
        Assert.Equal(lastLba - (EntryArrayBytes / sectorSize), backup.PartitionEntriesLba);
        Assert.Equal(primary.EntriesCrc, backup.EntriesCrc);
    }

    /// <summary>Compares two disk images without the cost of element-wise comparison on .NET Framework.</summary>
    private static void AssertSameBytes(byte[] expected, byte[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        if (!expected.AsSpan().SequenceEqual(actual))
        {
            var i = 0;
            while (expected[i] == actual[i])
            {
                i++;
            }

            Assert.Fail($"The disk changed at byte {i}");
        }
    }

    /// <summary>The GPT regions <paramref name="disk"/>'s writes went to, in order, repeats folded.</summary>
    private static string[] WrittenRegions(WriteLog disk, int sectorSize, long capacity)
    {
        var firstBackupLba = (capacity / sectorSize) - 1 - (EntryArrayBytes / sectorSize);
        var regions = new List<string>();
        foreach (var position in disk.Writes)
        {
            var lba = position / sectorSize;
            var region = lba == 0 ? "MBR" : lba >= firstBackupLba ? "backup" : "primary";
            if (regions.Count == 0 || regions[regions.Count - 1] != region)
            {
                regions.Add(region);
            }
        }

        return regions.ToArray();
    }

    /// <summary>A memory stream that records the position of every write.</summary>
    private sealed class WriteLog : MemoryStream
    {
        public List<long> Writes { get; } = new();

        public override void Write(byte[] buffer, int offset, int count)
        {
            Writes.Add(Position);
            base.Write(buffer, offset, count);
        }

#if NETCOREAPP
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Writes.Add(Position);
            base.Write(buffer);
        }
#endif

        public override void WriteByte(byte value)
        {
            Writes.Add(Position);
            base.WriteByte(value);
        }
    }
}
