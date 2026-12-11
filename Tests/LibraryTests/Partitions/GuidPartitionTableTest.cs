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
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using DiscUtils;
using DiscUtils.Internal;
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

    /// <summary>
    /// GPT names occupy 72 bytes. Valid names round-trip and clear unused bytes, while oversized names leave
    /// the entire buffer unchanged, including adjacent entries. Supplementary characters occupy two code units.
    /// </summary>
    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(35, false)]
    [InlineData(36, false)]
    [InlineData(37, false)]
    [InlineData(34, true)]
    [InlineData(35, true)]
    public void PartitionNameSerializationIsBounded(int asciiCount, bool supplementary)
    {
        var name = asciiCount < 0 ? null : new string('x', asciiCount) + (supplementary ? "\U0001F600" : string.Empty);
        var entry = new GptEntry
        {
            PartitionType = GuidPartitionTypes.WindowsBasicData,
            Identity = Guid.NewGuid(),
            FirstUsedLogicalBlock = 100,
            LastUsedLogicalBlock = 200,
            Name = name,
        };
        var buffer = new byte[256];
        buffer.AsSpan().Fill(0xCC);
        var before = (byte[])buffer.Clone();

        if (name is { Length: > 36 })
        {
            Assert.Throws<ArgumentException>(() => entry.WriteTo(buffer));
            Assert.Equal(before, buffer);
            return;
        }

        entry.WriteTo(buffer);
        var actual = new GptEntry();
        actual.ReadFrom(buffer);
        Assert.Equal(name ?? string.Empty, actual.Name);
        var nameBytes = (name?.Length ?? 0) * 2;
        Assert.Equal(new byte[72 - nameBytes], buffer.AsSpan(56 + nameBytes, 72 - nameBytes).ToArray());
        Assert.Equal(before.AsSpan(128).ToArray(), buffer.AsSpan(128).ToArray());
    }

    /// <summary>
    /// Rejecting an oversized name in a free slot must preserve the following occupied entry, both in memory
    /// and on disk. A subsequent valid create must still succeed, including after reopening from either copy.
    /// </summary>
    [Theory]
    [InlineData(512)]
    [InlineData(4096)]
    public void RejectedPartitionNameDoesNotModifyTheTable(int sectorSize)
    {
        const long Capacity = 16 * 1024 * 1024;
        using var disk = new MemoryStream();
        disk.SetLength(Capacity);
        var geometry = Geometry.FromCapacity(Capacity, sectorSize);
        var table = GuidPartitionTable.Initialize(disk, geometry);
        var first = table.FirstUsableSector;
        var next = first + 100;
        var secondType = Guid.NewGuid();
        table.Create(first, first + 99, GuidPartitionTypes.WindowsBasicData, 0, "First");
        table.Create(next, next + 99, secondType, 0, "Second");
        table.Delete(0);
        var before = disk.ToArray();

        Assert.Throws<ArgumentException>(() => table.Create(first, first + 99,
            GuidPartitionTypes.WindowsBasicData, 0, new string('x', 37)));
        AssertSameBytes(before, disk.ToArray());
        Assert.Equal(1, table.Count);
        Assert.Equal(next, table[0].FirstSector);
        Assert.Equal(secondType, table[0].GuidType);

        table.Create(first, first + 99, GuidPartitionTypes.WindowsBasicData, 0, new string('x', 36));
        Assert.Equal(2, table.Count);
        var reopened = new GuidPartitionTable(disk, geometry);
        Assert.Equal(2, reopened.Count);
        Assert.Equal(next, reopened[1].FirstSector);
        Assert.Equal(secondType, reopened[1].GuidType);
        var backupOnly = disk.ToArray();
        backupOnly[sectorSize + 56] ^= 0xFF;
        using var backupStream = new MemoryStream(backupOnly, false);
        var recovered = new GuidPartitionTable(backupStream, geometry);
        Assert.Equal(2, recovered.Count);
        Assert.Equal(next, recovered[1].FirstSector);
        Assert.Equal(secondType, recovered[1].GuidType);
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
    /// Writes go to the backup copy before the primary (UEFI asks for it, and gdisk's SaveGPTData does it), and
    /// Initialize writes the protective MBR last, as gdisk does. This is the order of the writes to the stream; what an
    /// interruption leaves is checked in <see cref="AnInterruptedUpdateLeavesTheOldOrTheNewTable"/>.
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

    /// <summary>How a backup GPT, valid by itself, differs in structure from the primary.</summary>
    public enum Incompatibility
    {
        /// <summary>It describes 64 of the primary's 128 entries.</summary>
        EntryCount,

        /// <summary>It describes 128 entries of 256 bytes, against the primary's 128 of 128.</summary>
        EntrySize,

        /// <summary>It has another revision.</summary>
        Revision,

        /// <summary>It has another HeaderSize.</summary>
        HeaderSize,

        /// <summary>It names another disk.</summary>
        DiskGuid,

        /// <summary>It has another usable range.</summary>
        UsableRange,

        /// <summary>The primary describes 256 entries (32 KiB), the backup 128 (16 KiB).</summary>
        PrimaryHasMoreEntries,
    }

    /// <summary>
    /// A backup that is valid by its own CRCs and in the right place, but describes another structure than the primary
    /// (entry count or size, disk, usable range), is rebuilt from the primary. Only differing partitions are a matter
    /// of preferring the primary. Kept, a backup describing a smaller array than the primary's would get the primary's
    /// array written over its header and past the end of the disk.
    /// </summary>
    [Theory]
    [InlineData(Incompatibility.EntryCount)]
    [InlineData(Incompatibility.EntrySize)]
    [InlineData(Incompatibility.Revision)]
    [InlineData(Incompatibility.HeaderSize)]
    [InlineData(Incompatibility.DiskGuid)]
    [InlineData(Incompatibility.UsableRange)]
    [InlineData(Incompatibility.PrimaryHasMoreEntries)]
    public void OpeningRebuildsAStructurallyIncompatibleBackup(Incompatibility kind)
    {
        const int SectorSize = 512;
        const long Capacity = 16 * 1024 * 1024;
        var lastLba = (Capacity / SectorSize) - 1;
        var geometry = Geometry.FromCapacity(Capacity, SectorSize);
        var ms = PatternDisk(Capacity);
        var table = GuidPartitionTable.Initialize(ms, geometry);
        var disk = ms.GetBuffer();
        var arrayBytes = EntryArrayBytes;
        var partitions = 0;
        if (kind == Incompatibility.PrimaryHasMoreEntries)
        {
            arrayBytes = 2 * EntryArrayBytes;
            Array.Clear(disk, 2 * SectorSize, arrayBytes);
            RewriteHeader(disk, 1, SectorSize, h =>
            {
                h.PartitionEntryCount = 256;
                h.FirstUsable = 2 + (arrayBytes / SectorSize);
                h.LastUsable = lastLba - (arrayBytes / SectorSize) - 1;
                h.EntriesCrc = ArrayCrc(disk, 2, SectorSize, arrayBytes);
            });
            RewriteHeader(disk, lastLba, SectorSize, h =>
            {
                h.FirstUsable = 2 + (arrayBytes / SectorSize);
                h.LastUsable = lastLba - (arrayBytes / SectorSize) - 1;
            });
        }
        else
        {
            table.Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false);
            partitions = 1;
            if (kind == Incompatibility.EntrySize)
            {
                // Room for the backup's larger array after the usable range, in both copies.
                RewriteHeader(disk, 1, SectorSize, h => h.LastUsable = lastLba - (2 * EntryArrayBytes / SectorSize) - 1);
                RewriteHeader(disk, lastLba, SectorSize, h => h.LastUsable = lastLba - (2 * EntryArrayBytes / SectorSize) - 1);
            }

            RewriteHeader(disk, lastLba, SectorSize, h =>
            {
                switch (kind)
                {
                    case Incompatibility.EntryCount:
                        h.PartitionEntryCount = 64;
                        h.EntriesCrc = ArrayCrc(disk, h.PartitionEntriesLba, SectorSize, 64 * 128);
                        break;
                    case Incompatibility.EntrySize:
                        // A 32 KiB array before the header, after a usable range both copies share.
                        h.PartitionEntrySize = 256;
                        h.PartitionEntriesLba = lastLba - (2 * EntryArrayBytes / SectorSize);
                        h.EntriesCrc = ArrayCrc(disk, h.PartitionEntriesLba, SectorSize, 2 * EntryArrayBytes);
                        break;
                    case Incompatibility.Revision:
                        h.Version++;
                        break;
                    case Incompatibility.HeaderSize:
                        h.HeaderSize = 96;
                        break;
                    case Incompatibility.DiskGuid:
                        h.DiskGuid = Guid.NewGuid();
                        break;
                    default:
                        h.LastUsable -= 8;
                        break;
                }
            });
        }

        var backupRegion = (int)((lastLba - (arrayBytes / SectorSize)) * SectorSize);
        var before = ms.ToArray();

        var reopened = new GuidPartitionTable(ms, geometry);

        Assert.Equal(partitions, reopened.Count);
        Assert.Equal(Capacity, ms.Length);
        AssertMirroredHeaders(ms.GetBuffer(), SectorSize, lastLba, arrayBytes);
        AssertSameBytes(before.AsSpan(0, backupRegion).ToArray(), ms.ToArray().AsSpan(0, backupRegion).ToArray());

        reopened.Create(1024 * 1024, WellKnownPartitionType.Linux, false);
        Assert.Equal(Capacity, ms.Length);
        AssertMirroredHeaders(ms.GetBuffer(), SectorSize, lastLba, arrayBytes);
        Assert.Equal(partitions + 1, new GuidPartitionTable(ms, geometry).Count);
    }

    /// <summary>Where a repair would have to write, if the damaged copy were trusted.</summary>
    public enum RepairDestination
    {
        /// <summary>A primary, valid by its CRCs, whose AlternateLBA is in the usable space.</summary>
        AlternateInUsableSpace,

        /// <summary>A primary, valid by its CRCs, whose AlternateLBA is past the end of the disk.</summary>
        AlternateBeyondTheDisk,

        /// <summary>A primary, valid by its CRCs, whose AlternateLBA makes LBA arithmetic wrap around.</summary>
        AlternateWrapsAround,

        /// <summary>A damaged primary, and a backup whose FirstUsableLBA leaves no room for a primary array.</summary>
        RestoredPrimaryArrayInUsableSpace,
    }

    /// <summary>
    /// Every repair layout is checked before the first write (UEFI 2.10, 5.3.1 and 5.3.2): a primary whose AlternateLBA
    /// is not past its usable space and on the disk is not taken as valid, so the backup at the last LBA restores it;
    /// and a primary restored from a backup must have room for its array before FirstUsableLBA. When no copy yields a
    /// safe layout, a copy valid by itself is still read, as Linux reads it, but nothing is written, and changing the
    /// table fails. These layouts used to get a backup or primary written into partitions, or before the disk.
    /// </summary>
    [Theory]
    [InlineData(512, RepairDestination.AlternateInUsableSpace, true)]
    [InlineData(512, RepairDestination.AlternateInUsableSpace, false)]
    [InlineData(512, RepairDestination.AlternateBeyondTheDisk, true)]
    [InlineData(512, RepairDestination.AlternateBeyondTheDisk, false)]
    [InlineData(512, RepairDestination.AlternateWrapsAround, true)]
    [InlineData(512, RepairDestination.AlternateWrapsAround, false)]
    [InlineData(512, RepairDestination.RestoredPrimaryArrayInUsableSpace, true)]
    [InlineData(4096, RepairDestination.AlternateInUsableSpace, true)]
    [InlineData(4096, RepairDestination.AlternateInUsableSpace, false)]
    [InlineData(4096, RepairDestination.AlternateBeyondTheDisk, true)]
    [InlineData(4096, RepairDestination.AlternateBeyondTheDisk, false)]
    [InlineData(4096, RepairDestination.AlternateWrapsAround, true)]
    [InlineData(4096, RepairDestination.AlternateWrapsAround, false)]
    [InlineData(4096, RepairDestination.RestoredPrimaryArrayInUsableSpace, true)]
    public void RepairsNeverWriteOutsideTheGptAreas(int sectorSize, RepairDestination destination, bool backupIntact)
    {
        const long Capacity = 16 * 1024 * 1024;
        var lastLba = (Capacity / sectorSize) - 1;
        var geometry = Geometry.FromCapacity(Capacity, sectorSize);
        var ms = PatternDisk(Capacity);
        GuidPartitionTable.Initialize(ms, geometry).Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false);
        var disk = ms.GetBuffer();
        var usable = UsableSpace(disk, sectorSize);

        switch (destination)
        {
            case RepairDestination.AlternateInUsableSpace:
                RewriteHeader(disk, 1, sectorSize, h => h.AlternateHeaderLba = lastLba / 2);
                break;
            case RepairDestination.AlternateBeyondTheDisk:
                RewriteHeader(disk, 1, sectorSize, h => h.AlternateHeaderLba = lastLba + 100);
                break;
            case RepairDestination.AlternateWrapsAround:
                RewriteHeader(disk, 1, sectorSize, h => h.AlternateHeaderLba = long.MinValue);
                break;
            default:
                RewriteHeader(disk, lastLba, sectorSize, h => h.FirstUsable = 3);
                disk[sectorSize + 56] ^= 0xFF;
                break;
        }

        if (!backupIntact)
        {
            disk[(lastLba * sectorSize) + 56] ^= 0xFF;
        }

        var damaged = ms.ToArray();
        var table = new GuidPartitionTable(ms, geometry);
        Assert.Equal(1, table.Count);
        Assert.Equal(Capacity, ms.Length);

        if (destination == RepairDestination.RestoredPrimaryArrayInUsableSpace || !backupIntact)
        {
            AssertSameBytes(damaged, ms.ToArray());
            Assert.Throws<IOException>(() => table.Create(1024 * 1024, WellKnownPartitionType.Linux, false));
            Assert.Throws<IOException>(() => table.Delete(0));
            AssertSameBytes(damaged, ms.ToArray());
            Assert.Equal(1, table.Count);
            return;
        }

        AssertMirroredHeaders(ms.GetBuffer(), sectorSize, lastLba);
        AssertSameBytes(usable, UsableSpace(ms.GetBuffer(), sectorSize));

        table.Create(1024 * 1024, WellKnownPartitionType.Linux, false);
        Assert.Equal(2, new GuidPartitionTable(ms, geometry).Count);
        AssertMirroredHeaders(ms.GetBuffer(), sectorSize, lastLba);
    }

    /// <summary>
    /// With the primary damaged and the backup at the last LBA too, the AlternateLBA read from the damaged primary is
    /// followed only past that primary's usable space. A sector inside a partition that looks like a GPT header at its
    /// own LBA (here a copy of the backup, moved) must not become the template for a new primary.
    /// </summary>
    [Fact]
    public void AHeaderInsideTheUsableSpaceIsNotTrusted()
    {
        const int SectorSize = 512;
        const long Capacity = 16 * 1024 * 1024;
        var lastLba = (Capacity / SectorSize) - 1;
        var fake = lastLba / 2;
        var geometry = Geometry.FromCapacity(Capacity, SectorSize);
        var ms = PatternDisk(Capacity);
        GuidPartitionTable.Initialize(ms, geometry).Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false);
        var disk = ms.GetBuffer();
        var arraySectors = EntryArrayBytes / SectorSize;
        Array.Copy(disk, (lastLba - arraySectors) * SectorSize, disk, (fake - arraySectors) * SectorSize, EntryArrayBytes);
        var moved = HeaderAt(disk, lastLba, SectorSize);
        moved.HeaderLba = fake;
        moved.PartitionEntriesLba = fake - arraySectors;
        moved.LastUsable = fake - arraySectors - 1;
        moved.WriteTo(disk.AsSpan((int)(fake * SectorSize), SectorSize));
        disk[(lastLba * SectorSize) + 56] ^= 0xFF;
        disk[SectorSize + 56] ^= 0xFF;
        EndianUtilities.WriteBytesLittleEndian(fake, disk, SectorSize + 32);
        var damaged = ms.ToArray();

        Assert.Throws<IOException>(() => new GuidPartitionTable(ms, geometry));
        AssertSameBytes(damaged, ms.ToArray());
    }

    /// <summary>How a damaged primary misleads the search for the backup.</summary>
    public enum DamagedPrimary
    {
        /// <summary>Its AlternateLBA names an LBA in the usable space.</summary>
        AlternateInUsableSpace,

        /// <summary>The disk was grown without moving the backup, which is still where the primary said.</summary>
        GrownDisk,

        /// <summary>
        /// The disk was grown and the GPT moved to the new end, leaving the old backup behind (valid at its LBA, but
        /// stale); the damaged primary's AlternateLBA names the old one.
        /// </summary>
        StaleBackupBeforeTheEnd,

        /// <summary>
        /// The disk was grown, and a tool moving the GPT wrote the new backup at the new end (the backup comes first)
        /// but stopped before updating the primary, which still names the old backup past its old usable space.
        /// </summary>
        BackupMovedButNotThePrimary,
    }

    /// <summary>
    /// With the primary damaged, the backup is looked for at the last LBA, as UEFI 2.10, 5.3.2 says, and only then at
    /// the AlternateLBA read from the header that failed its CRC. A header counts only if it is valid at the LBA it is
    /// found at, so a disk grown without moving its backup still opens.
    /// </summary>
    [Theory]
    [InlineData(DamagedPrimary.AlternateInUsableSpace)]
    [InlineData(DamagedPrimary.GrownDisk)]
    [InlineData(DamagedPrimary.StaleBackupBeforeTheEnd)]
    [InlineData(DamagedPrimary.BackupMovedButNotThePrimary)]
    public void ADamagedPrimaryIsRestoredFromTheBackupItCanFind(DamagedPrimary kind)
    {
        const int SectorSize = 512;
        const long Capacity = 16 * 1024 * 1024;
        var oldLastLba = (Capacity / SectorSize) - 1;
        var ms = PatternDisk(Capacity);
        GuidPartitionTable.Initialize(ms, Geometry.FromCapacity(Capacity, SectorSize))
            .Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false);
        var lastLba = oldLastLba;
        var partitions = 1;
        if (kind != DamagedPrimary.AlternateInUsableSpace)
        {
            var smaller = ms.ToArray();
            ms = PatternDisk(Capacity + (8 * 1024 * 1024));
            Array.Copy(smaller, ms.GetBuffer(), smaller.Length);
        }

        var geometry = Geometry.FromCapacity(ms.Length, SectorSize);
        var disk = ms.GetBuffer();
        if (kind is DamagedPrimary.StaleBackupBeforeTheEnd or DamagedPrimary.BackupMovedButNotThePrimary)
        {
            // Move the GPT to the new end as a partition-aware tool would, then add a partition there. For an
            // interrupted move, only the new backup is kept, and the primary stays as it was.
            var original = ms.ToArray();
            lastLba = (ms.Length / SectorSize) - 1;
            var arraySectors = EntryArrayBytes / SectorSize;
            Array.Copy(disk, 2 * SectorSize, disk, (lastLba - arraySectors) * SectorSize, EntryArrayBytes);
            RewriteHeader(disk, 1, SectorSize, h =>
            {
                h.AlternateHeaderLba = lastLba;
                h.LastUsable = lastLba - arraySectors - 1;
            });
            var moved = HeaderAt(disk, 1, SectorSize);
            moved.HeaderLba = lastLba;
            moved.AlternateHeaderLba = 1;
            moved.PartitionEntriesLba = lastLba - arraySectors;
            moved.WriteTo(disk.AsSpan((int)(lastLba * SectorSize), SectorSize));
            new GuidPartitionTable(ms, geometry).Create(1024 * 1024, WellKnownPartitionType.Linux, false);
            partitions = 2;

            if (kind == DamagedPrimary.BackupMovedButNotThePrimary)
            {
                var newBackup = (int)((lastLba - arraySectors) * SectorSize);
                Array.Copy(original, 0, disk, 0, newBackup);
            }

            // The old backup is still valid at its LBA, and lists only the first partition.
            var stale = HeaderAt(disk, oldLastLba, SectorSize);
            Assert.NotEqual(stale.EntriesCrc, HeaderAt(disk, lastLba, SectorSize).EntriesCrc);
        }

        disk[SectorSize + 56] ^= 0xFF;
        if (kind is DamagedPrimary.AlternateInUsableSpace or DamagedPrimary.StaleBackupBeforeTheEnd)
        {
            var alternate = kind == DamagedPrimary.AlternateInUsableSpace ? 20000L : oldLastLba;
            EndianUtilities.WriteBytesLittleEndian(alternate, disk, SectorSize + 32);
        }

        // The usable space as the disk had it before; a repair may widen the range, but writes none of these bytes.
        var parsed = new GptHeader(SectorSize);
        parsed.ReadFrom(ms.GetBuffer().AsSpan(SectorSize, SectorSize));
        var usableStart = (int)(parsed.FirstUsable * SectorSize);
        var usableLength = (int)((parsed.LastUsable + 1) * SectorSize) - usableStart;
        var usable = ms.ToArray().AsSpan(usableStart, usableLength).ToArray();
        var beyond = ms.ToArray().AsSpan((int)((lastLba + 1) * SectorSize)).ToArray();

        var table = new GuidPartitionTable(ms, geometry);
        Assert.Equal(partitions, table.Count);
        AssertMirroredHeaders(ms.GetBuffer(), SectorSize, lastLba);
        AssertSameBytes(usable, ms.ToArray().AsSpan(usableStart, usableLength).ToArray());
        Assert.Equal(beyond, ms.ToArray().AsSpan((int)((lastLba + 1) * SectorSize)).ToArray());

        table.Create(1024 * 1024, WellKnownPartitionType.WindowsFat, false);
        Assert.Equal(partitions + 1, new GuidPartitionTable(ms, geometry).Count);
    }

    /// <summary>
    /// The primary's entry array may start anywhere after the primary header, ending before FirstUsableLBA (UEFI 2.10,
    /// 5.3.1; gdisk's -j option moves it). Writes put it where the header says; they used to put it at LBA 2.
    /// </summary>
    [Fact]
    public void WritesKeepThePrimaryArrayWhereItsHeaderSays()
    {
        const int SectorSize = 512;
        const long Capacity = 16 * 1024 * 1024;
        const long ArrayLba = 40;
        var lastLba = (Capacity / SectorSize) - 1;
        var geometry = Geometry.FromCapacity(Capacity, SectorSize);
        var ms = PatternDisk(Capacity);
        GuidPartitionTable.Initialize(ms, geometry);
        var disk = ms.GetBuffer();
        Array.Copy(disk, 2 * SectorSize, disk, ArrayLba * SectorSize, EntryArrayBytes);
        var firstUsable = ArrayLba + (EntryArrayBytes / SectorSize);
        RewriteHeader(disk, 1, SectorSize, h =>
        {
            h.PartitionEntriesLba = ArrayLba;
            h.FirstUsable = firstUsable;
        });
        RewriteHeader(disk, lastLba, SectorSize, h => h.FirstUsable = firstUsable);
        var beforeArray = ms.ToArray().AsSpan(2 * SectorSize, (int)(ArrayLba - 2) * SectorSize).ToArray();

        new GuidPartitionTable(ms, geometry).Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false);

        AssertMirroredHeaders(ms.GetBuffer(), SectorSize, lastLba, primaryArrayLba: ArrayLba);
        Assert.Equal(beforeArray, ms.ToArray().AsSpan(2 * SectorSize, (int)(ArrayLba - 2) * SectorSize).ToArray());

        // The primary copy alone: a backup header with a broken CRC leaves only the primary.
        var primaryOnly = ms.ToArray();
        primaryOnly[(lastLba * SectorSize) + 56] ^= 0xFF;
        Assert.Equal(1, new GuidPartitionTable(new MemoryStream(primaryOnly, false), geometry).Count);
    }

    /// <summary>
    /// Initialize checks, before writing anything, that the disk holds the protective MBR, both headers, both entry
    /// arrays and at least one usable LBA. A smaller disk is refused and left as it was.
    /// </summary>
    [Theory]
    [InlineData(512)]
    [InlineData(4096)]
    public void InitializeChecksTheDiskCanHoldAGpt(int sectorSize)
    {
        var minimum = (2 * (1 + (EntryArrayBytes / sectorSize))) + 2;
        foreach (var length in new[] { (minimum - 1L) * sectorSize, ((minimum - 1L) * sectorSize) + sectorSize - 1 })
        {
            var tooSmall = PatternDisk(length);
            var before = tooSmall.ToArray();
            var geometryTooSmall = Geometry.FromCapacity(length, sectorSize);
            Assert.Throws<ArgumentException>(() => GuidPartitionTable.Initialize(tooSmall, geometryTooSmall));
            AssertSameBytes(before, tooSmall.ToArray());
        }

        var fits = PatternDisk(minimum * (long)sectorSize);
        var geometry = Geometry.FromCapacity(fits.Length, sectorSize);
        var table = GuidPartitionTable.Initialize(fits, geometry);
        Assert.Equal(table.FirstUsableSector, table.LastUsableSector);
        AssertMirroredHeaders(fits.GetBuffer(), sectorSize, minimum - 1);
        Assert.Equal(0, new GuidPartitionTable(fits, geometry).Count);
    }

    /// <summary>
    /// A HeaderSize below the 92 bytes of fields or beyond the block makes a header invalid (UEFI 2.10, 5.3.2). One
    /// beyond the block used to throw instead, which stopped the reader from trying the other copy.
    /// </summary>
    [Theory]
    [InlineData(91)]
    [InlineData(513)]
    public void HeadersWithAnImpossibleSizeAreInvalid(int headerSize)
    {
        var block = new byte[512];
        new GptHeader(512) { HeaderLba = 1, AlternateHeaderLba = 99, PartitionEntriesLba = 2 }.WriteTo(block);
        EndianUtilities.WriteBytesLittleEndian(headerSize, block, 12);
        if (headerSize <= block.Length)
        {
            // A HeaderCRC32 that matches the stated size, so only the size can make the header invalid.
            EndianUtilities.WriteBytesLittleEndian(GptHeader.CalcCrc(block.AsSpan(0, headerSize)), block, 16);
        }

        Assert.False(new GptHeader(512).ReadFrom(block));
    }

    /// <summary>
    /// Stopping Initialize, or a partition change, at every one of its writes leaves either the previous table or the
    /// new one readable, with nothing outside the GPT areas written and the stream's length unchanged; opening the
    /// disk writable then makes both copies consistent, and the table takes another partition. This checks the order
    /// of the writes to the stream; what a device persists after a power loss is beyond what a stream can show.
    /// </summary>
    [Theory]
    [InlineData(512, false)]
    [InlineData(512, true)]
    [InlineData(4096, false)]
    [InlineData(4096, true)]
    public void AnInterruptedUpdateLeavesTheOldOrTheNewTable(int sectorSize, bool initialize)
    {
        const long Capacity = 16 * 1024 * 1024;
        var lastLba = (Capacity / sectorSize) - 1;
        var geometry = Geometry.FromCapacity(Capacity, sectorSize);
        var ms = PatternDisk(Capacity);
        var earlier = GuidPartitionTable.Initialize(ms, geometry);
        earlier.Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false);
        earlier.Create(1024 * 1024, WellKnownPartitionType.Linux, false);
        var before = ms.ToArray();
        var usable = UsableSpace(before, sectorSize);
        var (oldCount, newCount) = initialize ? (2, 0) : (2, 3);

        var sawNew = false;
        for (var writes = 0; ; writes++)
        {
            var disk = new FailingDisk(before, writes);
            var completed = true;
            try
            {
                if (initialize)
                {
                    GuidPartitionTable.Initialize(disk, geometry);
                }
                else
                {
                    var opened = new GuidPartitionTable(disk, geometry);
                    opened.Create(1024 * 1024, WellKnownPartitionType.WindowsFat, false);
                }
            }
            catch (IOException)
            {
                completed = false;
            }

            var after = disk.ToArray();
            Assert.Equal(before.Length, after.Length);
            AssertSameBytes(usable, UsableSpace(after, sectorSize));

            var count = new GuidPartitionTable(new MemoryStream(after, false), geometry).Count;
            var expected = sawNew ? newCount : oldCount;
            Assert.True(count == expected || count == newCount, $"{count} partitions after {writes} writes");
            sawNew |= count == newCount;

            // Both copies can be valid and list different partitions (the backup was written, the primary not); the
            // primary's are the table, and the next write puts them in both copies.
            var repaired = new MemoryStream();
            repaired.Write(after, 0, after.Length);
            var table = new GuidPartitionTable(repaired, geometry);
            Assert.Equal(count, table.Count);
            table.Create(512 * 1024, WellKnownPartitionType.WindowsNtfs, false);
            AssertMirroredHeaders(repaired.GetBuffer(), sectorSize, lastLba);
            Assert.Equal(count + 1, new GuidPartitionTable(repaired, geometry).Count);

            if (completed)
            {
                Assert.Equal(newCount, count);
                break;
            }
        }
    }

    /// <summary>A repair that opening a writable disk makes.</summary>
    public enum Repair
    {
        /// <summary>The primary header is damaged: the primary is restored from the backup.</summary>
        Primary,

        /// <summary>The backup header is damaged: the backup is rebuilt from the primary.</summary>
        Backup,

        /// <summary>
        /// The primary header is damaged and the backup is malformed (pointing to itself, as an older DiscUtils left
        /// it), with its entry array where part of the rebuilt backup's array goes: both are written, and the
        /// malformed backup is the only readable copy until the primary is restored.
        /// </summary>
        BothWithTheSurvivorInTheWay,
    }

    /// <summary>
    /// Repairs made when opening a writable disk, stopped at each of their writes: the disk must stay readable with the
    /// same table, nothing outside the GPT areas may change, the length must not change, and opening it again must
    /// finish the repair. When only one copy is readable, the independent primary is restored before anything that
    /// could overlap that copy is written.
    /// </summary>
    [Theory]
    [InlineData(512, Repair.Primary)]
    [InlineData(512, Repair.Backup)]
    [InlineData(512, Repair.BothWithTheSurvivorInTheWay)]
    [InlineData(4096, Repair.Primary)]
    [InlineData(4096, Repair.Backup)]
    [InlineData(4096, Repair.BothWithTheSurvivorInTheWay)]
    public void AnInterruptedRepairLeavesTheDiskReadable(int sectorSize, Repair repair)
    {
        const long Capacity = 16 * 1024 * 1024;
        var lastLba = (Capacity / sectorSize) - 1;
        var arraySectors = EntryArrayBytes / sectorSize;
        var geometry = Geometry.FromCapacity(Capacity, sectorSize);
        var ms = PatternDisk(Capacity);
        GuidPartitionTable.Initialize(ms, geometry).Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false);
        var disk = ms.GetBuffer();
        if (repair == Repair.BothWithTheSurvivorInTheWay)
        {
            var survivorArray = lastLba - arraySectors - (arraySectors / 2);
            Array.Copy(disk, (lastLba - arraySectors) * sectorSize, disk, survivorArray * sectorSize, EntryArrayBytes);
            RewriteHeader(disk, lastLba, sectorSize, h =>
            {
                h.AlternateHeaderLba = lastLba;
                h.PartitionEntriesLba = survivorArray;
            });
        }

        disk[(repair == Repair.Backup ? lastLba * sectorSize : sectorSize) + 56] ^= 0xFF;
        var before = ms.ToArray();
        var usableStart = (int)((2 + arraySectors) * sectorSize);
        var usableLength = (int)((lastLba - arraySectors) * sectorSize) - usableStart;
        var usable = before.AsSpan(usableStart, usableLength).ToArray();

        for (var writes = 0; ; writes++)
        {
            var failing = new FailingDisk(before, writes);
            var completed = true;
            try
            {
                _ = new GuidPartitionTable(failing, geometry);
            }
            catch (IOException)
            {
                completed = false;
            }

            var after = failing.ToArray();
            Assert.Equal(before.Length, after.Length);
            AssertSameBytes(usable, after.AsSpan(usableStart, usableLength).ToArray());
            Assert.Equal(1, new GuidPartitionTable(new MemoryStream(after, false), geometry).Count);

            var repaired = new MemoryStream();
            repaired.Write(after, 0, after.Length);
            var table = new GuidPartitionTable(repaired, geometry);
            Assert.Equal(1, table.Count);
            AssertMirroredHeaders(repaired.GetBuffer(), sectorSize, lastLba);
            table.Create(512 * 1024, WellKnownPartitionType.Linux, false);
            Assert.Equal(2, new GuidPartitionTable(repaired, geometry).Count);

            if (completed)
            {
                break;
            }
        }
    }

    /// <summary>
    /// With the primary damaged and the only readable copy keeping its entry array where the restored primary's array
    /// would go (here from LBA 3, overlapping LBA 2 onwards), no destination can be written first without touching
    /// that copy: nothing is repaired, the table is read from it, and changing the table fails.
    /// </summary>
    [Fact]
    public void ASurvivorInThePrimarysPlaceIsNotRepairedOver()
    {
        const int SectorSize = 512;
        const long Capacity = 16 * 1024 * 1024;
        var lastLba = (Capacity / SectorSize) - 1;
        var geometry = Geometry.FromCapacity(Capacity, SectorSize);
        var ms = PatternDisk(Capacity);
        GuidPartitionTable.Initialize(ms, geometry).Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false);
        var disk = ms.GetBuffer();
        Array.Copy(disk, 2 * SectorSize, disk, 3 * SectorSize, EntryArrayBytes);
        RewriteHeader(disk, lastLba, SectorSize, h => h.PartitionEntriesLba = 3);
        disk[SectorSize + 56] ^= 0xFF;
        var damaged = ms.ToArray();

        var table = new GuidPartitionTable(ms, geometry);
        Assert.Equal(1, table.Count);
        Assert.Throws<IOException>(() => table.Create(1024 * 1024, WellKnownPartitionType.Linux, false));
        AssertSameBytes(damaged, ms.ToArray());
    }

    /// <summary>Where a partition overlaps the GPT's own areas.</summary>
    public enum PartitionOverlap
    {
        /// <summary>Over the backup's entry array (an older DiscUtils could place one there).</summary>
        BackupArray,

        /// <summary>Over the backup header.</summary>
        BackupHeader,

        /// <summary>Over the primary's entry array.</summary>
        PrimaryArray,

        /// <summary>From the usable space to LBA 0xFFFFFFFFFFFFFFFF, -1 when read as a signed number.</summary>
        EndsAtTheLargestLba,
    }

    /// <summary>
    /// A partition that extends over either copy's header or entry array would be overwritten by any GPT write there,
    /// whatever the declared usable range says. Such a table, as an older DiscUtils could leave it, is read, but
    /// neither repaired nor changed. LBAs are unsigned, as in UEFI.
    /// </summary>
    [Theory]
    [InlineData(PartitionOverlap.BackupArray, null)]
    [InlineData(PartitionOverlap.BackupArray, GptDamage.BackupHeader)]
    [InlineData(PartitionOverlap.BackupArray, GptDamage.PrimaryHeader)]
    [InlineData(PartitionOverlap.BackupHeader, null)]
    [InlineData(PartitionOverlap.BackupHeader, GptDamage.BackupEntries)]
    [InlineData(PartitionOverlap.PrimaryArray, null)]
    [InlineData(PartitionOverlap.PrimaryArray, GptDamage.PrimaryHeader)]
    [InlineData(PartitionOverlap.EndsAtTheLargestLba, null)]
    public void PartitionsOverTheGptMakeItReadOnly(PartitionOverlap overlap, GptDamage? damage)
    {
        const int SectorSize = 512;
        const long Capacity = 16 * 1024 * 1024;
        var lastLba = (Capacity / SectorSize) - 1;
        var arraySectors = EntryArrayBytes / SectorSize;
        var geometry = Geometry.FromCapacity(Capacity, SectorSize);
        var ms = PatternDisk(Capacity);
        GuidPartitionTable.Initialize(ms, geometry);
        var (first, last) = overlap switch
        {
            PartitionOverlap.BackupArray => (lastLba - arraySectors - 10, lastLba - arraySectors + 5),
            PartitionOverlap.BackupHeader => (lastLba - 2, lastLba),
            PartitionOverlap.PrimaryArray => (20L, 40L),
            _ => (1000L, -1L),
        };
        var disk = ms.GetBuffer();
        AddRawPartition(disk, SectorSize, lastLba, first, last);
        if (damage is { } d)
        {
            disk[d switch
            {
                GptDamage.BackupHeader => (lastLba * SectorSize) + 56,
                GptDamage.BackupEntries => ((lastLba - arraySectors) * SectorSize) + 32,
                _ => SectorSize + 56,
            }] ^= 0xFF;
        }

        var before = ms.ToArray();
        var table = new GuidPartitionTable(ms, geometry);
        Assert.Equal(1, table.Count);
        Assert.Throws<IOException>(() => table.Create(1024 * 1024, WellKnownPartitionType.Linux, false));
        Assert.Throws<IOException>(() => table.Delete(0));
        AssertSameBytes(before, ms.ToArray());
    }

    /// <summary>
    /// A backup found away from the last LBA, through the AlternateLBA of a primary that failed its CRC, is used for an
    /// automatic repair only if the damaged primary's own entry array matches it. With that array damaged too, the
    /// table is still read from the backup, but nothing is written.
    /// </summary>
    [Fact]
    public void AnUncorroboratedBackupAwayFromTheEndIsOnlyRead()
    {
        const int SectorSize = 512;
        const long Capacity = 16 * 1024 * 1024;
        var ms = PatternDisk(Capacity);
        GuidPartitionTable.Initialize(ms, Geometry.FromCapacity(Capacity, SectorSize))
            .Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false);
        var smaller = ms.ToArray();
        ms = PatternDisk(Capacity + (8 * 1024 * 1024));
        Array.Copy(smaller, ms.GetBuffer(), smaller.Length);
        var geometry = Geometry.FromCapacity(ms.Length, SectorSize);
        var disk = ms.GetBuffer();
        disk[SectorSize + 56] ^= 0xFF;
        disk[(2 * SectorSize) + 32] ^= 0xFF;
        var damaged = ms.ToArray();

        var table = new GuidPartitionTable(ms, geometry);
        Assert.Equal(1, table.Count);
        Assert.Throws<IOException>(() => table.Create(1024 * 1024, WellKnownPartitionType.Linux, false));
        AssertSameBytes(damaged, ms.ToArray());
    }

    /// <summary>
    /// When the primary header passed its CRC but its entry array did not, the AlternateLBA it names is as trustworthy
    /// as in a valid primary: on a disk grown without moving its backup, the backup found there restores the primary if
    /// both headers name the same table (the same PartitionEntryArrayCRC32). A backup with another table is only read.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AValidPrimaryHeaderVouchesForTheBackupItNames(bool sameTable)
    {
        const int SectorSize = 512;
        const long Capacity = 16 * 1024 * 1024;
        var oldLastLba = (Capacity / SectorSize) - 1;
        var ms = PatternDisk(Capacity);
        GuidPartitionTable.Initialize(ms, Geometry.FromCapacity(Capacity, SectorSize))
            .Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false);
        var smaller = ms.ToArray();
        ms = PatternDisk(Capacity + (8 * 1024 * 1024));
        Array.Copy(smaller, ms.GetBuffer(), smaller.Length);
        var geometry = Geometry.FromCapacity(ms.Length, SectorSize);
        var disk = ms.GetBuffer();
        if (!sameTable)
        {
            // The backup at the old end lists another table, valid by itself.
            var backup = HeaderAt(disk, oldLastLba, SectorSize);
            disk[(backup.PartitionEntriesLba * SectorSize) + 16] ^= 0xFF;
            RewriteHeader(disk, oldLastLba, SectorSize, h =>
                h.EntriesCrc = ArrayCrc(disk, h.PartitionEntriesLba, SectorSize, EntryArrayBytes));
        }

        disk[(2 * SectorSize) + 32] ^= 0xFF;
        var damaged = ms.ToArray();

        var table = new GuidPartitionTable(ms, geometry);
        Assert.Equal(1, table.Count);
        if (sameTable)
        {
            AssertMirroredHeaders(ms.GetBuffer(), SectorSize, oldLastLba);
            table.Create(1024 * 1024, WellKnownPartitionType.Linux, false);
            Assert.Equal(2, new GuidPartitionTable(ms, geometry).Count);
        }
        else
        {
            Assert.Throws<IOException>(() => table.Create(1024 * 1024, WellKnownPartitionType.Linux, false));
            AssertSameBytes(damaged, ms.ToArray());
        }
    }

    /// <summary>How a new partition would come to overlap the GPT's own areas.</summary>
    public enum NewPartitionOverTheGpt
    {
        /// <summary>An explicit range over the backup's entry array.</summary>
        ExplicitRange,

        /// <summary>A size that fits only by reaching into the backup's entry array.</summary>
        SizeReachingTheBackup,
    }

    /// <summary>
    /// No new partition may cover either copy's header or entry array: the next GPT write would overwrite its data.
    /// Creating one fails and writes nothing, and the table stays usable.
    /// </summary>
    [Theory]
    [InlineData(NewPartitionOverTheGpt.ExplicitRange)]
    [InlineData(NewPartitionOverTheGpt.SizeReachingTheBackup)]
    public void NoNewPartitionCoversTheGpt(NewPartitionOverTheGpt way)
    {
        const int SectorSize = 512;
        const long Capacity = 16 * 1024 * 1024;
        var lastLba = (Capacity / SectorSize) - 1;
        var arraySectors = EntryArrayBytes / SectorSize;

        // A geometry that covers the whole disk (64 x 16 x 32 sectors), so allocation limited by it reaches the end.
        var geometry = new Geometry(64, 16, 32, SectorSize);
        var ms = PatternDisk(Capacity);
        var table = GuidPartitionTable.Initialize(ms, geometry);
        var before = ms.ToArray();

        if (way == NewPartitionOverTheGpt.ExplicitRange)
        {
            // It ends past LastUsableLBA.
            Assert.Throws<ArgumentOutOfRangeException>(() => table.Create(
                lastLba - arraySectors - 10, lastLba - arraySectors + 5, GuidPartitionTypes.WindowsBasicData, 0, "x"));
        }
        else
        {
            var reach = table.LastUsableSector + 1 - table.FirstUsableSector + 1;
            var room = geometry.TotalSectorsLong - table.FirstUsableSector;
            Assert.True(room >= reach, "Allocation would stop at the disk end");
            var size = reach * SectorSize;

            // The usable LBAs have no room for it.
            Assert.Throws<IOException>(() => table.Create(size, WellKnownPartitionType.WindowsNtfs, false));
        }

        AssertSameBytes(before, ms.ToArray());
        table.Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false);
        Assert.Equal(1, new GuidPartitionTable(ms, geometry).Count);
    }

    /// <summary>How a disk's BIOS geometry compares with its size.</summary>
    public enum GeometryCoverage
    {
        /// <summary>The geometry has half the disk's sectors.</summary>
        HalfTheDisk,

        /// <summary>The geometry has exactly the disk's sectors.</summary>
        TheWholeDisk,

        /// <summary>The geometry has twice the disk's sectors.</summary>
        TwiceTheDisk,
    }

    /// <summary>
    /// A partition created by size may use any of the usable LBAs (UEFI 2.10, 5.3.1 and 5.3.2), whatever the disk's
    /// BIOS geometry says: the largest one that fits starts at the first aligned usable LBA and ends inside the usable
    /// range, and one sector, or alignment unit, more fails with IOException and writes nothing.
    /// </summary>
    [Theory]
    [InlineData(512, GeometryCoverage.HalfTheDisk, 1)]
    [InlineData(512, GeometryCoverage.TheWholeDisk, 1)]
    [InlineData(512, GeometryCoverage.TwiceTheDisk, 1)]
    [InlineData(512, GeometryCoverage.HalfTheDisk, 128)]
    [InlineData(512, GeometryCoverage.TheWholeDisk, 128)]
    [InlineData(512, GeometryCoverage.TwiceTheDisk, 128)]
    [InlineData(4096, GeometryCoverage.HalfTheDisk, 1)]
    [InlineData(4096, GeometryCoverage.TheWholeDisk, 1)]
    [InlineData(4096, GeometryCoverage.TwiceTheDisk, 1)]
    [InlineData(4096, GeometryCoverage.HalfTheDisk, 16)]
    [InlineData(4096, GeometryCoverage.TheWholeDisk, 16)]
    [InlineData(4096, GeometryCoverage.TwiceTheDisk, 16)]
    public void SizedPartitionsUseTheUsableRangeWhateverTheGeometry(
        int sectorSize, GeometryCoverage coverage, int alignmentSectors)
    {
        const long Capacity = 16 * 1024 * 1024;
        var cylinders = (int)(Capacity / sectorSize / (16 * 32));
        cylinders = coverage switch
        {
            GeometryCoverage.HalfTheDisk => cylinders / 2,
            GeometryCoverage.TwiceTheDisk => cylinders * 2,
            _ => cylinders,
        };
        var geometry = new Geometry(cylinders, 16, 32, sectorSize);
        var ms = PatternDisk(Capacity);
        var table = GuidPartitionTable.Initialize(ms, geometry);
        var start = MathUtilities.RoundUp(table.FirstUsableSector, alignmentSectors);
        var largest = MathUtilities.RoundDown(table.LastUsableSector + 1 - start, alignmentSectors);
        int Create(long sectors) => alignmentSectors == 1
            ? table.Create(sectors * sectorSize, WellKnownPartitionType.WindowsNtfs, false)
            : table.CreateAligned(
                sectors * sectorSize, WellKnownPartitionType.WindowsNtfs, false, alignmentSectors * sectorSize);

        var before = ms.ToArray();
        Assert.Throws<IOException>(() => Create(largest + alignmentSectors));
        AssertSameBytes(before, ms.ToArray());

        var index = Create(largest);
        Assert.Equal(start, table[index].FirstSector);
        Assert.Equal(start + largest - 1, table[index].LastSector);
        var reopened = new GuidPartitionTable(ms, geometry);
        Assert.Equal(start + largest - 1, reopened[0].LastSector);
    }

    /// <summary>
    /// DiscUtils gives a GPT disk the LBA-assisted BIOS geometry (BiosPartitionTable.DetectGeometry), which has at most
    /// 1024 cylinders: about 7.8 GiB with 512-byte sectors. A partition created by size still goes past that.
    /// </summary>
    [Fact]
    public void SizedPartitionsGoPastTheBiosGeometryOfALargeDisk()
    {
        const long Capacity = 16L * 1024 * 1024 * 1024;
        const long Size = 12L * 1024 * 1024 * 1024;
        var stream = new SparseMemoryStream();
        using (var blank = DiscUtils.Raw.Disk.Initialize(stream, Ownership.None, Capacity))
        {
            GuidPartitionTable.Initialize(blank);
        }

        using var disk = new DiscUtils.Raw.Disk(stream, Ownership.None);
        Assert.True(disk.Geometry!.Value.Capacity < Size, "The geometry is smaller than the partition");
        var table = new GuidPartitionTable(disk);

        var index = table.Create(Size, WellKnownPartitionType.WindowsNtfs, false);
        Assert.Equal(table.FirstUsableSector, table[index].FirstSector);
        Assert.Equal(table.FirstUsableSector + (Size / 512) - 1, table[index].LastSector);
        Assert.Equal(1, new GuidPartitionTable(disk).Count);
    }

    /// <summary>A partition that lies in the LBAs an aligned partition skips.</summary>
    public enum PaddingPartition
    {
        /// <summary>A BIOS boot partition in LBAs 34 to 2047, where gdisk and GRUB put one, before LBA 2048.</summary>
        BeforeTheFirstAlignedLba,

        /// <summary>A small unaligned partition right after an aligned one.</summary>
        AfterAnAlignedPartition,
    }

    /// <summary>
    /// An aligned partition goes in the first aligned gap that is free: a partition in the LBAs before an aligned
    /// start doesn't end the search, since a later partition may still be in the way (UEFI 2.10, 5.3.1: partitions
    /// must not overlap).
    /// </summary>
    [Theory]
    [InlineData(PaddingPartition.BeforeTheFirstAlignedLba)]
    [InlineData(PaddingPartition.AfterAnAlignedPartition)]
    public void AlignedPartitionsSkipPartitionsInTheAlignmentPadding(PaddingPartition layout)
    {
        const long Capacity = 16 * 1024 * 1024;
        const int Alignment = 1024 * 1024;
        var ms = PatternDisk(Capacity);
        var table = GuidPartitionTable.Initialize(ms, Geometry.FromCapacity(Capacity, 512));
        long expectedStart;
        if (layout == PaddingPartition.BeforeTheFirstAlignedLba)
        {
            Assert.Equal(34, table.FirstUsableSector);
            table.Create(34, 2047, GuidPartitionTypes.BiosBoot, 0, "BIOS boot");
            table.Create(2048, 4095, GuidPartitionTypes.WindowsBasicData, 0, "Data");
            expectedStart = 4096;
        }
        else
        {
            // Created out of LBA order: the search takes them in LBA order.
            table.Create(4096, 6143, GuidPartitionTypes.WindowsBasicData, 0, "Next");
            table.Create(2048, 4000, GuidPartitionTypes.WindowsBasicData, 0, "Aligned");
            table.Create(4001, 4050, GuidPartitionTypes.WindowsBasicData, 0, "Unaligned");
            expectedStart = 6144;
        }

        var index = table.CreateAligned(Alignment, WellKnownPartitionType.WindowsNtfs, false, Alignment);
        Assert.Equal(expectedStart, table[index].FirstSector);
        Assert.Equal(expectedStart + 2047, table[index].LastSector);
        AssertPartitionsApart(table);
    }

    /// <summary>Where an existing partition is relative to the first place a new one could go.</summary>
    public enum Neighbour
    {
        /// <summary>The existing partition starts at the new one's last LBA.</summary>
        StartsAtTheLastLba,

        /// <summary>The existing partition ends at the new one's first LBA.</summary>
        EndsAtTheFirstLba,

        /// <summary>The new partition fits exactly before the existing one.</summary>
        FitsExactlyBefore,
    }

    /// <summary>
    /// A partition is all the LBAs from its StartingLBA to its EndingLBA, both included (UEFI 2.10, 5.3.3). A new
    /// partition created by size shares none of them with another (5.3.1), and still uses a gap it fits exactly.
    /// </summary>
    [Theory]
    [InlineData(Neighbour.StartsAtTheLastLba)]
    [InlineData(Neighbour.EndsAtTheFirstLba)]
    [InlineData(Neighbour.FitsExactlyBefore)]
    public void SizedPartitionsShareNoLbaWithOthers(Neighbour neighbour)
    {
        const long Capacity = 16 * 1024 * 1024;
        var ms = PatternDisk(Capacity);
        var table = GuidPartitionTable.Initialize(ms, Geometry.FromCapacity(Capacity, 512));
        Assert.Equal(34, table.FirstUsableSector);
        int index;
        long expectedStart;
        long expectedEnd;
        switch (neighbour)
        {
            case Neighbour.StartsAtTheLastLba:
                // LBAs 34 to 1000 would end on the existing partition's first LBA.
                table.Create(1000, 1999, GuidPartitionTypes.WindowsBasicData, 0, "Existing");
                index = table.Create((1000 - 34 + 1) * 512, WellKnownPartitionType.WindowsNtfs, false);
                (expectedStart, expectedEnd) = (2000, 2000 + 1000 - 34);
                break;

            case Neighbour.EndsAtTheFirstLba:
                // The first 64 KiB-aligned start, LBA 128, is the existing partition's last LBA.
                table.Create(34, 128, GuidPartitionTypes.WindowsBasicData, 0, "Existing");
                index = table.CreateAligned(64 * 1024, WellKnownPartitionType.WindowsNtfs, false, 64 * 1024);
                (expectedStart, expectedEnd) = (256, 383);
                break;

            default:
                table.Create(1000, 1999, GuidPartitionTypes.WindowsBasicData, 0, "Existing");
                index = table.Create((1000 - 34) * 512, WellKnownPartitionType.WindowsNtfs, false);
                (expectedStart, expectedEnd) = (34, 999);
                break;
        }

        Assert.Equal(expectedStart, table[index].FirstSector);
        Assert.Equal(expectedEnd, table[index].LastSector);
        AssertPartitionsApart(table);
    }

    /// <summary>
    /// An entry past the end of the disk doesn't overlap the GPT, so the table can still be written. If it ends at LBA
    /// 0xFFFFFFFFFFFFFFFF, the search for room doesn't wrap around past it: a size that reaches it fails with
    /// IOException and writes nothing, and a size that fits before it is placed there.
    /// </summary>
    [Fact]
    public void AnEntryEndingAtTheLastPossibleLbaEndsTheSearch()
    {
        const int SectorSize = 512;
        const long Capacity = 16 * 1024 * 1024;
        var lastLba = (Capacity / SectorSize) - 1;
        var geometry = Geometry.FromCapacity(Capacity, SectorSize);
        var ms = PatternDisk(Capacity);
        var table = GuidPartitionTable.Initialize(ms, geometry);
        var lastUsable = table.LastUsableSector;
        table.Create(table.FirstUsableSector, lastUsable - 2, GuidPartitionTypes.WindowsBasicData, 0, "Data");
        AddRawPartition(ms.GetBuffer(), SectorSize, lastLba, lastLba + 5, -1);
        table = new GuidPartitionTable(ms, geometry);
        var before = ms.ToArray();

        // Two usable LBAs are left; 50 would reach the entry.
        Assert.Throws<IOException>(() => table.Create(50 * SectorSize, WellKnownPartitionType.WindowsNtfs, false));
        AssertSameBytes(before, ms.ToArray());

        var index = table.Create(2 * SectorSize, WellKnownPartitionType.WindowsNtfs, false);
        Assert.Equal(lastUsable - 1, table[index].FirstSector);
        Assert.Equal(3, new GuidPartitionTable(ms, geometry).Count);
    }

    /// <summary>An explicit range a new partition can't have.</summary>
    public enum ForbiddenRange
    {
        /// <summary>Between the primary's entry array and FirstUsableLBA.</summary>
        BeforeFirstUsable,

        /// <summary>Between LastUsableLBA and the backup's entry array.</summary>
        AfterLastUsable,

        /// <summary>Past the end of the disk.</summary>
        PastTheDisk,

        /// <summary>A negative start, an LBA past the end of any disk when read unsigned.</summary>
        NegativeStart,

        /// <summary>Over another partition's last LBA.</summary>
        OverALastLba,

        /// <summary>Over another partition's first LBA.</summary>
        OverAFirstLba,

        /// <summary>Inside another partition.</summary>
        InsideAPartition,

        /// <summary>Around another partition.</summary>
        AroundAPartition,
    }

    /// <summary>
    /// A partition created from an explicit range must lie within FirstUsableLBA and LastUsableLBA (UEFI 2.10, 5.3.1
    /// and 5.3.2) and overlap no other partition (5.3.1). Otherwise creating it fails and writes nothing; partitions
    /// that touch the usable range's ends or each other are allowed.
    /// </summary>
    [Theory]
    [InlineData(ForbiddenRange.BeforeFirstUsable)]
    [InlineData(ForbiddenRange.AfterLastUsable)]
    [InlineData(ForbiddenRange.PastTheDisk)]
    [InlineData(ForbiddenRange.NegativeStart)]
    [InlineData(ForbiddenRange.OverALastLba)]
    [InlineData(ForbiddenRange.OverAFirstLba)]
    [InlineData(ForbiddenRange.InsideAPartition)]
    [InlineData(ForbiddenRange.AroundAPartition)]
    public void ExplicitPartitionsStayInTheUsableRangeAndApart(ForbiddenRange range)
    {
        const int SectorSize = 512;
        const long Capacity = 16 * 1024 * 1024;
        const long FirstUsable = 64;
        var lastLba = (Capacity / SectorSize) - 1;
        var lastUsable = lastLba - (EntryArrayBytes / SectorSize) - 1 - 30;
        var geometry = Geometry.FromCapacity(Capacity, SectorSize);
        var ms = PatternDisk(Capacity);
        GuidPartitionTable.Initialize(ms, geometry);

        // 30 LBAs at each end that are neither GPT nor usable, as a table can have.
        foreach (var lba in new[] { 1L, lastLba })
        {
            RewriteHeader(ms.GetBuffer(), lba, SectorSize, h =>
            {
                h.FirstUsable = FirstUsable;
                h.LastUsable = lastUsable;
            });
        }

        var table = new GuidPartitionTable(ms, geometry);
        table.Create(FirstUsable, 999, GuidPartitionTypes.WindowsBasicData, 0, "First");
        table.Create(2000, 2999, GuidPartitionTypes.WindowsBasicData, 0, "Second");
        table.Create(10000, lastUsable, GuidPartitionTypes.WindowsBasicData, 0, "Last");
        var before = ms.ToArray();

        void Create(long first, long last) =>
            table.Create(first, last, GuidPartitionTypes.WindowsBasicData, 0, "New");
        switch (range)
        {
            case ForbiddenRange.BeforeFirstUsable:
                Assert.Throws<ArgumentOutOfRangeException>(() => Create(40, 50));
                break;
            case ForbiddenRange.AfterLastUsable:
                Assert.Throws<ArgumentOutOfRangeException>(() => Create(lastUsable + 1, lastUsable + 10));
                break;
            case ForbiddenRange.PastTheDisk:
                Assert.Throws<ArgumentOutOfRangeException>(() => Create(lastLba + 1, lastLba + 10));
                break;
            case ForbiddenRange.NegativeStart:
                Assert.Throws<ArgumentOutOfRangeException>(() => Create(-5, 50));
                break;
            case ForbiddenRange.OverALastLba:
                Assert.Throws<ArgumentException>(() => Create(999, 1500));
                break;
            case ForbiddenRange.OverAFirstLba:
                Assert.Throws<ArgumentException>(() => Create(1500, 2000));
                break;
            case ForbiddenRange.InsideAPartition:
                Assert.Throws<ArgumentException>(() => Create(2100, 2200));
                break;
            default:
                Assert.Throws<ArgumentException>(() => Create(1500, 3500));
                break;
        }

        AssertSameBytes(before, ms.ToArray());
        Assert.Equal(3, table.Count);
        Create(1000, 1999);
        Assert.Equal(4, new GuidPartitionTable(ms, geometry).Count);
        AssertPartitionsApart(table);
    }

    /// <summary>A partition entry that holds none of the usable LBAs.</summary>
    public enum EntryOutsideTheUsableLbas
    {
        /// <summary>LBAs 5 to 10 past the end of the disk.</summary>
        PastTheDisk,

        /// <summary>From 5 LBAs past the end of the disk to 0x7FFFFFFFFFFFFFFF, the largest signed value.</summary>
        PastTheDiskToTheLargestSignedLba,

        /// <summary>From LBA 0xFFFFFFFFFFFFFFFF, -1 when read as signed, to LBA 1000: its start is past its end.</summary>
        StartingPastItsEnd,
    }

    /// <summary>A way to create a partition.</summary>
    public enum Creation
    {
        /// <summary><c>Create(size, ...)</c>, 1 MiB.</summary>
        BySize,

        /// <summary><c>Create(type, active)</c>.</summary>
        WholeDisk,

        /// <summary><c>CreateAligned(type, active, alignment)</c>, aligned to 1 MiB.</summary>
        WholeDiskAligned,
    }

    /// <summary>
    /// An entry that holds none of the usable LBAs, with LBAs compared unsigned and bounds inclusive as in UEFI 2.10
    /// (5.3.3), leaves them free whichever way a partition is created: the new one goes right after the last partition
    /// in the usable range. Such an entry doesn't overlap the GPT either, so the table can be written.
    /// </summary>
    [Theory]
    [InlineData(EntryOutsideTheUsableLbas.PastTheDisk, Creation.BySize)]
    [InlineData(EntryOutsideTheUsableLbas.PastTheDisk, Creation.WholeDisk)]
    [InlineData(EntryOutsideTheUsableLbas.PastTheDisk, Creation.WholeDiskAligned)]
    [InlineData(EntryOutsideTheUsableLbas.PastTheDiskToTheLargestSignedLba, Creation.BySize)]
    [InlineData(EntryOutsideTheUsableLbas.PastTheDiskToTheLargestSignedLba, Creation.WholeDisk)]
    [InlineData(EntryOutsideTheUsableLbas.PastTheDiskToTheLargestSignedLba, Creation.WholeDiskAligned)]
    [InlineData(EntryOutsideTheUsableLbas.StartingPastItsEnd, Creation.BySize)]
    [InlineData(EntryOutsideTheUsableLbas.StartingPastItsEnd, Creation.WholeDisk)]
    [InlineData(EntryOutsideTheUsableLbas.StartingPastItsEnd, Creation.WholeDiskAligned)]
    public void EntriesOutsideTheUsableLbasLeaveThemFree(EntryOutsideTheUsableLbas entry, Creation how)
    {
        const int SectorSize = 512;
        const long Capacity = 16 * 1024 * 1024;
        var lastLba = (Capacity / SectorSize) - 1;
        var geometry = Geometry.FromCapacity(Capacity, SectorSize);
        var ms = PatternDisk(Capacity);
        var table = GuidPartitionTable.Initialize(ms, geometry);
        table.Create(table.FirstUsableSector, 999, GuidPartitionTypes.WindowsBasicData, 0, "Data");
        var (first, last) = entry switch
        {
            EntryOutsideTheUsableLbas.PastTheDisk => (lastLba + 5, lastLba + 10),
            EntryOutsideTheUsableLbas.PastTheDiskToTheLargestSignedLba => (lastLba + 5, long.MaxValue),
            _ => (-1L, 1000L),
        };
        AddRawPartition(ms.GetBuffer(), SectorSize, lastLba, first, last);
        table = new GuidPartitionTable(ms, geometry);
        var lastUsable = table.LastUsableSector;

        var index = how switch
        {
            Creation.BySize => table.Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false),
            Creation.WholeDisk => table.Create(WellKnownPartitionType.WindowsNtfs, false),
            _ => table.CreateAligned(WellKnownPartitionType.WindowsNtfs, false, 1024 * 1024),
        };
        var (start, end) = how switch
        {
            Creation.BySize => (1000L, 1000L + 2047),
            Creation.WholeDisk => (1000L, lastUsable),
            _ => (2048L, MathUtilities.RoundDown(lastUsable + 1, 2048) - 1),
        };
        Assert.Equal(start, table[index].FirstSector);
        Assert.Equal(end, table[index].LastSector);
        Assert.Equal(3, new GuidPartitionTable(ms, geometry).Count);
    }

    /// <summary>
    /// A whole-disk partition goes after the last partition in the usable LBAs. When none are left, both methods fail
    /// with IOException and write nothing.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWholeDiskPartitionOnAFullTableReportsNoSpace(bool aligned)
    {
        const long Capacity = 16 * 1024 * 1024;
        var ms = PatternDisk(Capacity);
        var table = GuidPartitionTable.Initialize(ms, Geometry.FromCapacity(Capacity, 512));
        table.Create(table.FirstUsableSector, table.LastUsableSector, GuidPartitionTypes.WindowsBasicData, 0, "All");
        var before = ms.ToArray();

        Assert.Throws<IOException>(() => aligned
            ? table.CreateAligned(WellKnownPartitionType.WindowsNtfs, false, 1024 * 1024)
            : table.Create(WellKnownPartitionType.WindowsNtfs, false));
        AssertSameBytes(before, ms.ToArray());
        Assert.Equal(1, table.Count);
    }

    /// <summary>Why a whole-disk partition can't be created after a Microsoft Reserved partition was planned.</summary>
    public enum WholeDiskFailure
    {
        /// <summary>
        /// No aligned room is left: 512 MiB alignment on a 1 GiB disk, where a reserved partition is planned first.
        /// </summary>
        NoAlignedRoom,

        /// <summary>The table has one free entry, and the two partitions need two.</summary>
        OneFreeEntry,

        /// <summary>The partition type has no GPT equivalent.</summary>
        UnknownType,
    }

    /// <summary>
    /// A whole-disk partition on a disk that gets a Microsoft Reserved partition first adds both or neither: when the
    /// second can't be created, the table is unchanged in memory and on disk, and a valid creation afterwards works.
    /// </summary>
    [Theory]
    [InlineData(WholeDiskFailure.NoAlignedRoom, true)]
    [InlineData(WholeDiskFailure.OneFreeEntry, false)]
    [InlineData(WholeDiskFailure.OneFreeEntry, true)]
    [InlineData(WholeDiskFailure.UnknownType, false)]
    [InlineData(WholeDiskFailure.UnknownType, true)]
    public void AFailedWholeDiskCreateAddsNeitherPartition(WholeDiskFailure failure, bool aligned)
    {
        const long Capacity = 1L << 30;
        var geometry = Geometry.FromCapacity(Capacity, 512);
        var disk = new WriteCounter(new SparseMemoryStream());
        disk.SetLength(Capacity);
        var table = GuidPartitionTable.Initialize(disk, geometry);
        if (failure == WholeDiskFailure.OneFreeEntry)
        {
            // 127 one-sector partitions of a type that doesn't stop the reserved partition.
            for (var i = 0; i < 127; i++)
            {
                table.Create(table.FirstUsableSector + i, table.FirstUsableSector + i, GuidPartitionTypes.LinuxLvm, 0, null);
            }
        }

        var count = table.Count;
        var partitions = Describe(table);
        var writes = disk.Writes;

        // On a 1 GiB disk, 512 MiB alignment leaves no aligned room (the start rounds up to 1 GiB, the end down to 512 MiB).
        var alignment = failure == WholeDiskFailure.NoAlignedRoom ? 512 * 1024 * 1024 : 1024 * 1024;
        var type = failure == WholeDiskFailure.UnknownType ? (WellKnownPartitionType)99 : WellKnownPartitionType.WindowsNtfs;
        int Create() => aligned ? table.CreateAligned(type, false, alignment) : table.Create(type, false);
        if (failure == WholeDiskFailure.UnknownType)
        {
            Assert.Throws<ArgumentException>(() => Create());
        }
        else
        {
            Assert.Throws<IOException>(() => Create());
        }

        Assert.Equal(writes, disk.Writes);
        Assert.Equal(partitions, Describe(table));
        Assert.Equal(partitions, Describe(new GuidPartitionTable(disk, geometry)));

        if (failure == WholeDiskFailure.OneFreeEntry)
        {
            table.Create(1024 * 1024, WellKnownPartitionType.LinuxLvm, false);
            Assert.Equal(count + 1, new GuidPartitionTable(disk, geometry).Count);
        }
        else
        {
            var index = table.Create(WellKnownPartitionType.WindowsNtfs, false);
            var reopened = new GuidPartitionTable(disk, geometry);
            Assert.Equal(2, reopened.Count);
            Assert.Equal(GuidPartitionTypes.MicrosoftReserved, reopened[0].GuidType);
            Assert.Equal(reopened.LastUsableSector, reopened[index].LastSector);
        }
    }

    /// <summary>
    /// Both aligned creation methods refuse a zero or negative alignment before changing anything. The disk is 1 GiB,
    /// so the whole-disk method would plan a Microsoft Reserved partition first.
    /// </summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(-512, false)]
    [InlineData(0, true)]
    [InlineData(-512, true)]
    public void AlignmentMustBePositive(int alignment, bool wholeDisk)
    {
        const long Capacity = 1L << 30;
        var geometry = Geometry.FromCapacity(Capacity, 512);
        var disk = new WriteCounter(new SparseMemoryStream());
        disk.SetLength(Capacity);
        var table = GuidPartitionTable.Initialize(disk, geometry);
        var writes = disk.Writes;

        var error = Assert.Throws<ArgumentOutOfRangeException>(() => wholeDisk
            ? table.CreateAligned(WellKnownPartitionType.WindowsNtfs, false, alignment)
            : table.CreateAligned(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false, alignment));
        Assert.Equal("alignment", error.ParamName);
        Assert.Equal(writes, disk.Writes);
        Assert.Empty(Describe(table));
        Assert.Empty(Describe(new GuidPartitionTable(disk, geometry)));

        var index = wholeDisk
            ? table.CreateAligned(WellKnownPartitionType.WindowsNtfs, false, 1024 * 1024)
            : table.CreateAligned(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false, 1024 * 1024);
        Assert.Equal(0, table[index].FirstSector % 2048);
        Assert.Equal(wholeDisk ? 2 : 1, new GuidPartitionTable(disk, geometry).Count);
    }

    /// <summary>
    /// A disk the stream can't write to is refused before the table changes: creating a partition fails, and the table
    /// in memory still lists what the disk holds.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStreamThatCantBeWrittenLeavesTheTableUnchanged(bool wholeDisk)
    {
        const long Capacity = 16 * 1024 * 1024;
        var geometry = Geometry.FromCapacity(Capacity, 512);
        var ms = PatternDisk(Capacity);
        GuidPartitionTable.Initialize(ms, geometry);
        var readOnly = new MemoryStream(ms.ToArray(), writable: false);
        var table = new GuidPartitionTable(readOnly, geometry);

        Assert.Throws<NotSupportedException>(() => wholeDisk
            ? table.Create(WellKnownPartitionType.WindowsNtfs, false)
            : table.Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false));
        Assert.Empty(Describe(table));
    }

    /// <summary>How a disk's BIOS geometry is chosen for <see cref="TheReservedPartitionFollowsTheDiskNotItsGeometry"/>.</summary>
    public enum ReservedPartitionDisk
    {
        /// <summary>1 GiB, with the geometry of a 16 MiB disk: a 32 MiB reserved partition.</summary>
        LargerThanItsGeometry,

        /// <summary>20 GiB, with the LBA-assisted geometry DiscUtils reports for it (7.8 GiB): 128 MiB.</summary>
        OverSixteenGiBWithAGeometryUnder,

        /// <summary>600 MiB, with the geometry of a 20 GiB disk: 32 MiB.</summary>
        SmallerThanItsGeometry,

        /// <summary>
        /// 400 MiB, with the geometry of a 1 GiB disk: none, as before (a disk of 512 MiB or less can't have more than
        /// 512 MiB free).
        /// </summary>
        TooSmall,
    }

    /// <summary>
    /// The Microsoft Reserved partition a whole-disk partition gets first follows the disk's size, not its BIOS
    /// geometry: none up to 512 MiB, 32 MiB under 16 GiB, 128 MiB from 16 GiB.
    /// </summary>
    [Theory]
    [InlineData(ReservedPartitionDisk.LargerThanItsGeometry)]
    [InlineData(ReservedPartitionDisk.OverSixteenGiBWithAGeometryUnder)]
    [InlineData(ReservedPartitionDisk.SmallerThanItsGeometry)]
    [InlineData(ReservedPartitionDisk.TooSmall)]
    public void TheReservedPartitionFollowsTheDiskNotItsGeometry(ReservedPartitionDisk kind)
    {
        const long MiB = 1024 * 1024;
        var (capacity, geometry, reservedMiB) = kind switch
        {
            ReservedPartitionDisk.LargerThanItsGeometry => (1024 * MiB, Geometry.FromCapacity(16 * MiB, 512), 32),
            ReservedPartitionDisk.OverSixteenGiBWithAGeometryUnder => (20 * 1024 * MiB, Geometry.LbaAssistedBiosGeometry(20 * 1024 * MiB, 512), 128),
            ReservedPartitionDisk.SmallerThanItsGeometry => (600 * MiB, Geometry.FromCapacity(20 * 1024 * MiB, 512), 32),
            _ => (400 * MiB, Geometry.FromCapacity(1024 * MiB, 512), 0),
        };
        var disk = new SparseMemoryStream();
        disk.SetLength(capacity);
        var table = GuidPartitionTable.Initialize(disk, geometry);

        var index = table.Create(WellKnownPartitionType.WindowsNtfs, false);

        var reopened = new GuidPartitionTable(disk, geometry);
        if (reservedMiB == 0)
        {
            Assert.Equal(1, reopened.Count);
            Assert.Equal(reopened.FirstUsableSector, reopened[index].FirstSector);
        }
        else
        {
            Assert.Equal(2, reopened.Count);
            Assert.Equal(GuidPartitionTypes.MicrosoftReserved, reopened[0].GuidType);
            Assert.Equal(reservedMiB * MiB, reopened[0].SectorCount * 512);
            Assert.Equal(reopened[0].LastSector + 1, reopened[index].FirstSector);
        }

        Assert.Equal(reopened.LastUsableSector, reopened[index].LastSector);
    }

    /// <summary>
    /// The damaged primary's entry array corroborates a backup found away from the last LBA where the damaged header
    /// says the array is, if that is a place a primary array may be (here LBA 40, as gdisk -j can place it): the disk
    /// grown without moving its backup is repaired.
    /// </summary>
    [Fact]
    public void ABackupAwayFromTheEndIsCorroboratedWhereThePrimaryArrayIs()
    {
        const int SectorSize = 512;
        const long Capacity = 16 * 1024 * 1024;
        const long ArrayLba = 40;
        var lastLba = (Capacity / SectorSize) - 1;
        var ms = PatternDisk(Capacity);
        GuidPartitionTable.Initialize(ms, Geometry.FromCapacity(Capacity, SectorSize));
        var disk = ms.GetBuffer();
        Array.Copy(disk, 2 * SectorSize, disk, ArrayLba * SectorSize, EntryArrayBytes);
        var firstUsable = ArrayLba + (EntryArrayBytes / SectorSize);
        RewriteHeader(disk, 1, SectorSize, h =>
        {
            h.PartitionEntriesLba = ArrayLba;
            h.FirstUsable = firstUsable;
        });
        RewriteHeader(disk, lastLba, SectorSize, h => h.FirstUsable = firstUsable);
        new GuidPartitionTable(ms, Geometry.FromCapacity(Capacity, SectorSize))
            .Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false);
        var smaller = ms.ToArray();
        ms = PatternDisk(Capacity + (8 * 1024 * 1024));
        Array.Copy(smaller, ms.GetBuffer(), smaller.Length);
        var geometry = Geometry.FromCapacity(ms.Length, SectorSize);
        ms.GetBuffer()[SectorSize + 56] ^= 0xFF;

        var table = new GuidPartitionTable(ms, geometry);
        Assert.Equal(1, table.Count);
        AssertMirroredHeaders(ms.GetBuffer(), SectorSize, lastLba);
        table.Create(1024 * 1024, WellKnownPartitionType.Linux, false);
        Assert.Equal(2, new GuidPartitionTable(ms, geometry).Count);
    }

    /// <summary>
    /// A damaged primary that names a plausible array location of its own (LBA 40, before its own FirstUsableLBA) holds
    /// a newer table there, while an older empty array is still at LBA 2 and an old empty backup is still where the
    /// damaged primary points on a grown disk. The array at LBA 2 matches that backup, but the primary's own location
    /// is the credible evidence and contradicts it: nothing is repaired, and the backup is only read.
    /// </summary>
    [Fact]
    public void AnOlderArrayAtLba2DoesNotOutweighThePrimarysOwnLocation()
    {
        const int SectorSize = 512;
        const long Capacity = 16 * 1024 * 1024;
        const long ArrayLba = 40;
        var arraySectors = EntryArrayBytes / SectorSize;
        var ms = PatternDisk(Capacity);
        GuidPartitionTable.Initialize(ms, Geometry.FromCapacity(Capacity, SectorSize));
        var smaller = ms.ToArray();
        ms = PatternDisk(Capacity + (8 * 1024 * 1024));
        Array.Copy(smaller, ms.GetBuffer(), smaller.Length);
        var geometry = Geometry.FromCapacity(ms.Length, SectorSize);
        var disk = ms.GetBuffer();

        // The newer table: the primary's array at LBA 40 with a partition in it; the backup at the old end is older.
        Array.Copy(disk, 2 * SectorSize, disk, ArrayLba * SectorSize, EntryArrayBytes);
        new GptEntry
        {
            PartitionType = GuidPartitionTypes.WindowsBasicData,
            Identity = Guid.NewGuid(),
            FirstUsedLogicalBlock = 2048,
            LastUsedLogicalBlock = 4095,
            Name = "newer",
        }.WriteTo(disk.AsSpan((int)(ArrayLba * SectorSize), 128));
        RewriteHeader(disk, 1, SectorSize, h =>
        {
            h.PartitionEntriesLba = ArrayLba;
            h.FirstUsable = ArrayLba + arraySectors;
            h.EntriesCrc = ArrayCrc(disk, ArrayLba, SectorSize, EntryArrayBytes);
        });
        disk[SectorSize + 56] ^= 0xFF;
        var damaged = ms.ToArray();

        var table = new GuidPartitionTable(ms, geometry);
        Assert.Equal(0, table.Count);
        Assert.Throws<IOException>(() => table.Create(1024 * 1024, WellKnownPartitionType.Linux, false));
        AssertSameBytes(damaged, ms.ToArray());
    }

    /// <summary>
    /// Entry sizes are read as any multiple of 8 from 128 bytes: UEFI 2.10 asks for 128 x 2^n, and notes that earlier
    /// revisions allowed multiples of 8. A table of 136-byte entries is read and changed like any other; with 4096-byte
    /// sectors its 17 KiB array ends a quarter of the way into its last sector.
    /// </summary>
    [Theory]
    [InlineData(512)]
    [InlineData(4096)]
    public void EntrySizesFromEarlierUefiRevisionsAreRead(int sectorSize)
    {
        const long Capacity = 16 * 1024 * 1024;
        const int ArrayBytes = 128 * 136;
        var lastLba = (Capacity / sectorSize) - 1;
        var arraySectors = (ArrayBytes + sectorSize - 1) / sectorSize;
        var geometry = Geometry.FromCapacity(Capacity, sectorSize);
        var ms = PatternDisk(Capacity);
        GuidPartitionTable.Initialize(ms, geometry);
        var disk = ms.GetBuffer();
        Array.Clear(disk, 2 * sectorSize, ArrayBytes);
        Array.Clear(disk, (int)((lastLba - arraySectors) * sectorSize), ArrayBytes);
        var crc = ArrayCrc(disk, 2, sectorSize, ArrayBytes);
        foreach (var lba in new[] { 1, lastLba })
        {
            RewriteHeader(disk, lba, sectorSize, h =>
            {
                h.PartitionEntrySize = 136;
                h.FirstUsable = 2 + arraySectors;
                h.LastUsable = lastLba - arraySectors - 1;
                h.PartitionEntriesLba = lba == 1 ? 2 : lastLba - arraySectors;
                h.EntriesCrc = crc;
            });
        }

        var table = new GuidPartitionTable(ms, geometry);
        Assert.Equal(0, table.Count);
        table.Create(1024 * 1024, WellKnownPartitionType.WindowsNtfs, false);
        Assert.Equal(1, new GuidPartitionTable(ms, geometry).Count);
        AssertMirroredHeaders(ms.GetBuffer(), sectorSize, lastLba, ArrayBytes);
        var backupOnly = ms.ToArray();
        backupOnly[sectorSize + 56] ^= 0xFF;
        Assert.Equal(1, new GuidPartitionTable(new MemoryStream(backupOnly, false), geometry).Count);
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

    [Theory]
    [InlineData(512, 1)]
    [InlineData(512, 2)]
    [InlineData(4096, 1)]
    [InlineData(4096, 2)]
    public void ReadOnlyDeletePreservesTheTable(int sectorSize, int count)
    {
        var (image, expected) = BuildDeletionImage(sectorSize, count);
        var before = (byte[])image.Clone();
        using var backing = new MemoryStream(image, false);
        using var disk = new WriteCounter(backing);
        var geometry = Geometry.FromCapacity(image.Length, sectorSize);
        PartitionTable table = new GuidPartitionTable(disk, geometry);
        Assert.Equal(expected, PartitionEntries(table));

        using var data = table[count - 1].Open();
        var payload = before.AsSpan((int)expected[count - 1].First * sectorSize, sectorSize).ToArray();

        // Layout and index errors historically take precedence over stream capability.
        Assert.Equal($"No such partition: {count}", Assert.Throws<IOException>(() => table.Delete(count)).Message);
        Assert.Equal("No such partition: -1", Assert.Throws<IOException>(() => table.Delete(-1)).Message);
        Assert.Equal(expected, PartitionEntries(table));
        Assert.Equal(0, disk.Writes);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            Assert.Throws<NotSupportedException>(() => table.Create(sectorSize, WellKnownPartitionType.Linux, false));
            Assert.Equal(expected, PartitionEntries(table));
            Assert.Equal(0, disk.Writes);

            Assert.Throws<NotSupportedException>(() => table.Delete(count - 1));
            Assert.True(disk.Writes == 0,
                $"Rejected deletion attempted {disk.Writes} writes and left {table.Count} of {count} entries.");
            Assert.Equal(expected, PartitionEntries(table));
            data.Position = 0;
            Assert.Equal(payload, data.ReadExactly(sectorSize));
            AssertSameBytes(before, image);

            using var cold = new MemoryStream(image, false);
            Assert.Equal(expected, PartitionEntries(new GuidPartitionTable(cold, geometry)));
        }
    }

    [Theory]
    [InlineData(512, true)]
    [InlineData(4096, false)]
    public void OpeningReadOnlyDoesNotRepairAnIndependentTable(int sectorSize, bool damagePrimary)
    {
        var (image, expected) = BuildDeletionImage(sectorSize, 2);
        image[damagePrimary ? sectorSize : image.Length - sectorSize] ^= 0xFF;
        var before = (byte[])image.Clone();
        using var backing = new MemoryStream(image, false);
        using var disk = new WriteCounter(backing);

        var table = new GuidPartitionTable(disk, Geometry.FromCapacity(disk.Length, sectorSize));

        Assert.Equal(expected, PartitionEntries(table));
        Assert.Equal(0, disk.Writes);
        AssertSameBytes(before, image);
    }

    [Theory]
    [InlineData(512)]
    [InlineData(4096)]
    public void UnsafeLayoutTakesPrecedenceOnReadOnlyDelete(int sectorSize)
    {
        var (image, expected) = BuildDeletionImage(sectorSize, 1, overlapMetadata: true);
        var before = (byte[])image.Clone();
        using var backing = new MemoryStream(image, false);
        using var disk = new WriteCounter(backing);
        var geometry = Geometry.FromCapacity(disk.Length, sectorSize);
        var table = new GuidPartitionTable(disk, geometry);
        using var data = table[0].Open();
        var payload = before.AsSpan((int)expected[0].First * sectorSize, sectorSize).ToArray();

        foreach (var index in new[] { 0, 1, -1 })
        {
            Assert.StartsWith("This GUID Partition Table can be read but not changed",
                Assert.Throws<IOException>(() => table.Delete(index)).Message);
        }

        Assert.Throws<IOException>(() => table.Create(sectorSize, WellKnownPartitionType.Linux, false));
        Assert.Equal(expected, PartitionEntries(table));
        Assert.Equal(0, disk.Writes);
        AssertSameBytes(before, image);
        Assert.Equal(payload, data.ReadExactly(sectorSize));
        using var cold = new MemoryStream(image, false);
        Assert.Equal(expected, PartitionEntries(new GuidPartitionTable(cold, geometry)));
    }

    [Theory]
    [InlineData(512)]
    [InlineData(4096)]
    public void WritableMutationOfAnIndependentTable(int sectorSize)
    {
        var (image, expected) = BuildDeletionImage(sectorSize, 2);
        var geometry = Geometry.FromCapacity(image.Length, sectorSize);
        var lastLba = (image.Length / sectorSize) - 1;
        var backupArrayLba = lastLba - (EntryArrayBytes / sectorSize);
        var mbr = image.AsSpan(0, sectorSize).ToArray();
        var writePositions = new long[] { backupArrayLba * sectorSize, lastLba * sectorSize, 2 * sectorSize, sectorSize };
        using var disk = new WriteLog();
        disk.Write(image, 0, image.Length);
        var table = new GuidPartitionTable(disk, geometry);

        disk.Writes.Clear();
        var added = table.Create(64, 64, expected[0].Type, 4, "Added");
        Assert.Equal(1, added);
        var created = Assert.IsType<GuidPartitionInfo>(table[added]);
        Assert.NotEqual(Guid.Empty, created.Identity);
        var afterCreate = new[]
        {
            expected[0],
            new PartitionEntry(expected[0].Type, created.Identity, 64, 64, 4, "Added"),
            expected[1],
        };
        CheckPublication(afterCreate);

        disk.Writes.Clear();
        table.Delete(2); // The third occupied entry is in slot 4, with unused slots in between.
        CheckPublication(afterCreate.Take(2).ToArray());

        // A writable stream's first write can still fail after the operation starts.
        var committed = disk.ToArray();
        using var failing = new FailingDisk(committed, 0);
        var writable = new GuidPartitionTable(failing, geometry);
        Assert.Equal("Simulated failure of a write", Assert.Throws<IOException>(() => writable.Delete(0)).Message);
        AssertSameBytes(committed, failing.ToArray());
        using var cold = new MemoryStream(failing.ToArray(), false);
        Assert.Equal(afterCreate.Take(2).ToArray(), PartitionEntries(new GuidPartitionTable(cold, geometry)));

        void CheckPublication(PartitionEntry[] entries)
        {
            Assert.Equal(writePositions, disk.Writes);
            Assert.Equal(entries, PartitionEntries(table));
            var bytes = disk.ToArray();
            Assert.Equal(mbr, bytes.AsSpan(0, sectorSize).ToArray());
            AssertMirroredHeaders(bytes, sectorSize, lastLba);
            foreach (var (headerLba, arrayLba) in new[] { (1, 2), (lastLba, backupArrayLba) })
            {
                var header = bytes.AsSpan(headerLba * sectorSize, 92).ToArray();
                var headerCrc = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16));
                Array.Clear(header, 16, 4);
                Assert.Equal(headerCrc, ReferenceCrc32(header));
                Assert.Equal((ulong)(2 + EntryArrayBytes / sectorSize), BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(40)));
                Assert.Equal((ulong)(backupArrayLba - 1), BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(48)));
                Assert.Equal(BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(88)),
                    ReferenceCrc32(bytes.AsSpan(arrayLba * sectorSize, EntryArrayBytes)));
            }

            Assert.True(bytes.AsSpan(2 * sectorSize, EntryArrayBytes)
                .SequenceEqual(bytes.AsSpan(backupArrayLba * sectorSize, EntryArrayBytes)));
            using var reopened = new MemoryStream(bytes, false);
            Assert.Equal(entries, PartitionEntries(new GuidPartitionTable(reopened, geometry)));
        }
    }

    private readonly record struct PartitionEntry(Guid Type, Guid Identity, long First, long Last, long Attributes, string? Name);

    private static PartitionEntry[] PartitionEntries(PartitionTable table) => table.Partitions.Cast<GuidPartitionInfo>()
        .Select(p => new PartitionEntry(p.GuidType, p.Identity, p.FirstSector, p.LastSector, p.Attributes, p.Name))
        .ToArray();

    /// <summary>Encodes a compact GPT directly from the UEFI 2.11 section 5 layout, without DiscUtils writers.</summary>
    private static (byte[] Image, PartitionEntry[] Entries) BuildDeletionImage(int sectorSize, int count, bool overlapMetadata = false)
    {
        const int LastLba = 127;
        var arraySectors = EntryArrayBytes / sectorSize;
        var backupArrayLba = LastLba - arraySectors;
        var image = new byte[(LastLba + 1) * sectorSize];
        image[448] = 2; // Protective record starts at CHS 0/0/2 and LBA 1.
        image[450] = 0xEE;
        image[451] = image[452] = 2; // Last LBA is CHS 0/2/2 with 63 sectors per track.
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(454), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(458), LastLba);
        image[510] = 0x55;
        image[511] = 0xAA;

        PartitionEntry[] entries =
        [
            new(new Guid("0fc63daf-8483-4772-8e79-3d69d8477de4"), new Guid("bb62acac-2ffd-4c06-bc36-4f4aa0eaf8ac"),
                72, overlapMetadata ? backupArrayLba : 73, 1, "First"),
            new(new Guid("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7"), new Guid("c22fa672-d269-47f0-b44f-0c1a6c38c97a"),
                56, 58, 4, "Data"),
        ];
        var primaryArray = image.AsSpan(2 * sectorSize, EntryArrayBytes);
        for (var i = 0; i < count; i++)
        {
            var partition = entries[i];
            var entry = primaryArray.Slice(i * 4 * 128, 128);
            partition.Type.ToByteArray().AsSpan().CopyTo(entry);
            partition.Identity.ToByteArray().AsSpan().CopyTo(entry.Slice(16));
            BinaryPrimitives.WriteInt64LittleEndian(entry.Slice(32), partition.First);
            BinaryPrimitives.WriteInt64LittleEndian(entry.Slice(40), partition.Last);
            BinaryPrimitives.WriteInt64LittleEndian(entry.Slice(48), partition.Attributes);
            Encoding.Unicode.GetBytes(partition.Name ?? string.Empty).AsSpan().CopyTo(entry.Slice(56));
            image[(int)partition.First * sectorSize] = (byte)(0xA1 + i);
        }

        primaryArray.CopyTo(image.AsSpan(backupArrayLba * sectorSize, EntryArrayBytes));
        var arrayCrc = ReferenceCrc32(primaryArray);
        foreach (var (current, alternate, arrayLba) in new[] { (1, LastLba, 2), (LastLba, 1, backupArrayLba) })
        {
            var header = image.AsSpan(current * sectorSize, 92);
            "EFI PART"u8.CopyTo(header);
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(8), 0x10000);
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(12), 92);
            BinaryPrimitives.WriteInt64LittleEndian(header.Slice(24), current);
            BinaryPrimitives.WriteInt64LittleEndian(header.Slice(32), alternate);
            BinaryPrimitives.WriteInt64LittleEndian(header.Slice(40), 2 + arraySectors);
            BinaryPrimitives.WriteInt64LittleEndian(header.Slice(48), backupArrayLba - 1);
            new Guid("cfb2cf22-0542-4c01-93ff-dde44d169066").ToByteArray().AsSpan().CopyTo(header.Slice(56));
            BinaryPrimitives.WriteInt64LittleEndian(header.Slice(72), arrayLba);
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(80), 128);
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(84), 128);
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(88), arrayCrc);
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(16), ReferenceCrc32(header));
        }

        return (image, entries.Take(count).ToArray());
    }

    /// <summary>Bitwise reflected CRC-32 (IEEE polynomial), independent of the GPT CRC implementation.</summary>
    private static uint ReferenceCrc32(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xEDB88320u);
            }
        }

        return ~crc;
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
    /// Both headers where UEFI 2.10, 5.3.2 puts them, each pointing at the other and describing the same structure: the
    /// primary at LBA 1 with its entry array at <paramref name="primaryArrayLba"/>, the backup at
    /// <paramref name="lastLba"/> with its array in the sectors just before it.
    /// </summary>
    private static void AssertMirroredHeaders(
        byte[] disk, int sectorSize, long lastLba, int entryArrayBytes = EntryArrayBytes, long primaryArrayLba = 2)
    {
        var primary = HeaderAt(disk, 1, sectorSize);
        var backup = HeaderAt(disk, lastLba, sectorSize);
        Assert.Equal(1, primary.HeaderLba);
        Assert.Equal(lastLba, primary.AlternateHeaderLba);
        Assert.Equal(primaryArrayLba, primary.PartitionEntriesLba);
        Assert.Equal(lastLba, backup.HeaderLba);
        Assert.Equal(1, backup.AlternateHeaderLba);
        Assert.Equal(lastLba - ((entryArrayBytes + sectorSize - 1) / sectorSize), backup.PartitionEntriesLba);
        Assert.Equal(entryArrayBytes, primary.PartitionEntryCount * primary.PartitionEntrySize);
        Assert.Equal(primary.Version, backup.Version);
        Assert.Equal(primary.HeaderSize, backup.HeaderSize);
        Assert.Equal(primary.PartitionEntryCount, backup.PartitionEntryCount);
        Assert.Equal(primary.PartitionEntrySize, backup.PartitionEntrySize);
        Assert.Equal(primary.DiskGuid, backup.DiskGuid);
        Assert.Equal(primary.FirstUsable, backup.FirstUsable);
        Assert.Equal(primary.LastUsable, backup.LastUsable);
        Assert.Equal(primary.EntriesCrc, backup.EntriesCrc);
    }

    /// <summary>Changes the header at <paramref name="lba"/> and writes it back with a valid HeaderCRC32.</summary>
    private static void RewriteHeader(byte[] disk, long lba, int sectorSize, Action<GptHeader> change)
    {
        var header = HeaderAt(disk, lba, sectorSize);
        change(header);
        header.WriteTo(disk.AsSpan((int)(lba * sectorSize), sectorSize));
    }

    private static uint ArrayCrc(byte[] disk, long lba, int sectorSize, int bytes) =>
        Crc32LittleEndian.Compute(Crc32Algorithm.Common, disk, (int)(lba * sectorSize), bytes);

    /// <summary>The bytes of the usable LBAs of the table in <paramref name="disk"/>.</summary>
    private static byte[] UsableSpace(byte[] disk, int sectorSize)
    {
        var primary = new GptHeader(sectorSize);
        primary.ReadFrom(disk.AsSpan(sectorSize, sectorSize));
        var start = (int)(primary.FirstUsable * sectorSize);
        return disk.AsSpan(start, (int)((primary.LastUsable + 1) * sectorSize) - start).ToArray();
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

    /// <summary>The partitions of a table as text, to compare tables (types, ranges and names).</summary>
    private static List<string> Describe(GuidPartitionTable table) =>
        table.Partitions.OfType<GuidPartitionInfo>()
            .Select(p => $"{p.GuidType} {p.FirstSector}-{p.LastSector} {p.Name}")
            .ToList();

    /// <summary>A stream over another that counts the writes made through it, for sparse disks too big for memory.</summary>
    private sealed class WriteCounter(Stream inner) : Stream
    {
        public int Writes { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => inner.CanWrite;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value)
        {
            Writes++;
            inner.SetLength(value);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Writes++;
            inner.Write(buffer, offset, count);
        }

        public override void WriteByte(byte value)
        {
            Writes++;
            inner.WriteByte(value);
        }
    }

    /// <summary>
    /// A memory stream that records the position of every write. On .NET, a span write to a type derived from
    /// MemoryStream goes through Write(byte[], int, int), so overriding that sees every write once on every framework.
    /// </summary>
    private sealed class WriteLog : MemoryStream
    {
        public List<long> Writes { get; } = new();

        public override void Write(byte[] buffer, int offset, int count)
        {
            Writes.Add(Position);
            base.Write(buffer, offset, count);
        }

        public override void WriteByte(byte value)
        {
            Writes.Add(Position);
            base.WriteByte(value);
        }
    }

    /// <summary>
    /// A memory stream holding <c>contents</c> whose writes fail from a given one on. Span writes reach
    /// Write(byte[], int, int) here too (see <see cref="WriteLog"/>).
    /// </summary>
    private sealed class FailingDisk : MemoryStream
    {
        private int _writesLeft;

        public FailingDisk(byte[] contents, int writesBeforeFailure)
        {
            base.Write(contents, 0, contents.Length);
            Position = 0;
            _writesLeft = writesBeforeFailure;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Fail();
            base.Write(buffer, offset, count);
        }

        public override void WriteByte(byte value)
        {
            Fail();
            base.WriteByte(value);
        }

        private void Fail()
        {
            if (_writesLeft-- <= 0)
            {
                throw new IOException("Simulated failure of a write");
            }
        }
    }

    /// <summary>
    /// Adds a partition entry to both copies' entry arrays directly, as a table written elsewhere (or by an older
    /// DiscUtils) could hold it, and updates both headers' CRCs.
    /// </summary>
    private static void AddRawPartition(byte[] disk, int sectorSize, long lastLba, long first, long last)
    {
        var identity = Guid.NewGuid();
        foreach (var lba in new[] { 1L, lastLba })
        {
            var header = HeaderAt(disk, lba, sectorSize);
            var slot = (int)(header.PartitionEntriesLba * sectorSize);
            while (!IsZero(disk, slot, 16))
            {
                slot += header.PartitionEntrySize;
            }

            new GptEntry
            {
                PartitionType = GuidPartitionTypes.WindowsBasicData,
                Identity = identity,
                FirstUsedLogicalBlock = first,
                LastUsedLogicalBlock = last,
                Name = "raw",
            }.WriteTo(disk.AsSpan(slot, header.PartitionEntrySize));
            var arrayBytes = (int)(header.PartitionEntryCount * header.PartitionEntrySize);
            header.EntriesCrc = ArrayCrc(disk, header.PartitionEntriesLba, sectorSize, arrayBytes);
            header.WriteTo(disk.AsSpan((int)(lba * sectorSize), sectorSize));
        }
    }

    /// <summary>Asserts that every partition lies in the usable range and shares no LBA with another.</summary>
    private static void AssertPartitionsApart(GuidPartitionTable table)
    {
        var partitions = table.Partitions;
        for (var i = 0; i < partitions.Count; i++)
        {
            Assert.InRange(partitions[i].FirstSector, table.FirstUsableSector, partitions[i].LastSector);
            Assert.InRange(partitions[i].LastSector, partitions[i].FirstSector, table.LastUsableSector);
            for (var j = i + 1; j < partitions.Count; j++)
            {
                Assert.True(
                    partitions[i].LastSector < partitions[j].FirstSector
                    || partitions[j].LastSector < partitions[i].FirstSector,
                    $"Partitions {i} and {j} overlap");
            }
        }
    }

    private static bool IsZero(byte[] bytes, int offset, int count)
    {
        for (var i = offset; i < offset + count; i++)
        {
            if (bytes[i] != 0)
            {
                return false;
            }
        }

        return true;
    }
}
