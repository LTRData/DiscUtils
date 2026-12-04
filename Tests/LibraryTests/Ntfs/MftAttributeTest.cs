using System;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class MftAttributeTest
{
    [Fact]
    public void SplitExtentHasOneOwnerAndOneListEntry()
    {
        using var image = new SparseMemoryStream();
        byte[] expected;
        Range<long, long>[] mappings;
        using (var fs = NtfsTestVolume.Format(image))
        {
            int cluster = (int)fs.ClusterSize;
            expected = new byte[1600 * cluster];
            using (var stream = fs.OpenFile("file", FileMode.Create))
            {
                fs.SetAttributes("file", fs.GetAttributes("file") | FileAttributes.SparseFile);
                void Fragment(int start, int end)
                {
                    for (int i = start; i < end; i += 2)
                    {
                        expected[i * cluster] = (byte)(1 + i % 251);
                        stream.Position = i * cluster;
                        stream.Write(expected, i * cluster, cluster);
                    }
                    stream.Flush();
                }
                Fragment(0, 1000);

                // Leave room in two existing extent records, then grow the last extent.
                var file = fs.GetFile(fs.GetDirectoryEntry("file")!.Value.Reference);
                var extents = file.GetAttribute(AttributeType.Data, null).Records;
                Assert.True(extents.Count >= 3);
                foreach (var extent in extents.Take(2))
                {
                    int pos = (int)extent.StartVcn * cluster;
                    stream.Position = pos;
                    stream.Clear(120 * cluster);
                    Array.Clear(expected, pos, 120 * cluster);
                }
                stream.Flush();
                // Flush in small batches to split off a tail that fits either record.
                for (int i = 1000; i < 1600; i += 20)
                    Fragment(i, i + 20);
                stream.SetLength(expected.Length);
            }
            mappings = fs.PathToClusters("file").ToArray();
        }
        using var cold = new NtfsFileSystem(image);
        var owner = cold.GetFile(cold.GetDirectoryEntry("file")!.Value.Reference);
        var list = owner.GetStream(AttributeType.AttributeList, null)!.Value.GetContent<AttributeList>();
        var records = owner.Context.Mft.Records.Where(r => r.Reference == owner.MftReference || r.BaseFile == owner.MftReference);
        var physical = records.SelectMany(r => r.Attributes.Where(a => a.AttributeType == AttributeType.Data)
            .Select(a => (a.StartVcn, r.Reference, a.AttributeId))).OrderBy(a => a.StartVcn).ToArray();
        Assert.Equal(list.Where(a => a.Type == AttributeType.Data)
            .Select(a => ((long)a.StartVcn, a.BaseFileReference, a.AttributeId)), physical);
        Assert.Equal(physical.Length, physical.Select(a => a.StartVcn).Distinct().Count());
        Assert.Equal(mappings, cold.PathToClusters("file"));
        Assert.Equal(expected, cold.ReadAllBytes("file"));
        using var report = new StringWriter();
        Assert.True(new NtfsFileSystemChecker(image).Check(report, ReportLevels.Errors), report.ToString());
        cold.DeleteFile("file");
        Assert.All(mappings, r => Assert.False(cold.IsClusterInUse(r.Offset)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(600)]
    public void DeleteNamedDataPersistsAndReleasesOnlyItsAllocation(int blocks)
    {
        using var image = new SparseMemoryStream();
        long[] clusters;
        long id;
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.WriteAllBytes("file", new byte[] { 13 });
            fs.WriteAllBytes("file:keep", new byte[] { 17 });
            fs.CreateHardLink("file", "link");
            id = fs.GetFileId("file");
            var file = fs.GetFile(fs.GetDirectoryEntry("file")!.Value.Reference);
            using (var stream = fs.OpenFile("file:drop", FileMode.Create))
            {
                if (blocks > 1)
                    file.GetAttribute(AttributeType.Data, "drop").Flags |= AttributeFlags.Sparse;
                stream.WriteByte(9);
                var block = new byte[fs.ClusterSize];
                for (int i = 0; i < blocks; i++)
                {
                    stream.Position = 2L * i * block.Length;
                    stream.Write(block, 0, block.Length);
                }
            }

            var data = file.GetAttribute(AttributeType.Data, "drop");
            Assert.Equal(blocks != 0, data.IsNonResident);
            if (blocks > 1)
                Assert.True(data.Records.Count > 1);
            clusters = fs.PathToClusters("file:drop").SelectMany(r =>
                Enumerable.Range(0, (int)r.Count).Select(i => r.Offset + i)).ToArray();
        }
        void Verify(NtfsFileSystem fs)
        {
            Assert.Equal(new[] { "keep" }, fs.GetAlternateDataStreams("file"));
            Assert.Throws<FileNotFoundException>(() => fs.OpenFile("link:drop:$DATA", FileMode.Open));
            Assert.Equal(id, fs.GetFileId("link"));
            Assert.Equal(2, fs.GetHardLinkCount("file"));
            Assert.Equal(new byte[] { 17 }, fs.ReadAllBytes("link:keep"));
            Assert.Equal(new byte[] { 13 }, fs.ReadAllBytes("file"));
            Assert.All(clusters, c => Assert.False(fs.IsClusterInUse(c)));
        }
        using (var fs = new NtfsFileSystem(image))
        {
            fs.DeleteFile("link:drop:$DATA");
            // Remount before any other file access could cause a metadata flush.
            Assert.DoesNotContain("drop", fs.GetAlternateDataStreams("file"));
            Assert.All(clusters, c => Assert.False(fs.IsClusterInUse(c)));
        }
        using var reopened = new NtfsFileSystem(image);
        Verify(reopened);
        using var report = new StringWriter();
        Assert.True(new NtfsFileSystemChecker(image).Check(report, ReportLevels.Errors), report.ToString());
    }

    [Fact]
    public void FirstMftGrowthPersistsBitsForEveryInitializedRecord()
    {
        using var image = new SparseMemoryStream();
        using (var fs = NtfsTestVolume.Format(image))
        {
            for (var index = 29; index <= 32; ++index)
            {
                var name = $"file{index}";
                fs.OpenFile(name, FileMode.CreateNew).Dispose();
                Assert.Equal((long)index, fs.GetDirectoryEntry(name)!.Value.Reference.MftIndex);
            }
        }

        using var reopened = new NtfsFileSystem(image);
        var mft = reopened.GetFile(0);
        Assert.Equal(128L * 1024, mft.Context.Mft.DataAttribute.PrimaryRecord.InitializedDataLength);
        var bitmap = mft.GetAttribute(AttributeType.Bitmap, null).PrimaryRecord;
        Assert.Equal(4096, bitmap.AllocatedLength);
        Assert.Equal(16, bitmap.InitializedDataLength);
        // System records 0–15 and files 24–32 are in use. Every remaining slot is free.
        byte[] expected = [0xFF, 0xFF, 0, 0xFF, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        Assert.Equal(expected, reopened.ReadAllBytes("$MFT::$BITMAP"));
    }

    [Theory]
    [InlineData(6, false, 64)]  // The volume-based limit is below the minimum batch.
    [InlineData(8, false, 64)]
    [InlineData(9, false, 128)] // The volume-based limit falls between two whole batches.
    [InlineData(32, false, 128)]
    [InlineData(32, true, 64)]
    public void MftGrowthUsesVolumeCapacityAndFreeSpace(int volumeMiB, bool nearlyFull, int expectedGrowth)
    {
        using var image = new SparseMemoryStream();
        var geometry = Geometry.FromCapacity(volumeMiB * 1024L * 1024);
        long end;
        using (var fs = NtfsFileSystem.Format(image, "", geometry, 0, geometry.TotalSectorsLong))
        {
            fs.OpenFile("filler", FileMode.CreateNew).Dispose();
            var mft = FillThroughLastRecord(fs);
            if (nearlyFull)
            {
                // All preparatory directory and object-ID index splits have already occurred.
                using var filler = fs.OpenFile("filler", FileMode.Open);
                long budget = 96L * mft.RecordSize;
                filler.SetLength(fs.AvailableSpace - budget);
                Assert.Equal(budget, fs.AvailableSpace);
            }

            fs.OpenFile("trigger", FileMode.CreateNew).Dispose();
            end = mft.DataAttribute.Length / mft.RecordSize;
            Assert.Equal(576 + expectedGrowth, end);
        }
        using var reopened = new NtfsFileSystem(image);
        var table = reopened.GetFile(0).Context.Mft;
        Assert.Equal(end * table.RecordSize, table.DataAttribute.Length);
    }

    [Fact]
    public void FailedMftExtensionReleasesRecordReservation()
    {
        using var image = new SparseMemoryStream();
        var geometry = Geometry.FromCapacity(32L << 20);
        using (var fs = NtfsFileSystem.Format(image, "", geometry, 0, geometry.TotalSectorsLong))
        {
            using var filler = fs.OpenFile("filler", FileMode.CreateNew);
            var mft = FillThroughLastRecord(fs);
            long budget = 64L * mft.RecordSize - fs.ClusterSize;
            filler.SetLength(fs.AvailableSpace - budget);
            Assert.Equal(budget, fs.AvailableSpace);
            var bitmap = fs.ReadAllBytes("$Bitmap");

            for (int attempt = 0; attempt < 2; attempt++)
            {
                Assert.Equal("Out of disk space", Assert.Throws<IOException>(() =>
                    fs.OpenFile("trigger", FileMode.CreateNew)).Message);
                Assert.Null(mft.GetRecord(576, false));
                Assert.Equal(576L * mft.RecordSize, mft.DataAttribute.Length);
                Assert.Equal(bitmap, fs.ReadAllBytes("$Bitmap"));
                Assert.Equal(budget, fs.AvailableSpace);
            }

            // Make room for the extension and the namespace entry, then retry on this mount.
            // The space is available to other files once the filler's record no longer maps it on disk.
            filler.SetLength(0);
            filler.Flush();
            fs.WriteAllBytes("trigger", new byte[] { 42 });
            Assert.Equal(576L, fs.GetDirectoryEntry("trigger")!.Value.Reference.MftIndex);
        }

        using var reopened = new NtfsFileSystem(image);
        Assert.Equal(576L, reopened.GetDirectoryEntry("trigger")!.Value.Reference.MftIndex);
        Assert.Equal(new byte[] { 42 }, reopened.ReadAllBytes("trigger"));
    }

    [Theory]
    [InlineData(15)]
    [InlineData(16)]
    public void MinimumExtensionOwnsExactlySixteenClusters(int free)
    {
        using var image = new MemoryStream();
        var geometry = Geometry.FromCapacity(32L << 20);
        using var fs = NtfsFileSystem.Format(image, "", geometry, 0, geometry.TotalSectorsLong);
        using var filler = fs.OpenFile("filler", FileMode.CreateNew);
        var mft = FillThroughLastRecord(fs);
        filler.SetLength(fs.AvailableSpace - free * fs.ClusterSize);
        var before = CheckAllocation(fs, 576, free);

        if (free == 15)
        {
            Assert.Equal("Out of disk space", Assert.Throws<IOException>(
                () => mft.AllocateRecord(FileRecordFlags.None, false)).Message);
            Assert.Equal(before, CheckAllocation(fs, 576, 15));
            fs.GetFile(0).UpdateRecordInMft();
            using (var published = NtfsTestVolume.RemountReadOnly(image))
                Assert.Equal(before, CheckAllocation(published, 576, 15));

            filler.SetLength(filler.Length - fs.ClusterSize);
            filler.Flush();
            before = CheckAllocation(fs, 576, 16);
        }

        var originalMapping = mft.DataAttribute.GetClusters().SelectMany(r =>
            Enumerable.Range((int)r.Offset, (int)r.Count)).ToArray();
        Assert.Equal(576L, mft.AllocateRecord(FileRecordFlags.None, false).MasterFileTableIndex);
        var after = CheckAllocation(fs, 640, 0);
        var extension = mft.DataAttribute.GetClusters().SelectMany(r =>
            Enumerable.Range((int)r.Offset, (int)r.Count)).Except(originalMapping).ToArray();
        Assert.Equal(16, extension.Length);
        foreach (int lcn in extension)
        {
            Assert.Equal(0, before[lcn >> 3] & (1 << (lcn & 7)));
            before[lcn >> 3] |= (byte)(1 << (lcn & 7));
        }
        Assert.Equal(before, after);
        fs.GetFile(0).UpdateRecordInMft();
        using var cold = NtfsTestVolume.RemountReadOnly(image);
        Assert.Equal(after, CheckAllocation(cold, 640, 0));
    }

    private static byte[] CheckAllocation(NtfsFileSystem fs, int records, int free)
    {
        var file = fs.GetFile(0);
        var table = file.Context.Mft;
        Assert.Equal(4096, fs.ClusterSize);
        Assert.Equal(1024, table.RecordSize);
        long length = (long)records * table.RecordSize;
        var data = table.DataAttribute;
        Assert.Equal(length, data.Length);
        Assert.Equal(length, data.PrimaryRecord.InitializedDataLength);
        Assert.Equal(length, data.PrimaryRecord.AllocatedLength);
        var bitmap = fs.ReadAllBytes("$Bitmap");
        var mapped = data.GetClusters().SelectMany(r => Enumerable.Range((int)r.Offset, (int)r.Count)).ToArray();
        Assert.Equal(length / fs.ClusterSize, mapped.LongLength);
        Assert.Equal(mapped.Length, mapped.Distinct().Count());
        Assert.All(mapped, lcn => Assert.True((bitmap[lcn >> 3] & (1 << (lcn & 7))) != 0));
        long used = 0;
        for (long i = 0; i < fs.TotalClusters; ++i)
            used += (bitmap[i >> 3] >> (int)(i & 7)) & 1;
        Assert.Equal(fs.TotalClusters - free, used);
        Assert.Equal(used, file.Context.ClusterBitmap.GetUsedClustersCount());
        Assert.Equal((long)free * fs.ClusterSize, fs.AvailableSpace);
        using var entries = file.GetAttribute(AttributeType.Bitmap, null).Open(FileAccess.Read);
        entries.Position = 576 / 8;
        int bits = entries.ReadByte();
        Assert.Equal(records > 576, bits >= 0 && (bits & 1) != 0);
        return bitmap;
    }

    [Fact]
    public void FailedRecordReservationCompensationRetiresTheMount()
    {
        using var image = new MemoryStream();
        using var disk = new AllocationOwnershipTest.Device(image);
        var geometry = Geometry.FromCapacity(32L << 20);
        using var fs = NtfsFileSystem.Format(disk, "", geometry, 0, geometry.TotalSectorsLong);
        using var filler = fs.OpenFile("filler", FileMode.CreateNew);
        var mft = FillThroughLastRecord(fs);
        filler.SetLength(fs.AvailableSpace - 15 * fs.ClusterSize);
        var file = fs.GetFile(0);
        long target = file.GetAttribute(AttributeType.Bitmap, null).GetClusters().First().Offset * fs.ClusterSize + 576 / 8;
        bool reserved = false;
        disk.BeforeWrite = (pos, bytes) =>
        {
            long offset = target - pos;
            if (offset < 0 || offset >= bytes.Length) return;
            bool set = (bytes[(int)offset] & 1) != 0;
            if (reserved && !set) throw disk.Error;
            reserved |= set;
        };

        var error = Assert.Throws<AggregateException>(() => mft.AllocateRecord(FileRecordFlags.None, false));
        var causes = error.Flatten().InnerExceptions;
        Assert.Equal("Out of disk space", Assert.IsType<IOException>(causes[0]).Message);
        Assert.Same(disk.Error, causes[1]);
        Assert.True(file.State.IsFaulted);
        int writes = disk.Mutations;
        var first = Assert.Throws<IOException>(() => fs.AvailableSpace).InnerException;
        Assert.Equal(causes, Assert.IsType<AggregateException>(first!.InnerException).Flatten().InnerExceptions);
        file.State.SetFault("later failure", new IOException());
        Assert.Same(first, Assert.Throws<IOException>(filler.Flush).InnerException);
        Assert.Throws<IOException>(() => filler.WriteByte(42));
        filler.Dispose();
        fs.Dispose();
        fs.Dispose();
        Assert.Equal(writes, disk.Mutations);
        Assert.True(disk.CanRead);
    }

    private static MasterFileTable FillThroughLastRecord(NtfsFileSystem fs)
    {
        var mft = fs.GetFile(0).Context.Mft;
        for (int i = 0; mft.GetRecord(575, false) == null; i++)
            fs.OpenFile($"f{i}", FileMode.CreateNew).Dispose();
        Assert.Equal(576L * mft.RecordSize, mft.DataAttribute.Length);
        return mft;
    }
}
