using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.Compression;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class AllocationOwnershipTest
{
    private const int Cluster = 4096;
    private const int Length = 16 * Cluster;
    private static readonly byte[] Block = Enumerable.Repeat((byte)0x74, Cluster).ToArray();

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 137)]
    [InlineData(true, 4096)]
    public async Task UninitializedSparseAllocationSurvivesPayloadFailureAndRetry(bool asyncIo, int accepted)
    {
        using var v = new Volume();
        long used = v.Fs.UsedSpace;
        Assert.False(v.File.MftRecordIsDirty);
        v.Disk.BeforeWrite = (pos, bytes) =>
        {
            if (!v.IsBitmap(pos, bytes.Length) && bytes[0] == Block[0])
                v.Disk.FailAfter(bytes, accepted);
        };
        Assert.Same(v.Disk.Error, await Assert.ThrowsAsync<IOException>(() => v.Write(asyncIo, 0, Block)));
        v.Disk.BeforeWrite = null;
        Assert.True(v.File.MftRecordIsDirty);
        CheckSparse(v.Fs, used + Cluster, 1, 0, new byte[Length]);
        v.Handle.Flush();
        using (var published = v.Snapshot())
            CheckSparse(published, used + Cluster, 1, 0, new byte[Length]);

        await v.Write(asyncIo, 0, Block);
        v.Handle.Flush();
        using var retry = v.Snapshot();
        var expected = new byte[Length];
        Block.CopyTo(expected, 0);
        CheckSparse(retry, used + Cluster, 1, Cluster, expected);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    [InlineData(true, 1, true)]
    public async Task OpaqueReservationWriteRetiresMount(bool asyncIo, int acceptance, bool publicIo = false)
    {
        using var v = new Volume(publicIo: publicIo);
        long used = v.Fs.UsedSpace;
        v.Disk.BeforeWrite = (pos, bytes) =>
        {
            if (!v.IsBitmap(pos, bytes.Length)) return;
            var old = v.Image.GetBuffer().AsSpan((int)pos, bytes.Length);
            int first = 0;
            while (first < bytes.Length && bytes[first] == old[first]) ++first;
            Assert.InRange(first, 0, bytes.Length - 2);
            v.Disk.FailAfter(bytes, acceptance == 0 ? 0 : acceptance == 1 ? first + 1 : bytes.Length);
        };
        Assert.Same(v.Disk.Error, await Assert.ThrowsAsync<IOException>(() => v.Write(asyncIo, 0, new byte[Length])));
        v.AssertRetired(v.Disk.Error);
        using var snapshot = v.Snapshot();
        long delta = (snapshot.UsedSpace - used) / Cluster;
        if (acceptance == 1) Assert.InRange(delta, 1, 8);
        else Assert.Equal(acceptance == 0 ? 0 : 16, delta);
        Assert.Empty(Data(snapshot).GetClusters());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CancellationAfterBitmapWriteCompletesThenCompensates(int cancelAt)
    {
        using var v = new Volume(large: true);
        using var source = new CancellationTokenSource();
        long used = v.Fs.UsedSpace;
        var before = v.BitmapBytes();
        int submitted = 0;
        v.Disk.BeforeWrite = (pos, bytes) =>
        {
            if (v.IsBitmap(pos, bytes.Length) && ++submitted == cancelAt)
                source.Cancel(); // Returns normally after accepting all bytes.
        };
        var task = v.File.Context.ClusterBitmap.AllocateClustersAsync(9000, -1, false, 0, source.Token).AsTask();
        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(source.Token, cancelled.CancellationToken);
        Assert.Equal(cancelAt * 2, submitted);
        Assert.Equal(used, v.Fs.UsedSpace);
        Assert.Equal(before, v.BitmapBytes());
        using var snapshot = v.Snapshot();
        Assert.Equal(used, snapshot.UsedSpace);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task OutOfSpaceCompensatesOnlyConfirmedReservations(bool asyncIo, int failOnRelease)
    {
        using var v = new Volume();
        long used = v.Fs.UsedSpace;
        byte[] before = v.BitmapBytes();
        int released = 0, reserved = 0;
        v.Disk.BeforeWrite = (pos, bytes) =>
        {
            if (!v.IsBitmap(pos, bytes.Length)) return;
            var old = v.Image.GetBuffer().AsSpan((int)pos, bytes.Length);
            for (int i = 0; i < bytes.Length; ++i)
            {
                if (old[i] == bytes[i]) continue;
                if ((old[i] & ~bytes[i]) != 0)
                {
                    if (++released == failOnRelease) v.Disk.FailAfter(bytes, 0);
                }
                else ++reserved;
                break;
            }
        };
        async Task Allocate()
        {
            var map = v.File.Context.ClusterBitmap;
            if (asyncIo) await map.AllocateClustersAsync(v.Fs.TotalClusters + 1, -1, false, 0, default);
            else map.AllocateClusters(v.Fs.TotalClusters + 1, -1, false, 0);
        }

        if (failOnRelease == 0)
        {
            Assert.Contains("Out of disk space", (await Assert.ThrowsAsync<IOException>(Allocate)).Message);
            Assert.Equal(reserved, released);
            Assert.Equal(before, v.BitmapBytes());
            Assert.Equal(used, v.Fs.UsedSpace);
            using var snapshot = v.Snapshot();
            Assert.Equal(used, snapshot.UsedSpace);
        }
        else
        {
            var both = await Assert.ThrowsAsync<AggregateException>(Allocate);
            Assert.Contains("Out of disk space", both.InnerExceptions[0].Message);
            Assert.Same(v.Disk.Error, both.InnerExceptions[1]);
            var retained = Assert.IsType<AggregateException>(v.RejectionCause());
            Assert.Equal(both.InnerExceptions, retained.InnerExceptions);
            v.AssertRetired(retained);
            Assert.Equal(failOnRelease, released);
            using var snapshot = v.Snapshot();
            Assert.True(snapshot.UsedSpace > used);
        }
        Assert.True(reserved > 2);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 3)]
    [InlineData(true, 1, true)]
    public async Task AcceptedMappedReleaseRetiresMount(bool asyncIo, int failOnRelease, bool publicIo = false)
    {
        using var v = new Volume(publicIo: publicIo);
        // A cluster of another file after each write keeps the three runs apart, so each has its own bitmap edit.
        using var spacer = v.Fs.OpenFile("spacer", FileMode.Create);
        foreach (var i in new[] { 0, 2, 4 })
        {
            await v.Write(asyncIo, i * Cluster, Block);
            spacer.Write(Block, 0, Block.Length);
        }

        spacer.Flush();
        await v.Handle.FlushAsync();
        var mapped = v.Attr.GetClusters().SelectMany(r => Enumerable.Range((int)r.Offset, (int)r.Count)).ToArray();
        Assert.Equal(3, mapped.Length);
        Assert.Equal(3, v.Attr.GetClusters().Count());
        var used = v.Fs.UsedSpace;
        int releases = 0;
        v.Disk.BeforeWrite = (pos, bytes) =>
        {
            if (v.IsBitmap(pos, bytes.Length) && ++releases == failOnRelease)
                v.Disk.FailAfter(bytes, bytes.Length);
        };
        async Task Release()
        {
            if (publicIo)
            {
                v.Handle.Position = 0;
                await v.Handle.ClearAsync(5 * Cluster, default);
            }
            else if (asyncIo) await v.Attr.RawBuffer.ClearAsync(0, 5 * Cluster, default);
            else v.Attr.RawBuffer.Clear(0, 5 * Cluster);
        }
        // Detaching submits nothing. The clusters stay allocated while the record on disk still maps them.
        await Release();
        Assert.Equal(0, releases);
        Assert.Equal(used, v.Fs.UsedSpace);
        using (var detached = v.Snapshot())
        {
            Assert.Equal(used, detached.UsedSpace);
            Assert.Equal(3, Data(detached).GetClusters().Sum(r => r.Count));
        }

        // Publication writes the record, then clears the bits one edit at a time.
        Assert.Same(v.Disk.Error, Assert.Throws<IOException>(v.Handle.Flush));
        v.AssertRetired(v.Disk.Error);
        using var snapshot = v.Snapshot();
        Assert.Equal(used - (failOnRelease * Cluster), snapshot.UsedSpace);
        // Held ranges are freed from the highest cluster down.
        var ordered = mapped.OrderBy(lcn => lcn).ToArray();
        for (var i = 0; i < ordered.Length; ++i)
        {
            Assert.Equal(i < ordered.Length - failOnRelease, snapshot.IsClusterInUse(ordered[i]));
        }

        // The published record maps none of them, so the unfinished release leaks clusters and frees nothing in use.
        Assert.Equal(0, Data(snapshot).GetClusters().Sum(r => r.Count));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SparseClearCancellationPreservesEachCompletedDetach(bool cancelBefore)
    {
        using var v = new Volume();
        await v.Write(true, 0, Block);
        await v.Write(true, 2 * Cluster, Block);
        v.Handle.Flush();
        var used = v.Fs.UsedSpace;
        using var source = new CancellationTokenSource();
        if (cancelBefore) source.Cancel();
        int edits = 0;
        v.Disk.BeforeWrite = (pos, bytes) =>
        {
            if (v.IsBitmap(pos, bytes.Length))
            {
                ++edits;
            }
        };
        // Detaching submits nothing, so cancellation can only arrive before the first run. The bits are
        // cleared at publication, which is not cancellable.
        if (cancelBefore)
        {
            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => v.Attr.RawBuffer.ClearAsync(0, 3 * Cluster, source.Token).AsTask());
            Assert.Equal(source.Token, cancelled.CancellationToken);
        }
        else
        {
            await v.Attr.RawBuffer.ClearAsync(0, 3 * Cluster, source.Token);
        }

        Assert.Equal(0, edits);
        Assert.Equal(used, v.Fs.UsedSpace);
        v.Handle.Flush();
        Assert.Equal(cancelBefore, edits == 0);
        var released = cancelBefore ? 0 : 2;
        using var snapshot = v.Snapshot();
        var expected = new byte[Length];
        if (cancelBefore)
        {
            Block.CopyTo(expected, 0);
            Block.CopyTo(expected, 2 * Cluster);
        }

        CheckSparse(snapshot, used - (released * Cluster), 2 - released, 3 * Cluster, expected);
    }

    [Theory]
    [InlineData(false, 0, 0)]
    [InlineData(false, 113, 137)]
    [InlineData(true, 0, 4096)]
    [InlineData(true, 113, 137)]
    [InlineData(true, 17, 137, true)]
    public async Task PrivateHoleFailurePreservesZerosAndCanRetry(bool asyncIo, int offset, int accepted, bool publicIo = false)
    {
        using var v = new Volume(publicIo: publicIo);
        await v.Write(asyncIo, Length - Cluster, Block);
        await v.Handle.FlushAsync();
        long used = v.Fs.UsedSpace;
        var bitmap = v.BitmapBytes();
        var expected = new byte[Length];
        Block.CopyTo(expected, Length - Cluster);
        for (int i = 0; i < v.Fs.TotalClusters; ++i)
            if (!v.Fs.IsClusterInUse(i)) v.Image.GetBuffer().AsSpan(i * Cluster, Cluster).Fill(0xa5);
        var payload = offset == 0 ? Block : Block.Take(73).ToArray();
        long address = -1;
        v.Disk.BeforeWrite = (pos, bytes) =>
        {
            if (!v.IsBitmap(pos, bytes.Length) && bytes.Length == Cluster && bytes[offset] == Block[0])
            {
                address = pos;
                v.Disk.FailAfter(bytes, accepted);
            }
        };
        Assert.Same(v.Disk.Error, await Assert.ThrowsAsync<IOException>(() => v.Write(asyncIo, offset, payload)));
        v.Disk.BeforeWrite = null;
        Assert.True(address >= 0);
        Assert.Equal(bitmap, v.BitmapBytes());
        CheckSparse(v.Fs, used, 1, Length, expected);
        await v.Handle.FlushAsync();
        using (var snapshot = v.Snapshot())
        {
            Assert.False(snapshot.IsClusterInUse(address / Cluster));
            Assert.Equal(-1, Data(snapshot).OffsetToAbsolutePos(0));
            CheckSparse(snapshot, used, 1, Length, expected);
        }
        await v.Write(asyncIo, offset, payload);
        await v.Handle.FlushAsync();
        payload.CopyTo(expected, offset);
        using var retry = v.Snapshot();
        CheckSparse(retry, used + Cluster, 2, Length, expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(true, true)]
    public async Task EncodedOverwriteWithUncertainPayloadRetiresMount(bool asyncIo, bool publicIo = false)
    {
        using var v = new Volume(compressed: true, publicIo: publicIo);
        await v.Write(asyncIo, 0, Enumerable.Repeat((byte)0x41, Length).ToArray());
        await v.Handle.FlushAsync();
        var address = v.Attr.OffsetToAbsolutePos(0);
        var used = v.Fs.UsedSpace;
        v.Disk.BeforeWrite = (pos, bytes) =>
        {
            if (pos == address) v.Disk.FailAfter(bytes, 17);
        };
        var replacement = Enumerable.Repeat((byte)0x73, Length).ToArray();
        Assert.Same(v.Disk.Error, await Assert.ThrowsAsync<IOException>(() => v.Write(asyncIo, 0, replacement)));
        v.AssertRetired(v.Disk.Error);
        using var snapshot = v.Snapshot();
        Assert.Equal(used, snapshot.UsedSpace);
        Assert.True(snapshot.IsClusterInUse(address / Cluster));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EarlierPayloadAndAllocationRemainAccountedWhenLaterWriteFails(bool asyncIo, bool ambiguousBitmap)
    {
        using var v = new Volume();
        long used = v.Fs.UsedSpace;
        int edits = 0, payloads = 0;
        v.Disk.BeforeWrite = (pos, bytes) =>
        {
            if (v.IsBitmap(pos, bytes.Length))
            {
                if (++edits == 2 && ambiguousBitmap) v.Disk.FailAfter(bytes, 0);
            }
            else if (bytes.Length >= Cluster && ++payloads == 2)
                v.Disk.FailAfter(bytes, 137);
        };
        // One aligned payload then one short read-modify-write.
        var two = Enumerable.Repeat(Block[0], Cluster + 137).ToArray();
        Assert.Same(v.Disk.Error, await Assert.ThrowsAsync<IOException>(() => v.Write(asyncIo, 0, two)));
        v.Disk.BeforeWrite = null;
        Assert.Equal(2, edits);
        if (ambiguousBitmap)
        {
            v.AssertRetired(v.Disk.Error);
            using var snapshot = v.Snapshot();
            Assert.Equal(used + Cluster, snapshot.UsedSpace);
            Assert.Equal(1, payloads);
            return;
        }

        Assert.Equal(2, payloads);
        Assert.True(v.File.MftRecordIsDirty);
        v.Handle.Flush();
        using (var snapshot = v.Snapshot())
        {
            var first = new byte[Length];
            Block.CopyTo(first, 0);
            CheckSparse(snapshot, used + 2 * Cluster, 2, Cluster, first);
        }
        await v.Write(asyncIo, 0, two);
        v.Handle.Flush();
        using var retry = v.Snapshot();
        var expected = new byte[Length];
        two.CopyTo(expected, 0);
        CheckSparse(retry, used + 2 * Cluster, 2, two.Length, expected);
    }

    [Fact]
    public async Task OrdinaryTruncationPublishesRetainedPrefixBeforeFreeingClusters()
    {
        using var v = new Volume();
        using var file = v.Fs.OpenFile("ordinary", FileMode.Create);
        file.SetLength(10 * Cluster);
        using var guard = v.Fs.OpenFile("guard", FileMode.Create);
        guard.SetLength(5 * Cluster);
        file.SetLength(512 * Cluster);
        var original = UnitPayload(16, 29);
        for (int i = 0; i < 32; ++i) file.Write(original, 0, original.Length);
        file.Flush();
        var data = v.Fs.GetFile(v.Fs.GetDirectoryEntry("ordinary")!.Value.Reference).GetAttribute(AttributeType.Data, null);
        Assert.True(data.GetClusters().Count() >= 2);
        var used = v.Fs.UsedSpace;
        int submitted = 0, records = 0, recordsBeforeFirstEdit = 0;
        v.Disk.BeforeWrite = (pos, bytes) =>
        {
            if (!v.IsBitmap(pos, bytes.Length))
            {
                ++records;
            }
            else if (++submitted == 1)
            {
                recordsBeforeFirstEdit = records;
            }
        };
        // Truncation submits no bitmap edit, so it has no point at which it can stop half way.
        await ((NonResidentAttributeBuffer)data.RawBuffer).SetCapacityAsync(Cluster, default);
        long retained = data.PrimaryRecord.DataLength;
        Assert.Equal(Cluster, retained);
        Assert.Equal(retained, data.PrimaryRecord.AllocatedLength);
        Assert.Equal(0, submitted);
        Assert.Equal(used, v.Fs.UsedSpace);
        using (var before = v.Snapshot())
        {
            Assert.Equal(512L * Cluster, before.GetFileLength("ordinary"));
            Assert.Equal(used, before.UsedSpace);
        }

        file.Flush();
        // The file record reached the device before the first cluster was freed.
        Assert.True(submitted > 0);
        Assert.True(recordsBeforeFirstEdit > 0);
        using var copy = v.Snapshot();
        Assert.Equal(retained, copy.GetFileLength("ordinary"));
        Assert.Equal(retained / Cluster, copy.GetAllocatedClustersCount("ordinary"));
        Assert.Equal(v.Fs.UsedSpace, copy.UsedSpace);
        Assert.Equal(used - (511L * Cluster), copy.UsedSpace);
        var expected = new byte[512 * Cluster];
        for (int pos = 0; pos < retained; pos++)
            expected[pos] = original[pos % original.Length];
        Assert.Equal(retained, data.PrimaryRecord.InitializedDataLength);
        Assert.Equal(expected.Take((int)retained), copy.ReadAllBytes("ordinary"));
        v.Disk.BeforeWrite = null;
        file.SetLength(expected.Length);
        file.Flush();
        using var regrown = v.Snapshot();
        Assert.Equal(expected, regrown.ReadAllBytes("ordinary"));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 137)]
    [InlineData(true, 4096)]
    public async Task PrivateResidentCopyFailurePreservesIdentityAndContents(bool asyncIo, int accepted)
    {
        using var v = new Volume();
        const string path = "sample:resident";
        using var file = v.Fs.OpenFile(path, FileMode.Create);
        var original = Enumerable.Repeat((byte)0x31, 17).ToArray();
        file.Write(original, 0, original.Length);
        file.Flush();
        var attr = v.File.GetAttribute(AttributeType.Data, "resident");
        var reference = attr.Reference;
        var logical = attr.GetDataBuffer();
        var alias = attr.RawBuffer;
        var used = v.Fs.UsedSpace;
        var bitmap = v.BitmapBytes();
        v.Disk.BeforeWrite = (pos, bytes) =>
        {
            if (!v.IsBitmap(pos, bytes.Length) && bytes.Length >= Cluster && bytes[0] == original[0])
                v.Disk.FailAfter(bytes, accepted);
        };
        async Task Convert()
        {
            file.Position = Length;
            if (asyncIo) await file.WriteAsync(Block, 0, Block.Length, default);
            else file.Write(Block, 0, Block.Length);
        }
        Assert.Same(v.Disk.Error, await Assert.ThrowsAsync<IOException>(Convert));
        v.Disk.BeforeWrite = null;
        Assert.False(attr.IsNonResident);
        Assert.Equal(used, v.Fs.UsedSpace);
        Assert.Equal(bitmap, v.BitmapBytes());
        Assert.Equal(original, alias.ReadExactly(0, original.Length));
        Assert.Equal(original, logical.ReadExactly(0, original.Length));
        file.Flush();
        using (var copy = v.Snapshot()) Assert.Equal(original, copy.ReadAllBytes(path));
        await Convert();
        Assert.True(attr.IsNonResident);
        Assert.False(alias.CanWrite);
        Assert.Throws<IOException>(() => alias.Write(0, Block));
        Assert.Equal(reference, attr.Reference);
        var expected = new byte[Length + Cluster];
        original.CopyTo(expected, 0);
        Block.CopyTo(expected, Length);
        Assert.Equal(expected, logical.ReadExactly(0, expected.Length));
        file.Flush();
        using (var copy = v.Snapshot()) Assert.Equal(expected, copy.ReadAllBytes(path));

        alias = attr.RawBuffer;
        file.SetLength(original.Length);
        Assert.False(attr.IsNonResident);
        Assert.Equal(reference, attr.Reference);
        Assert.False(alias.CanRead);
        Assert.Throws<IOException>(() => alias.ReadExactly(0, 1));
        Assert.Equal(original, logical.ReadExactly(0, original.Length));
        file.Flush();
        using var demoted = v.Snapshot();
        Assert.Equal(original, demoted.ReadAllBytes(path));
        Assert.Equal(used, demoted.UsedSpace);
    }

    [Fact]
    public void AmbiguousRetirementAfterResidentInstallationContainsMount()
    {
        using var v = new Volume();
        v.Handle.Write(Block, 0, Block.Length);
        v.Handle.Flush();
        v.Disk.BeforeWrite = (pos, bytes) =>
        {
            if (v.IsBitmap(pos, bytes.Length)) v.Disk.FailAfter(bytes, bytes.Length);
        };
        // The retired cluster stays allocated until the resident record is on disk. Its release then fails.
        v.Handle.SetLength(17);
        Assert.Same(v.Disk.Error, Assert.Throws<IOException>(v.Handle.Flush));
        v.AssertRetired(v.Disk.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequiredBitmapFlushFailureRetainsOriginalCause(bool asyncIo)
    {
        using var image = new MemoryStream(new byte[64]);
        using var disk = new Device(image);
        var state = new NtfsMountState();
        using var bitmap = new Bitmap(disk, 512, state);
        disk.RejectFlush = true;
        async Task Edit()
        {
            if (asyncIo) await bitmap.MarkPresentRangeAsync(8, 8, default);
            else bitmap.MarkPresentRange(8, 8);
        }
        Assert.Same(disk.Error, await Assert.ThrowsAsync<IOException>(Edit));
        Assert.Equal(255, image.ToArray()[1]);
        Assert.Same(disk.Error, Assert.Throws<IOException>(state.ThrowIfFaulted).InnerException!.InnerException);
        disk.RejectFlush = false;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SingleHoleAcceptsMultiplePhysicalRangesAndReleasesThem(bool asyncIo)
    {
        using var v = new Volume();
        using var filler = FragmentFreeSpace(v);
        long used = v.Fs.UsedSpace;
        var payload = Enumerable.Repeat(Block[0], Length).ToArray();
        await v.Write(asyncIo, 0, payload);
        v.Handle.Flush();
        using (var snapshot = v.Snapshot())
        {
            Assert.True(Data(snapshot).GetClusters().Count() > 1);
            CheckSparse(snapshot, used + Length, 16, Length, payload);
        }
        if (asyncIo) await v.Attr.RawBuffer.ClearAsync(0, Length, default);
        else v.Attr.RawBuffer.Clear(0, Length);
        v.Handle.Flush();
        using var cleared = v.Snapshot();
        CheckSparse(cleared, used, 0, Length, new byte[Length]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledFileReservationRetainsTokenAndCleanupFailure(bool failCleanup)
    {
        using var v = new Volume();
        using var source = new CancellationTokenSource();
        long used = v.Fs.UsedSpace;
        int edits = 0;
        v.Disk.BeforeWrite = (pos, bytes) =>
        {
            if (!v.IsBitmap(pos, bytes.Length)) return;
            if (++edits == 1) source.Cancel();
            else if (failCleanup) v.Disk.FailAfter(bytes, 0);
        };
        var task = v.Attr.RawBuffer.WriteAsync(0, Block, source.Token).AsTask();
        if (failCleanup)
        {
            var combined = await Assert.ThrowsAsync<AggregateException>(() => task);
            var cancelled = Assert.IsAssignableFrom<OperationCanceledException>(combined.InnerExceptions[0]);
            Assert.Equal(source.Token, cancelled.CancellationToken);
            Assert.Same(v.Disk.Error, combined.InnerExceptions[1]);
            var retained = Assert.IsType<AggregateException>(v.RejectionCause());
            Assert.Equal(combined.InnerExceptions, retained.InnerExceptions);
            v.AssertRetired(retained);
        }
        else
        {
            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.Equal(source.Token, cancelled.CancellationToken);
            CheckSparse(v.Fs, used, 0, 0, new byte[Length]);
        }
        Assert.Equal(2, edits);
        using var copy = v.Snapshot();
        CheckSparse(copy, used + (failCleanup ? Cluster : 0), 0, 0, new byte[Length]);
    }

    [Fact]
    public void VolumeBitmapCannotReserveThroughItsOwnUninitializedTail()
    {
        using var v = new Volume();
        var bitmap = v.Fs.GetFile(MasterFileTable.BitmapIndex).GetAttribute(AttributeType.Data, null);
        long initialized = bitmap.PrimaryRecord.InitializedDataLength;
        var before = v.BitmapBytes();
        long used = v.Fs.UsedSpace;
        int calls = v.Disk.Mutations;
        bitmap.PrimaryRecord.InitializedDataLength = 0;
        try
        {
            var failure = Assert.Throws<IOException>(() => v.Attr.RawBuffer.Write(0, Block, 0, Block.Length));
            Assert.Contains("materializing", failure.Message);
            Assert.Equal(calls, v.Disk.Mutations);
        }
        finally
        {
            bitmap.PrimaryRecord.InitializedDataLength = initialized;
        }
        Assert.Equal(before, v.BitmapBytes());
        CheckSparse(v.Fs, used, 0, 0, new byte[Length]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PartialOverwriteOfOrdinaryInitializedDataKeepsOwnership(bool asyncIo)
    {
        using var v = new Volume();
        using var file = v.Fs.OpenFile("ordinary", FileMode.Create);
        file.Write(Block, 0, Cluster);
        file.Flush();
        var data = v.Fs.GetFile(v.Fs.GetDirectoryEntry("ordinary")!.Value.Reference).GetAttribute(AttributeType.Data, null);
        long address = data.OffsetToAbsolutePos(0), used = v.Fs.UsedSpace;
        v.Disk.BeforeWrite = (pos, bytes) =>
        {
            if (pos == address) v.Disk.FailAfter(bytes, 137);
        };
        var replacement = new byte[Cluster];
        async Task Overwrite()
        {
            if (asyncIo) await data.RawBuffer.WriteAsync(0, replacement, default);
            else data.RawBuffer.Write(0, replacement, 0, Cluster);
        }
        Assert.Same(v.Disk.Error, await Assert.ThrowsAsync<IOException>(Overwrite));
        v.Disk.BeforeWrite = null;
        Assert.Equal(used, v.Fs.UsedSpace);
        file.Flush();
        using var snapshot = v.Snapshot();
        Assert.Equal(used, snapshot.UsedSpace);
        Assert.True(snapshot.IsClusterInUse(address / Cluster));
        var expected = (byte[])Block.Clone();
        Array.Clear(expected, 0, 137);
        Assert.Equal(expected, snapshot.ReadAllBytes("ordinary"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PrivateFragmentedHolePreservesOldMapping(bool asyncIo, bool cancel)
    {
        using var v = new Volume();
        using var filler = FragmentFreeSpace(v);
        v.Attr.RawBuffer.Clear(0, Length);
        v.Handle.Flush();
        var bitmap = v.BitmapBytes();
        long used = v.Fs.UsedSpace;
        var payload = Enumerable.Range(0, Length).Select(i => (byte)(0x40 + i / Cluster)).ToArray();
        using var source = new CancellationTokenSource();
        int submitted = 0;
        v.Disk.BeforeWrite = (pos, bytes) =>
        {
            if (v.IsBitmap(pos, bytes.Length) || ++submitted != 2) return;
            if (cancel) source.Cancel();
            else v.Disk.FailAfter(bytes, 137);
        };
        if (cancel)
        {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => v.Attr.RawBuffer.WriteAsync(0, payload, source.Token).AsTask());
            Assert.Equal(source.Token, error.CancellationToken);
        }
        else
            Assert.Same(v.Disk.Error, await Assert.ThrowsAsync<IOException>(() => v.Write(asyncIo, 0, payload)));
        Assert.Equal(2, submitted);
        v.Disk.BeforeWrite = null;
        Assert.Equal(bitmap, v.BitmapBytes());
        CheckSparse(v.Fs, used, 0, Length, new byte[Length]);
        v.Handle.Flush();
        using (var original = v.Snapshot()) CheckSparse(original, used, 0, Length, new byte[Length]);
        await v.Write(asyncIo, 0, payload);
        v.Handle.Flush();
        using var copy = v.Snapshot();
        Assert.True(Data(copy).GetClusters().Count() > 1);
        CheckSparse(copy, used + Length, 16, Length, payload);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    public async Task NamedStreamGapPublishesOnlyCompletedZeroGroups(bool asyncIo, bool cancel, bool publicIo = false)
    {
        using var v = new Volume(publicIo: publicIo);
        const string path = "sample:metadata";
        using var handle = v.Fs.OpenFile(path, FileMode.Create);
        handle.SetLength(50 * Cluster);
        var attr = v.File.GetAttribute(AttributeType.Data, "metadata");
        var raw = attr.RawBuffer;
        var marker = Enumerable.Repeat((byte)0xab, Cluster).ToArray();
        foreach (var run in attr.GetClusters())
            for (long i = 0; i < run.Count; ++i)
                marker.CopyTo(v.Image.GetBuffer(), checked((int)((run.Offset + i) * Cluster)));
        var original = new byte[] { 49, 50, 51 };
        raw.Write(0, original);
        await handle.FlushAsync();
        using var source = new CancellationTokenSource();
        int groups = 0;
        v.Disk.BeforeWrite = (_, bytes) =>
        {
            if (bytes.Length != 16 * Cluster) return;
            ++groups;
            if (groups == 1 && cancel) source.Cancel();
            if (groups == 2 && !cancel) v.Disk.FailAfter(bytes, 137);
        };
        async Task Extend()
        {
            if (publicIo)
            {
                handle.Position = 49 * Cluster + 11;
                await handle.WriteAsync(original.AsMemory(), source.Token);
            }
            else if (asyncIo) await raw.WriteAsync(49 * Cluster + 11, original, source.Token);
            else raw.Write(49 * Cluster + 11, original);
        }
        if (cancel)
            Assert.Equal(source.Token, (await Assert.ThrowsAnyAsync<OperationCanceledException>(Extend)).CancellationToken);
        else Assert.Same(v.Disk.Error, await Assert.ThrowsAsync<IOException>(Extend));
        if (publicIo) Assert.Equal(49 * Cluster + 11, handle.Position);
        v.Disk.BeforeWrite = null;
        Assert.Equal(17 * Cluster, attr.PrimaryRecord.InitializedDataLength);
        var expected = new byte[50 * Cluster];
        original.CopyTo(expected, 0);
        await handle.FlushAsync();
        using (var copy = v.Snapshot()) Assert.Equal(expected, copy.ReadAllBytes(path));
        raw.Write(49 * Cluster + 11, original);
        original.CopyTo(expected, 49 * Cluster + 11);
        await handle.FlushAsync();
        using var retry = v.Snapshot();
        Assert.Equal(expected, retry.ReadAllBytes(path));
    }

    [Fact]
    public async Task ResidentPrefixCancellationBeforeSwapKeepsOldRecord()
    {
        using var v = new Volume();
        using var handle = v.Fs.OpenFile("sample:prefix", FileMode.Create);
        handle.Write(Block, 0, 29);
        handle.Flush();
        var bitmap = v.BitmapBytes();
        var attr = v.File.GetAttribute(AttributeType.Data, "prefix");
        using var cancel = new CancellationTokenSource();
        v.Disk.BeforeWrite = (pos, bytes) =>
        {
            if (!v.IsBitmap(pos, bytes.Length) && bytes.Length == Cluster) cancel.Cancel();
        };
        handle.Position = Length;
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => handle.WriteAsync(Block, 0, Block.Length, cancel.Token));
        Assert.Equal(cancel.Token, error.CancellationToken);
        v.Disk.BeforeWrite = null;
        Assert.False(attr.IsNonResident);
        Assert.Equal(bitmap, v.BitmapBytes());
        handle.Flush();
        using var copy = v.Snapshot();
        Assert.Equal(Block.Take(29), copy.ReadAllBytes("sample:prefix"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(true, true)]
    public async Task PrivatePayloadAndCompensationErrorsAreBothRetained(bool asyncIo, bool publicIo = false)
    {
        using var v = new Volume(publicIo: publicIo);
        v.Attr.RawBuffer.Clear(0, Length);
        await v.Handle.FlushAsync();
        var payloadError = new IOException("private payload");
        bool submitted = false;
        v.Disk.BeforeWrite = (pos, bytes) =>
        {
            if (!v.IsBitmap(pos, bytes.Length))
            {
                submitted = true;
                throw payloadError;
            }
            if (submitted) v.Disk.FailAfter(bytes, 0);
        };
        var error = await Assert.ThrowsAsync<AggregateException>(() => v.Write(asyncIo, 0, Block));
        Assert.Contains(payloadError, error.Flatten().InnerExceptions);
        Assert.Contains(v.Disk.Error, error.Flatten().InnerExceptions);
        var rejected = Assert.IsType<AggregateException>(v.RejectionCause());
        Assert.Contains(payloadError, rejected.Flatten().InnerExceptions);
        Assert.Contains(v.Disk.Error, rejected.Flatten().InnerExceptions);
        v.AssertRetired(rejected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CompressionCancellationCompletesOneDestructiveUnitBeforeStopping(bool publicIo = false) =>
        CheckCompressionCancellation(publicIo, combined: false);

    [Fact]
    public Task CombinedFlagsRetainCompletedUnitOnCancellation() => CheckCompressionCancellation(true, true);

    private static async Task CheckCompressionCancellation(bool publicIo, bool combined)
    {
        using var v = new Volume(compressed: true, publicIo: publicIo);
        if (combined) v.EnableCombinedFlags();
        v.Handle.SetLength(2 * Length);
        var raw = UnitPayload(16, 77);
        var before = raw.Concat(raw).ToArray();
        await v.Write(true, 0, before);
        var encoded = UnitPayload(2, 11);
        using var cancel = new CancellationTokenSource();
        int payloads = 0;
        v.Disk.BeforeWrite = (pos, bytes) =>
        {
            if (!v.IsBitmap(pos, bytes.Length) && ++payloads == 1) cancel.Cancel();
        };
        v.Handle.Position = 0;
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => publicIo ? v.Handle.WriteAsync(encoded.Concat(encoded).ToArray().AsMemory(), cancel.Token).AsTask()
                  : v.Attr.RawBuffer.WriteAsync(0, encoded.Concat(encoded).ToArray(), cancel.Token).AsTask());
        Assert.Equal(cancel.Token, error.CancellationToken);
        if (publicIo) Assert.Equal(0, v.Handle.Position);
        Assert.Equal(1, payloads);
        v.Disk.BeforeWrite = null;
        await v.Handle.FlushAsync();
        using var copy = v.Snapshot();
        Assert.Equal(encoded.Concat(raw), copy.ReadAllBytes("sample"));
        Assert.Equal(19, copy.GetAllocatedClustersCount("sample"));
    }

    private static byte[] UnitPayload(int noiseClusters, int seed)
    {
        var result = new byte[Length];
        if (noiseClusters == 0) return result;
        var random = new byte[noiseClusters * Cluster];
        new Random(seed).NextBytes(random);
        random.CopyTo(result, 0);
        return result;
    }

    private static int CheckUnit(NtfsFileSystem fs, byte[] logical)
    {
        var attr = Data(fs);
        var runs = ((NonResidentAttributeRecord)attr.PrimaryRecord).DataRuns;
        int stored = (int)runs.TakeWhile(r => !r.IsSparse).Sum(r => r.RunLength);
        Assert.Equal(16, runs.Sum(r => r.RunLength));
        Assert.Equal(stored, attr.GetClusters().Sum(r => r.Count));
        Assert.Equal(stored * Cluster, attr.CompressedDataSize);
        Assert.Equal(logical, attr.GetDataBuffer().ReadExactly(0, Length));
        foreach (var run in attr.GetClusters())
            for (long i = 0; i < run.Count; ++i) Assert.True(fs.IsClusterInUse(run.Offset + i));
        return stored;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(true, true)]
    public async Task CompressionTransitionsReuseStorageAtFullCapacity(bool asyncIo, bool publicIo = false)
    {
        foreach (int original in new[] { 0, 2, 6, 16 })
        foreach (int target in new[] { 0, 2, 6, 16 })
        {
            using var v = new Volume(compressed: true, publicIo: publicIo);
            var before = UnitPayload(original, 41);
            var after = UnitPayload(target, 97);
            await v.Write(asyncIo, 0, before);
            int oldCount = CheckUnit(v.Fs, before);
            Assert.Equal(original == 0 ? 0 : original == 16 ? 16 : original + 1, oldCount);
            using var filler = v.Fs.OpenFile("filler", FileMode.Create);
            filler.SetLength(v.Fs.AvailableSpace);
            filler.Flush();
            Assert.Equal(0, v.Fs.AvailableSpace);
            int targetCount = target == 0 ? 0 : target == 16 ? 16 : target + 1;
            if (targetCount > oldCount)
            {
                await Assert.ThrowsAsync<IOException>(() => v.Write(asyncIo, 0, after));
                Assert.Equal(oldCount, CheckUnit(v.Fs, before));
                Assert.Equal(0, v.Fs.AvailableSpace);
                await v.Handle.FlushAsync();
                using (var unchanged = v.Snapshot()) Assert.Equal(oldCount, CheckUnit(unchanged, before));
                // Another file can take the space once the filler's record no longer maps it on disk.
                filler.SetLength(filler.Length - ((targetCount - oldCount) * Cluster));
                filler.Flush();
            }
            await v.Write(asyncIo, 0, after);
            Assert.Equal(targetCount, CheckUnit(v.Fs, after));
            // The surplus of a smaller encoding stays allocated until publication.
            Assert.Equal(0, v.Fs.AvailableSpace);
            await v.Handle.FlushAsync();
            Assert.Equal(Math.Max(0, oldCount - targetCount) * Cluster, v.Fs.AvailableSpace);
            using var copy = v.Snapshot();
            Assert.Equal(targetCount, CheckUnit(copy, after));
        }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    public Task FailedPrivateCompressionGrowthPreservesWarmUnit(bool asyncIo, int original) =>
        CheckFailedCompressionGrowth(asyncIo, original, combined: false);

    [Fact]
    public Task CombinedFlagsCompensatePrivateGrowthAndRetry() => CheckFailedCompressionGrowth(true, 2, true);

    private static async Task CheckFailedCompressionGrowth(bool asyncIo, int original, bool combined)
    {
        using var v = new Volume(compressed: true, publicIo: combined);
        if (combined) v.EnableCombinedFlags();
        var before = UnitPayload(original, 23);
        await v.Write(asyncIo, 0, before);
        int owned = CheckUnit(v.Fs, before);
        v.Handle.Flush();
        var bitmap = v.BitmapBytes();
        var part = UnitPayload(7, 37).Take(7 * Cluster).ToArray();
        v.Disk.BeforeWrite = (pos, bytes) =>
        {
            if (!v.IsBitmap(pos, bytes.Length)) v.Disk.FailAfter(bytes, 137);
        };
        Assert.Same(v.Disk.Error, await Assert.ThrowsAsync<IOException>(() => v.Write(asyncIo, Cluster, part)));
        v.Disk.BeforeWrite = null;
        Assert.Equal(bitmap, v.BitmapBytes());
        Assert.Equal(owned, CheckUnit(v.Fs, before));
        v.Handle.Flush();
        using (var copy = v.Snapshot()) Assert.Equal(owned, CheckUnit(copy, before));
        await v.Write(asyncIo, Cluster, part);
        part.CopyTo(before, Cluster);
        v.Handle.Flush();
        using var retry = v.Snapshot();
        Assert.True(CheckUnit(retry, before) > owned);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullyRawCompressedUnitRetainsOrdinaryPartialWriteSemantics(bool asyncIo)
    {
        using var v = new Volume(compressed: true);
        var before = UnitPayload(16, 11);
        var after = UnitPayload(16, 91);
        await v.Write(asyncIo, 0, before);
        Assert.Equal(16, CheckUnit(v.Fs, before));
        v.Disk.BeforeWrite = (_, bytes) => v.Disk.FailAfter(bytes, 137);
        Assert.Same(v.Disk.Error, await Assert.ThrowsAsync<IOException>(() => v.Write(asyncIo, 0, after)));
        v.Disk.BeforeWrite = null;
        Array.Copy(after, before, 137);
        Assert.Equal(16, CheckUnit(v.Fs, before));
        v.Handle.Flush();
        using var copy = v.Snapshot();
        Assert.Equal(16, CheckUnit(copy, before));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FragmentedTailRecordsConfirmedPhysicalRunProgress(bool asyncIo)
    {
        using var v = new Volume();
        using var filler = FragmentFreeSpace(v);
        var data = UnitPayload(16, 17);
        int submitted = 0, completed = 0;
        v.Disk.BeforeWrite = (pos, bytes) =>
        {
            if (v.IsBitmap(pos, bytes.Length)) return;
            if (++submitted == 2) v.Disk.FailAfter(bytes, 41);
            completed = bytes.Length;
        };
        Assert.Same(v.Disk.Error, await Assert.ThrowsAsync<IOException>(() => v.Write(asyncIo, 0, data)));
        v.Disk.BeforeWrite = null;
        Assert.InRange(completed, Cluster, Length - Cluster);
        Assert.Equal(completed, v.Attr.PrimaryRecord.InitializedDataLength);
        Assert.Equal(Length, v.Attr.CompressedDataSize);
        var expected = new byte[Length];
        Array.Copy(data, expected, completed);
        v.Handle.Flush();
        using (var copy = v.Snapshot()) CheckSparse(copy, v.Fs.UsedSpace, 16, completed, expected);
        await v.Write(asyncIo, completed, data.Skip(completed).ToArray());
        v.Handle.Flush();
        using var retry = v.Snapshot();
        CheckSparse(retry, v.Fs.UsedSpace, 16, Length, data);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CompressionPreparationFailureKeepsOriginalUnit(bool asyncIo, bool warm)
    {
        using var v = new Volume(compressed: true);
        var original = UnitPayload(2, 33);
        await v.Write(asyncIo, 0, original);
        v.Handle.Flush();
        if (warm) Assert.Equal(3, CheckUnit(v.Fs, original));
        var codec = v.Fs.NtfsOptions.Compressor;
        v.Fs.NtfsOptions.Compressor = new FailingCodec();
        var bitmap = v.BitmapBytes();
        int calls = v.Disk.Mutations;
        await Assert.ThrowsAsync<IOException>(() => v.Write(asyncIo, Cluster, Block));
        v.Fs.NtfsOptions.Compressor = codec;
        Assert.Equal(calls, v.Disk.Mutations);
        Assert.Equal(bitmap, v.BitmapBytes());
        Assert.Equal(3, CheckUnit(v.Fs, original));
        await v.Write(asyncIo, Cluster, Block);
        Block.CopyTo(original, Cluster);
        v.Handle.Flush();
        using var copy = v.Snapshot();
        Assert.Equal(original, copy.ReadAllBytes("sample"));
    }

    private sealed class FailingCodec : IBlockCompressor
    {
        public int BlockSize { get; set; }
        public bool TryDecompress(ReadOnlySpan<byte> source, Span<byte> destination, out int size)
        {
            destination[0] = 9;
            size = 0;
            return false;
        }
        public CompressionResult TryCompress(ReadOnlySpan<byte> source, Span<byte> destination, out int size)
        {
            size = destination.Length + 1;
            return CompressionResult.Compressed;
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task IncompleteChangeOfStoredEncodingRetiresMount(bool asyncIo, bool growing)
    {
        using var v = new Volume(compressed: true);
        var original = UnitPayload(growing ? 2 : 16, 11);
        await v.Write(asyncIo, 0, original);
        v.Handle.Flush();
        long first = v.Attr.OffsetToAbsolutePos(0);
        v.Disk.BeforeWrite = (pos, bytes) =>
        {
            // Growth has handed off its extra suffix. Shrink has submitted the new encoded prefix.
            if (growing ? pos == first : v.IsBitmap(pos, bytes.Length))
                v.Disk.FailAfter(bytes, Math.Min(bytes.Length, 17));
        };
        if (growing)
        {
            Assert.Same(v.Disk.Error, await Assert.ThrowsAsync<IOException>(
                () => v.Write(asyncIo, 0, UnitPayload(16, 97))));
        }
        else
        {
            // The surplus is detached without a bitmap edit. Its release fails once the record is published.
            await v.Write(asyncIo, 0, UnitPayload(2, 97));
            Assert.Same(v.Disk.Error, Assert.Throws<IOException>(v.Handle.Flush));
        }

        v.AssertRetired(v.Disk.Error);
    }

    private static SparseStream FragmentFreeSpace(Volume v)
    {
        var filler = v.Fs.OpenFile("filler", FileMode.Create);
        v.Fs.SetAttributes("filler", v.Fs.GetAttributes("filler") | FileAttributes.SparseFile);
        int clusters = (int)(v.Fs.AvailableSpace / Cluster) - 4;
        filler.SetLength((long)clusters * Cluster);
        // Keep four clusters available for metadata. Punch isolated holes in owned storage.
        var data = v.Fs.GetFile(v.Fs.GetDirectoryEntry("filler")!.Value.Reference).GetAttribute(AttributeType.Data, null);
        var fill = new byte[64 * Cluster];
        for (int i = 0; i < clusters; i += 64)
            data.RawBuffer.Write((long)i * Cluster, fill, 0, Math.Min(64, clusters - i) * Cluster);
        for (int i = 2; i < 80; i += 2)
            data.RawBuffer.Clear((long)i * Cluster, Cluster);
        filler.Flush();
        return filler;
    }

    private static NtfsAttribute Data(NtfsFileSystem fs) =>
        fs.GetFile(fs.GetDirectoryEntry("sample")!.Value.Reference).GetAttribute(AttributeType.Data, null);

    private static void CheckSparse(NtfsFileSystem fs, long used, int mapped, int initialized, byte[] expected)
    {
        var attr = Data(fs);
        Assert.Equal(Length, attr.PrimaryRecord.DataLength);
        Assert.Equal(Length, attr.PrimaryRecord.AllocatedLength);
        Assert.Equal(initialized, attr.PrimaryRecord.InitializedDataLength);
        Assert.Equal(mapped * Cluster, attr.CompressedDataSize);
        Assert.Equal(mapped, attr.GetClusters().Sum(r => r.Count));
        foreach (var run in attr.GetClusters())
            for (long i = 0; i < run.Count; ++i) Assert.True(fs.IsClusterInUse(run.Offset + i));
        Assert.Equal(used, fs.UsedSpace);
        Assert.Equal(expected, attr.GetDataBuffer().ReadExactly(0, Length));
    }

    private sealed class Volume : IDisposable
    {
        internal readonly MemoryStream Image = new();
        internal readonly Device Disk;
        internal readonly NtfsFileSystem Fs;
        internal readonly SparseStream Handle;
        internal readonly DiscUtils.Ntfs.File File;
        internal readonly NtfsAttribute Attr;
        private readonly int _bitmapStart;
        private readonly int _bitmapSize;

        private readonly bool _publicIo;

        internal Volume(bool compressed = false, bool large = false, bool publicIo = false)
        {
            _publicIo = publicIo;
            Disk = new Device(Image);
            int size = (large ? 64 : 16) << 20;
            Image.SetLength(size);
            Fs = NtfsFileSystem.Format(Disk, "G4", Geometry.FromCapacity(size), 0, size / 512);
            Handle = Fs.OpenFile("sample", FileMode.CreateNew, FileAccess.ReadWrite, new NewFileOptions(compressed, false, null));
            if (!compressed) Fs.SetAttributes("sample", Fs.GetAttributes("sample") | FileAttributes.SparseFile);
            Handle.SetLength(Length);
            Handle.Flush();
            File = Fs.GetFile(Fs.GetDirectoryEntry("sample")!.Value.Reference);
            Attr = File.GetAttribute(AttributeType.Data, null);
            var map = Fs.GetFile(MasterFileTable.BitmapIndex).GetAttribute(AttributeType.Data, null);
            Assert.Single(map.GetClusters());
            _bitmapStart = (int)map.OffsetToAbsolutePos(0);
            _bitmapSize = (int)map.Length;
        }

        internal void EnableCombinedFlags()
        {
            Attr.Flags |= AttributeFlags.Sparse;
            File.MarkMftRecordDirty();
            File.UpdateRecordInMft();
        }

        internal bool IsBitmap(long pos, int count) => pos < _bitmapStart + _bitmapSize && pos + count > _bitmapStart;
        internal byte[] BitmapBytes() => Image.GetBuffer().AsSpan(_bitmapStart, _bitmapSize).ToArray();
        internal NtfsFileSystem Snapshot() => NtfsTestVolume.RemountReadOnly(Image);
        internal async Task Write(bool asyncIo, long pos, byte[] data)
        {
            if (_publicIo)
            {
                Handle.Position = pos;
                try
                {
                    await Handle.WriteAsync(data.AsMemory());
                }
                catch when (!File.State.IsFaulted)
                {
                    Assert.Equal(pos, Handle.Position);
                    throw;
                }
                Assert.Equal(pos + data.Length, Handle.Position);
            }
            else if (asyncIo) await Attr.RawBuffer.WriteAsync(pos, data.AsMemory(), default);
            else Attr.RawBuffer.Write(pos, data, 0, data.Length);
        }
        internal Exception? RejectionCause() => Assert.Throws<IOException>(() => Fs.UsedSpace).InnerException!.InnerException;
        internal void AssertRetired(Exception error)
        {
            Assert.Same(error, RejectionCause());
            int calls = Disk.Mutations;
            Assert.Throws<IOException>(Handle.Flush);
            Assert.Throws<IOException>(() => Handle.ReadByte());
            Handle.Dispose();
            Fs.Dispose();
            Assert.Equal(calls, Disk.Mutations);
        }
        public void Dispose()
        {
            Handle.Dispose();
            Fs.Dispose();
            Disk.Dispose();
            Image.Dispose();
        }
    }

    internal sealed class Device(MemoryStream image) : WrappingMappedStream<MemoryStream>(image, Ownership.None, null)
    {
        internal delegate void WriteProbe(long position, ReadOnlySpan<byte> proposed);
        internal WriteProbe? BeforeWrite;
        internal int Mutations;
        internal bool RejectFlush;
        internal readonly IOException Error = new("injected opaque backing failure");

        internal void FailAfter(ReadOnlySpan<byte> proposed, int accepted)
        {
            base.Write(proposed[..accepted]);
            throw Error;
        }
        private void Submit(ReadOnlySpan<byte> bytes)
        {
            ++Mutations;
            BeforeWrite?.Invoke(Position, bytes);
            base.Write(bytes);
        }
        public override void Write(byte[] buffer, int offset, int count) => Submit(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer) => Submit(buffer);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Submit(buffer.Span);
            return default;
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token)
            => WriteAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override void Flush() { ++Mutations; if (RejectFlush) throw Error; base.Flush(); }
        public override void Flush(bool durable) { ++Mutations; base.Flush(durable); }
        public override Task FlushAsync(CancellationToken token) { ++Mutations; if (RejectFlush) throw Error; return base.FlushAsync(token); }
        public override void SetLength(long value) { ++Mutations; base.SetLength(value); }
    }
}
