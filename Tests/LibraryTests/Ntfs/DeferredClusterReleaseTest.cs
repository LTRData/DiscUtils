using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

/// <summary>
/// Clusters a file gives up stay allocated until the file records that mapped them have been rewritten. An independent
/// snapshot therefore never contains a record mapping a free cluster, or two files mapping the same cluster.
/// </summary>
public class DeferredClusterReleaseTest
{
    private const int Cluster = 4096;

    private static byte[] Pattern(int clusters, int seed)
    {
        var data = new byte[clusters * Cluster];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static NtfsAttribute Data(NtfsFileSystem fs, string path) =>
        fs.GetFile(fs.GetDirectoryEntry(path)!.Value.Reference).GetAttribute(AttributeType.Data, null);

    private static long[] Mapped(NtfsFileSystem fs, string path) =>
        [.. Data(fs, path).GetClusters().SelectMany(r => Enumerable.Range(0, (int)r.Count).Select(i => r.Offset + i))];

    /// <summary>
    /// Every cluster mapped by an in-use file record is allocated, and no cluster is mapped by records of two files.
    /// </summary>
    private static void AssertConsistent(MemoryStream image)
    {
        using var fs = NtfsTestVolume.RemountReadOnly(image);
        var owners = new Dictionary<long, long>();
        foreach (var record in fs.GetFile(MasterFileTable.MftIndex).Context.Mft.Records)
        {
            if ((record.Flags & FileRecordFlags.InUse) == 0)
            {
                continue;
            }

            var owner = record.BaseFile.Value == 0 ? record.MasterFileTableIndex : record.BaseFile.MftIndex;
            foreach (var range in record.Attributes.SelectMany(a => a.GetClusters()))
            {
                for (var lcn = range.Offset; lcn < range.Offset + range.Count; ++lcn)
                {
                    Assert.True(fs.IsClusterInUse(lcn), $"MFT record {record.MasterFileTableIndex} maps free cluster {lcn}");
                    if (owners.TryGetValue(lcn, out var other))
                    {
                        Assert.True(other == owner, $"Cluster {lcn} is mapped by files {other} and {owner}");
                    }
                    else
                    {
                        owners.Add(lcn, owner);
                    }
                }
            }
        }
    }

    private sealed class Volume : IDisposable
    {
        internal readonly MemoryStream Image = new();
        internal readonly AllocationOwnershipTest.Device Disk;
        internal readonly NtfsFileSystem Fs;
        private readonly long _bitmapStart;
        private readonly long _bitmapSize;
        internal int BitmapWrites;

        internal Volume()
        {
            const int size = 16 << 20;
            Disk = new AllocationOwnershipTest.Device(Image);
            Image.SetLength(size);
            Fs = NtfsFileSystem.Format(Disk, "A8", Geometry.FromCapacity(size), 0, size / 512);
            var map = Fs.GetFile(MasterFileTable.BitmapIndex).GetAttribute(AttributeType.Data, null);
            _bitmapStart = map.OffsetToAbsolutePos(0);
            _bitmapSize = map.Length;
        }

        internal bool IsBitmap(long pos, int count) => pos < _bitmapStart + _bitmapSize && pos + count > _bitmapStart;

        internal NtfsFileSystem Snapshot() => NtfsTestVolume.RemountReadOnly(Image);

        /// <summary>Counts volume bitmap writes from now on.</summary>
        internal void CountBitmapWrites()
        {
            BitmapWrites = 0;
            Disk.BeforeWrite = (pos, bytes) =>
            {
                if (IsBitmap(pos, bytes.Length))
                {
                    ++BitmapWrites;
                }
            };
        }

        /// <summary>Checks the image as it stands before each backing write from now on, which is the state every earlier write left.</summary>
        internal void CheckEveryWrite() => Disk.BeforeWrite = (_, _) => AssertConsistent(Image);

        /// <summary>Takes every free cluster. The filler's record is published.</summary>
        internal SparseStream Fill()
        {
            var filler = Fs.OpenFile("filler", FileMode.Create);
            filler.SetLength(Fs.AvailableSpace);
            filler.Flush();
            Assert.Equal(0, Fs.AvailableSpace);
            return filler;
        }

        public void Dispose()
        {
            Disk.BeforeWrite = null;
            Fs.Dispose();
            Disk.Dispose();
            Image.Dispose();
        }
    }

    [Fact]
    public void SpaceFreedByAnUnpublishedShrinkIsNotGivenToAnotherFile()
    {
        using var v = new Volume();
        using var a = v.Fs.OpenFile("a", FileMode.Create, FileAccess.ReadWrite);
        a.Write(Pattern(32, 1));
        a.Flush();
        using var b = v.Fs.OpenFile("b", FileMode.Create, FileAccess.ReadWrite);
        b.Flush();
        using var filler = v.Fill();

        a.SetLength(0);

        // The record of "a" on disk still maps its 32 clusters. They must not be handed to "b".
        var other = Pattern(16, 2);
        var failure = Record.Exception(() =>
        {
            b.Write(other);
            b.Flush();
        });
        AssertConsistent(v.Image);
        Assert.IsType<IOException>(failure);
        Assert.Contains("Out of disk space", failure.Message);

        // Publishing "a" makes the space available.
        a.Flush();
        Assert.Equal(32L * Cluster, v.Fs.AvailableSpace);
        b.Position = 0;
        b.Write(other);
        b.Flush();
        AssertConsistent(v.Image);
        using var snapshot = v.Snapshot();
        Assert.Equal(other, snapshot.ReadAllBytes("b"));
        Assert.Equal(0, snapshot.GetFileLength("a"));
    }

    [Fact]
    public void AnUnpublishedShrinkLeavesThePreviousFileOnDisk()
    {
        using var v = new Volume();
        var content = Pattern(32, 3);
        using var a = v.Fs.OpenFile("a", FileMode.Create, FileAccess.ReadWrite);
        a.Write(content);
        a.Flush();
        var used = v.Fs.UsedSpace;
        v.CountBitmapWrites();

        a.SetLength(4 * Cluster);

        Assert.Equal(0, v.BitmapWrites);
        Assert.Equal(used, v.Fs.UsedSpace);
        using (var before = v.Snapshot())
        {
            Assert.Equal(used, before.UsedSpace);
            Assert.Equal(content, before.ReadAllBytes("a"));
        }

        a.Flush();

        Assert.True(v.BitmapWrites > 0);
        Assert.Equal(used - (28 * Cluster), v.Fs.UsedSpace);
        AssertConsistent(v.Image);
        using var after = v.Snapshot();
        Assert.Equal(used - (28 * Cluster), after.UsedSpace);
        Assert.Equal(content.Take(4 * Cluster), after.ReadAllBytes("a"));
    }

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(true, false, 0)]
    [InlineData(false, true, 0)]
    [InlineData(true, true, 0)]
    // A few retained bytes make the data resident. Its conversion back allocates from the held clusters too.
    [InlineData(false, false, 100)]
    [InlineData(false, true, 100)]
    public async Task ATruncatedFileReusesItsOwnClustersOnAFullVolume(bool reopen, bool asyncIo, int keep)
    {
        using var v = new Volume();
        var a = v.Fs.OpenFile("a", FileMode.Create, FileAccess.ReadWrite);
        a.Write(Pattern(32, 4));
        a.Flush();
        var original = Mapped(v.Fs, "a");
        using var filler = v.Fill();
        v.CountBitmapWrites();

        if (reopen)
        {
            a.Dispose();
            a = v.Fs.OpenFile("a", FileMode.Create, FileAccess.ReadWrite);
        }
        else
        {
            a.SetLength(keep);
            a.Position = 0;
        }

        var replacement = Pattern(32, 5);
        if (asyncIo)
        {
            await a.WriteAsync(replacement);
        }
        else
        {
            a.Write(replacement);
        }

        Assert.Equal(0, v.Fs.AvailableSpace);
        a.Flush();

        // Nothing was freed and nothing was reserved, so the volume bitmap was never written.
        Assert.Equal(0, v.BitmapWrites);
        Assert.Equal(0, v.Fs.AvailableSpace);
        Assert.Equal(original.OrderBy(c => c), Mapped(v.Fs, "a").OrderBy(c => c));
        AssertConsistent(v.Image);
        a.Dispose();
        using var snapshot = v.Snapshot();
        Assert.Equal(replacement, snapshot.ReadAllBytes("a"));
        Assert.Equal(0, snapshot.AvailableSpace);
    }

    [Fact]
    public void APartlyReusedShrinkFreesTheRest()
    {
        using var v = new Volume();
        using var a = v.Fs.OpenFile("a", FileMode.Create, FileAccess.ReadWrite);
        a.Write(Pattern(32, 6));
        a.Flush();
        var used = v.Fs.UsedSpace;

        a.SetLength(8 * Cluster);
        a.Position = 8 * Cluster;
        var tail = Pattern(4, 7);
        a.Write(tail);
        Assert.Equal(used, v.Fs.UsedSpace);
        a.Flush();

        Assert.Equal(used - (20 * Cluster), v.Fs.UsedSpace);
        Assert.Single(Data(v.Fs, "a").GetClusters());
        AssertConsistent(v.Image);
        using var snapshot = v.Snapshot();
        Assert.Equal(used - (20 * Cluster), snapshot.UsedSpace);
        Assert.Equal(tail, snapshot.ReadAllBytes("a").Skip(8 * Cluster));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedWriteIntoReusedClustersKeepsThemHeld(bool asyncIo)
    {
        using var v = new Volume();
        using var a = v.Fs.OpenFile("a", FileMode.Create, FileAccess.ReadWrite);
        v.Fs.SetAttributes("a", v.Fs.GetAttributes("a") | FileAttributes.SparseFile);
        a.Write(Pattern(16, 8));
        a.Flush();
        var original = Mapped(v.Fs, "a");
        using var filler = v.Fill();
        var bitmap = v.Image.ToArray();

        // Punch the whole file out, then fail the payload of the write that takes the clusters back.
        var buffer = Data(v.Fs, "a").RawBuffer;
        async Task Write(byte[] data)
        {
            if (asyncIo)
            {
                await buffer.WriteAsync(0, data.AsMemory(), default);
            }
            else
            {
                buffer.Write(0, data, 0, data.Length);
            }
        }

        if (asyncIo)
        {
            await buffer.ClearAsync(0, 16 * Cluster, default);
        }
        else
        {
            buffer.Clear(0, 16 * Cluster);
        }

        var replacement = Pattern(16, 9);
        var failed = false;
        v.Disk.BeforeWrite = (pos, bytes) =>
        {
            Assert.False(v.IsBitmap(pos, bytes.Length));
            if (!failed && bytes.Length >= Cluster && bytes[0] == replacement[0] && bytes[1] == replacement[1])
            {
                failed = true;
                v.Disk.FailAfter(bytes, 0);
            }
        };
        Assert.Same(v.Disk.Error, await Assert.ThrowsAsync<IOException>(() => Write(replacement)));
        Assert.True(failed);
        Assert.Empty(Mapped(v.Fs, "a"));
        Assert.Equal(0, v.Fs.AvailableSpace);

        // The clusters went back to the file's held ranges, not to the bitmap: a retry gets them again.
        await Write(replacement);
        Assert.Equal(original.OrderBy(c => c), Mapped(v.Fs, "a").OrderBy(c => c));
        a.Flush();
        v.Disk.BeforeWrite = null;
        Assert.Equal(0, v.Fs.AvailableSpace);
        AssertConsistent(v.Image);
        using var snapshot = v.Snapshot();
        Assert.Equal(replacement, snapshot.ReadAllBytes("a"));
        Assert.Equal(bitmap.Length, v.Image.Length);
    }

    [Fact]
    public void AFailedWriteIntoReusedClustersStillFreesThemAtPublication()
    {
        using var v = new Volume();
        using var a = v.Fs.OpenFile("a", FileMode.Create, FileAccess.ReadWrite);
        v.Fs.SetAttributes("a", v.Fs.GetAttributes("a") | FileAttributes.SparseFile);
        a.Write(Pattern(16, 10));
        a.Flush();
        var used = v.Fs.UsedSpace;

        var buffer = Data(v.Fs, "a").RawBuffer;
        buffer.Clear(0, 16 * Cluster);
        var replacement = Pattern(16, 11);
        v.Disk.BeforeWrite = (pos, bytes) =>
        {
            if (!v.IsBitmap(pos, bytes.Length) && bytes.Length >= Cluster && bytes[0] == replacement[0] && bytes[1] == replacement[1])
            {
                v.Disk.FailAfter(bytes, 0);
            }
        };
        Assert.Same(v.Disk.Error, Assert.Throws<IOException>(() => buffer.Write(0, replacement, 0, replacement.Length)));
        v.Disk.BeforeWrite = null;
        Assert.Equal(used, v.Fs.UsedSpace);

        a.Flush();

        Assert.Equal(used - (16 * Cluster), v.Fs.UsedSpace);
        AssertConsistent(v.Image);
        using var snapshot = v.Snapshot();
        Assert.Equal(used - (16 * Cluster), snapshot.UsedSpace);
        Assert.Equal(new byte[16 * Cluster], snapshot.ReadAllBytes("a"));
    }

    [Theory]
    [InlineData("truncate")]
    [InlineData("delete")]
    [InlineData("resident")]
    [InlineData("punch")]
    [InlineData("compressed")]
    [InlineData("stream")]
    [InlineData("extents")]
    public void EveryBackingWriteLeavesMappedClustersAllocated(string scenario)
    {
        using var v = new Volume();
        if (scenario == "extents")
        {
            // Alternating clusters need more mapping pairs than one file record holds.
            using var b = v.Fs.OpenFile("b", FileMode.Create, FileAccess.ReadWrite);
            v.Fs.SetAttributes("b", v.Fs.GetAttributes("b") | FileAttributes.SparseFile);
            var block = Pattern(1, 17);
            for (var i = 0; i < 800; i += 2)
            {
                b.Position = (long)i * Cluster;
                b.Write(block);
            }

            b.Flush();
            Assert.True(Data(v.Fs, "b").Records.Count > 1);
        }

        var compressed = scenario == "compressed";
        using (var a = v.Fs.OpenFile("a", FileMode.Create, FileAccess.ReadWrite, new NewFileOptions(compressed, false, null)))
        {
            if (scenario == "punch")
            {
                v.Fs.SetAttributes("a", v.Fs.GetAttributes("a") | FileAttributes.SparseFile);
            }

            a.Write(Pattern(48, 12));
        }

        using (var named = v.Fs.OpenFile("a:extra", FileMode.Create, FileAccess.ReadWrite))
        {
            named.Write(Pattern(8, 13));
        }

        var used = v.Fs.UsedSpace;
        v.CheckEveryWrite();

        switch (scenario)
        {
            case "truncate":
                using (var a = v.Fs.OpenFile("a", FileMode.Open, FileAccess.ReadWrite))
                {
                    a.SetLength(5 * Cluster);
                    a.Flush();
                    a.SetLength(0);
                }

                break;
            case "delete":
                v.Fs.DeleteFile("a");
                break;
            case "resident":
                using (var a = v.Fs.OpenFile("a", FileMode.Open, FileAccess.ReadWrite))
                {
                    a.SetLength(100);
                }

                break;
            case "punch":
                using (var a = v.Fs.OpenFile("a", FileMode.Open, FileAccess.ReadWrite))
                {
                    a.Position = 16 * Cluster;
                    a.Clear(16 * Cluster);
                    a.Flush();
                    a.Position = 20 * Cluster;
                    a.Write(Pattern(4, 14));
                }

                break;
            case "compressed":
                using (var a = v.Fs.OpenFile("a", FileMode.Open, FileAccess.ReadWrite))
                {
                    // Compressible data needs fewer clusters than the random data it replaces.
                    a.Write(new byte[32 * Cluster]);
                    a.Flush();
                    a.Position = 0;
                    a.Write(Pattern(16, 15));
                }

                break;
            case "stream":
                v.Fs.DeleteFile("a:extra");
                break;
            case "extents":
                using (var b = v.Fs.OpenFile("b", FileMode.Open, FileAccess.ReadWrite))
                {
                    // The extension record is reset as the truncation passes it, before the base record is rewritten.
                    b.SetLength((20 * Cluster) - 1);
                    Assert.Single(Data(v.Fs, "b").Records);
                }

                break;
        }

        v.Disk.BeforeWrite = null;
        AssertConsistent(v.Image);
        Assert.True(v.Fs.UsedSpace < used);
        using var snapshot = v.Snapshot();
        Assert.Equal(v.Fs.UsedSpace, snapshot.UsedSpace);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(40)]
    public void HeldRangesAreOrderedAndMergedHoweverTheyArrive(int late)
    {
        // Ranges [10k, 10k+5) for even k in order, then the odd ones in reverse: every late range joins two neighbours.
        var held = new HeldClusters();
        for (var k = 0; k <= 2 * late; k += 2)
        {
            held.Add(10 * k, 5);
            held.Add((10 * k) + 5, 5);
        }

        for (var k = (2 * late) - 1; k > 0; k -= 2)
        {
            held.Add(10 * k, 10);
        }

        Assert.Equal(new Range<long, long>(0, 10 * ((2 * late) + 1)), held.Next);

        // A range that starts at the preferred cluster is taken before the highest one.
        held.Add(100_000, 7);
        held.Add(50_000, 9);
        Assert.True(held.TryTake(4, 50_000, out var taken));
        Assert.Equal(new Range<long, long>(50_000, 4), taken);
        Assert.True(held.TryTake(100, 12345, out taken));
        Assert.Equal(new Range<long, long>(100_000, 7), taken);
        Assert.Equal(new Range<long, long>(50_004, 5), held.Next);
        held.RemoveNextPrefix(5);
        held.RemoveNextPrefix(10 * ((2 * late) + 1));
        Assert.True(held.IsEmpty);
        Assert.False(held.TryTake(1, -1, out _));
    }

    [Theory]
    [InlineData(0, 10, 4)]
    [InlineData(2, 12, 4)]
    [InlineData(12, 11, 1)]
    public void ConflictingHeldRangesCannotBeTakenOrReleased(int late, long start, long count)
    {
        var held = new HeldClusters();
        held.Add(10, 4);
        for (var i = 0; i <= late; ++i)
        {
            held.Add(1000 - 10 * i, 2);
        }
        held.Add(start, count);
        Assert.Throws<IOException>(() => held.TryTake(1, start, out _));
        Assert.Throws<IOException>(() => held.Next);
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(1, 0)]
    [InlineData(long.MaxValue, 1)]
    public void HeldRangeEndsMustBeRepresentable(long start, long count)
    {
        var held = new HeldClusters();
        Assert.Throws<IOException>(() => held.Add(start, count));
    }

    [Fact]
    public void FailurePublishingAnExtensionLeavesHeldBitsAvailableForRetry()
    {
        using var v = new Volume();
        v.Fs.WriteAllBytes("a", Pattern(8, 41));
        for (var i = 0; i < 32; ++i)
        {
            v.Fs.WriteAllBytes($"a:extra-{i}", [1, 2]);
        }

        using var stream = v.Fs.OpenFile("a", FileMode.Open, FileAccess.ReadWrite);
        var owner = v.Fs.GetFile(v.Fs.GetDirectoryEntry("a")!.Value.Reference);
        var extension = owner.AllAttributes.SelectMany(a => a.Extents.Keys)
            .Select(reference => reference.File).First(reference => reference != owner.MftReference);
        var mft = owner.Context.Mft;
        var pos = mft.DataAttribute.OffsetToAbsolutePos(mft.GetRecordOffset(extension));
        var basePos = (int)mft.DataAttribute.OffsetToAbsolutePos(mft.GetRecordOffset(owner.MftReference));
        var before = v.Image.ToArray();
        var original = Mapped(v.Fs, "a");
        stream.SetLength(2 * Cluster);
        v.Disk.BeforeWrite = (start, bytes) =>
        {
            var low = (int)Math.Max(pos, start);
            var high = (int)Math.Min(pos + mft.RecordSize, start + bytes.Length);
            if (low < high && !bytes.Slice((int)(low - start), high - low).SequenceEqual(before.AsSpan(low, high - low)))
            {
                throw new IOException("extension publication");
            }
        };
        Assert.Contains("extension publication", Assert.Throws<IOException>(() => stream.Flush()).Message);
        v.Disk.BeforeWrite = null;
        Assert.False(before.AsSpan(basePos, mft.RecordSize).SequenceEqual(v.Image.GetBuffer().AsSpan(basePos, mft.RecordSize)));
        using (var snapshot = v.Snapshot())
        {
            Assert.All(original, lcn => Assert.True(snapshot.IsClusterInUse(lcn)));
        }

        stream.Flush();
        using var reopened = v.Snapshot();
        Assert.Equal(2, original.Count(reopened.IsClusterInUse));
        Assert.Equal(2 * Cluster, reopened.GetFileLength("a"));
        Assert.Equal([1, 2], reopened.ReadAllBytes("a:extra-31"));
    }

    [Fact]
    public void ContradictoryHeldOwnershipFaultsPublicationBeforeBitmapRelease()
    {
        using var v = new Volume();
        var content = Pattern(4, 17);
        v.Fs.WriteAllBytes("a", content);
        var owner = v.Fs.GetFile(v.Fs.GetDirectoryEntry("a")!.Value.Reference);
        var lcn = Mapped(v.Fs, "a")[0];
        owner.HeldClusters.Add(lcn, 1);
        owner.HeldClusters.Add(lcn, 1);
        owner.MarkMftRecordDirty();
        v.CountBitmapWrites();

        Assert.Throws<IOException>(() => owner.UpdateRecordInMft());
        Assert.True(owner.State.IsFaulted);
        Assert.Throws<IOException>(() => owner.HeldClusters.TryTake(1, lcn, out _));
        Assert.Equal(0, v.BitmapWrites);
        using var disk = v.Snapshot();
        Assert.True(disk.IsClusterInUse(lcn));
        Assert.Equal(content, disk.ReadAllBytes("a"));
    }

    [Fact]
    public void ADroppedShrinkLeavesTheBitmapInAgreementWithTheRecords()
    {
        using var v = new Volume();
        var content = Pattern(32, 16);
        var a = v.Fs.OpenFile("a", FileMode.Create, FileAccess.ReadWrite);
        a.Write(content);
        a.Flush();
        var used = v.Fs.UsedSpace;

        // The handle is abandoned with the shrink unpublished, and the mount is closed.
        a.SetLength(0);
        v.Fs.Dispose();

        AssertConsistent(v.Image);
        using var snapshot = v.Snapshot();
        Assert.Equal(used, snapshot.UsedSpace);
        Assert.Equal(content, snapshot.ReadAllBytes("a"));
    }
}
