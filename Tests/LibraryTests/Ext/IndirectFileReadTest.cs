using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
#if NETCOREAPP
using System.Threading;
#endif
using System.Threading.Tasks;
using DiscUtils.Ext;
using DiscUtils.Streams;
#if NETCOREAPP
using LibraryTests.Helpers;
#endif

namespace LibraryTests.Ext;

public class IndirectFileReadTest
{
    [Fact]
    public async Task ReadAsyncFollowsLastIndirectEntryAtImageEnd()
    {
        const int blockSize = Block;
        const int dataBlock = 8;
        const int lastIndirectFileBlock = FirstDouble - 1;
        const int dataOffset = 19;
        const string fileName = "tail";
        byte[] expected = [0xCA, 0xFE, 0x12, 0x34, 0x56];
        var image = CreateImage();
        expected.CopyTo(image, (dataBlock * blockSize) + dataOffset);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        var extent = Assert.Single(fs.PathToExtents(fileName));
        Assert.Equal(dataBlock * blockSize, extent.Start);
        Assert.Equal(blockSize, extent.Length);

        using var file = fs.OpenFile(fileName, FileMode.Open, FileAccess.Read);
        var position = lastIndirectFileBlock * blockSize + dataOffset;
        var actual = new byte[expected.Length];

        file.Position = position;
        Assert.Equal(actual.Length, file.Read(actual, 0, actual.Length));
        Assert.Equal(expected, actual);

        Array.Clear(actual, 0, actual.Length);
        file.Position = position;
        Assert.Equal(actual.Length, await file.ReadAsync(actual, 0, actual.Length));
        Assert.Equal(expected, actual);
        Assert.Equal(position + actual.Length, file.Position);
        Assert.Equal(dataBlock * blockSize + dataOffset + actual.Length, raw.Position);
    }

    private const int Block = 1024;
    private const int FileInode = (5 * Block) + (10 * 128);
    private const int FirstDouble = 12 + (Block / sizeof(uint));
    private const int Data = 8 * Block;
    private const int Inner = 9 * Block;
    private const int Outer = 10 * Block;
    private const int Blocks = 11;

    // The backing stream has one extra block to distinguish volume bounds from EOF.
    private static byte[] MappedImage(int logical)
    {
        var image = CreateImage();
        Array.Resize(ref image, (Blocks + 1) * Block);
        Array.Clear(image, Inner, Block);
        Put(image, Block + 4, Blocks);
        Put(image, FileInode + 4, (logical * Block) + 3);
        Put(image, FileInode + 88, 0);
        if (logical == 0)
        {
            Put(image, FileInode + 40, 8);
        }
        else
        {
            Put(image, Inner, 8);
            if (logical == 12)
            {
                Put(image, FileInode + 88, 9);
            }
            else
            {
                Put(image, FileInode + 92, 10);
                Put(image, Outer, 9);
            }
        }

        "abc"u8.CopyTo(image.AsSpan(Data));
        return image;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(12)]
    [InlineData(FirstDouble)]
    public void LogicalCoverageUsesFileOffsetsAndPartialEof(int logical)
    {
        var image = MappedImage(logical);
        using var raw = new LimitedImage(image);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenRawFile(["tail"u8.ToArray()]);
        var start = (long)logical * Block;
        file.Position = 2;
        raw.StopAt = Data;
        raw.Maximum = 1;
        Assert.Empty(file.GetExtentsInRange(0, start));
        Assert.Equal(new StreamExtent(start, 3), Assert.Single(file.Extents));
        Assert.Equal(new StreamExtent(start, 1), Assert.Single(file.GetExtentsInRange(start - 1, 2)));
        Assert.Equal(new StreamExtent(start + 1, 2), Assert.Single(file.GetExtentsInRange(start + 1, long.MaxValue)));
        Assert.Equal(2, file.Position);
        Assert.Equal(new StreamExtent(Data, 3), Assert.Single(fs.PathToExtents("tail")));
    }

    [Fact]
    public void LogicalQueriesSkipUnselectedPointersAndResumeAfterReads()
    {
        var image = MappedImage(12);
        Put(image, FileInode + 4, (15 * Block) + 1);
        Put(image, Inner + 4, 8);
        Put(image, Inner + 8, Blocks);
        Put(image, Inner + 12, 8);
        using var raw = new LimitedImage(image);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("tail", FileMode.Open, FileAccess.Read);
        raw.Seeks = 0;
        var sequence = file.Extents;
        using var first = sequence.GetEnumerator();
        using var second = file.GetExtentsInRange(13 * Block, Block).GetEnumerator();
        Assert.Equal(0, raw.Seeks);
        Assert.True(first.MoveNext());
        Assert.Equal(new StreamExtent(12 * Block, Block), first.Current);
        Assert.Equal(1, raw.Seeks);
        Assert.True(second.MoveNext());
        Assert.False(second.MoveNext());
        file.Position = 12 * Block;
        Assert.Equal(97, file.ReadByte());
        Assert.True(first.MoveNext());
        Assert.Equal(new StreamExtent(13 * Block, Block), first.Current);
        Assert.Throws<IOException>(() => first.MoveNext());
        Assert.Equal(new StreamExtent(15 * Block, 1), Assert.Single(file.GetExtentsInRange(15 * Block, 1)));
        Assert.Equal((12 * Block) + 1, file.Position);
        Put(image, Inner + 8, 0);
        Assert.Equal(new StreamExtent[] { new(12 * Block, Block), new(13 * Block, Block), new(15 * Block, 1) }, sequence);
    }

    [Theory]
    [InlineData(Blocks)]
    [InlineData(5)]
    [InlineData(0)]
    public void MappingFailureStopsAtTheSelectedWordAndAllowsRepair(int badPointer)
    {
        var image = MappedImage(12);
        Put(image, FileInode + 4, (13 * Block) + 3);
        Put(image, FileInode + 84, 8);
        Put(image, Inner + 4, 8);
        using var raw = new LimitedImage(image);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenRawFile(["tail"u8.ToArray()]);
        file.Position = 17;
        raw.Maximum = 1;

        void Check(IEnumerable<long> sequence, int prefix)
        {
            raw.Seeks = 0;
            Assert.Equal(prefix, sequence.Take(prefix).Count());
            Assert.Equal(1, raw.Seeks);
            using var iterator = sequence.GetEnumerator();
            for (var i = 0; i < prefix; i++)
            {
                Assert.True(iterator.MoveNext());
            }

            // Damage a future word only after the preceding result was returned.
            if (badPointer == 0)
            {
                raw.StopAt = Inner + 6;
            }
            else
            {
                Put(image, Inner + 4, badPointer);
            }

            var error = Assert.ThrowsAny<IOException>(() => iterator.MoveNext());
            Assert.Equal(3, raw.Seeks);
            Assert.Equal(error.GetType(), Assert.ThrowsAny<IOException>(() => fs.GetAllocatedClustersCount("tail")).GetType());
            if (badPointer == 0)
            {
                Assert.IsType<EndOfStreamException>(error);
            }
            else
            {
                Assert.Contains(badPointer == Blocks ? "Invalid ext block pointer" : "reserved metadata", error.Message);
            }

            raw.StopAt = long.MaxValue;
            Put(image, Inner + 4, 8);
            Assert.Equal(prefix + 1, sequence.Count());
            Assert.Equal(3, fs.GetAllocatedClustersCount("tail"));
        }

        Check(file.Extents.Select(e => e.Start), 2);
        Check(file.GetExtentsInRange(12 * Block, long.MaxValue).Select(e => e.Start), 1);
        Check(fs.PathToExtents("tail").Select(e => e.Start), 2);
        Check(fs.PathToClusters("tail").Select(e => e.Offset), 2);
        Assert.Equal(17, file.Position);
        using var reopened = new ExtFileSystem(new MemoryStream(image, writable: false));
        Assert.Equal(new StreamExtent[] { new(Data, Block), new(Data, Block), new(Data, 3) }, reopened.PathToExtents("tail"));
    }

    [Fact]
    public void MappingSkipsMissingBranchesAndUnselectedHigherLevelSiblings()
    {
        const int last = FirstDouble + (2 * 256) + 1;
        var image = MappedImage(last);
        Put(image, Outer + 8, 9);
        Put(image, Inner + 4, 8);
        using var raw = new LimitedImage(image);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("tail", FileMode.Open, FileAccess.Read);
        raw.Seeks = 0;
        var start = (FirstDouble + 256L) * Block;
        Assert.Empty(file.GetExtentsInRange(start, 256 * Block));
        Assert.Equal(1, raw.Seeks);
        Put(image, Outer + 4, 5);
        var tail = file.GetExtentsInRange((last - 1L) * Block, long.MaxValue);
        Assert.Equal(new StreamExtent[] { new((last - 1L) * Block, Block), new(last * Block, 3) }, tail);
        Assert.Throws<IOException>(() => file.Extents.ToArray());
        Put(image, Outer + 4, 0);
        Assert.Equal(new long[] { FirstDouble, FirstDouble + 1, last - 1, last },
            file.Extents.Select(e => e.Start / Block));
        Assert.Equal(new long[] { 8, 8, 8, 8 }, fs.PathToClusters("tail").Select(e => e.Offset));
    }

    [Fact]
    public void FollowedLinkAndSubstreamUseTheResolvedFilesLogicalOffsets()
    {
        const int size = 4096;
        var image = DirectoryRecordTest.LinkImage("file", false, false);
        const int inode = (4 * size) + (10 * 128);
        Put(image, inode + 4, size + 3);
        Put(image, inode + 44, 9);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("link", FileMode.Open, FileAccess.Read);
        Assert.Equal(new StreamExtent(size, 3), Assert.Single(file.Extents));
        using (var slice = new SubStream(file, size - 1, 3))
        {
            Assert.Equal(new StreamExtent(1, 2), Assert.Single(slice.Extents));
        }

        Assert.True(file.CanRead);
        Assert.Equal(0, file.ReadByte());
    }

    [Fact]
    public void RepeatedIndirectAddressesBeyondEofAreNeverRead()
    {
        var image = MappedImage(0);
        Put(image, FileInode + 4, 12 * Block);
        Put(image, FileInode + 96, 9);
        Put(image, Inner, 9);
        using var raw = new LimitedImage(image);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("tail", FileMode.Open, FileAccess.Read);
        raw.Seeks = 0;
        raw.StopAt = Inner;
        Assert.Equal(new StreamExtent(0, Block), Assert.Single(file.Extents));
        Assert.Empty(file.GetExtentsInRange(Block, long.MaxValue));
        Assert.Equal(0, raw.Seeks);
    }

    private static void Put(byte[] image, int offset, int value)
        => BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(offset), checked((uint)value));

    [Theory]
    [InlineData(40, 2)]
    [InlineData(40, 3)]
    [InlineData(84, 4)]
    [InlineData(84, 5)]
    [InlineData(84, 6)]
    public void ReservedDirectWordsFailEvenBeyondEof(int field, int pointer)
    {
        var image = MappedImage(0);
        Put(image, FileInode + field, pointer);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("tail"));
        Assert.Contains("reserved metadata", Assert.Throws<IOException>(() => fs.GetFileInfoNoFollow("tail")).Message);
        Assert.Throws<IOException>(() => fs.OpenFile("tail", FileMode.Open, FileAccess.Read));
        Assert.Throws<IOException>(() => fs.GetAllocatedClustersCount("tail"));
    }

    [Theory]
    [InlineData(4096, 2)]
    [InlineData(65536, 6)]
    public void ReservedLastIndirectSlotDoesNotInvalidatePrecedingHole(int size, int shift)
    {
        var image = SizedImage(size, shift);
        var inode = (5 * size) + (10 * 128);
        var length = (12 + (size / 4)) * size;
        Put(image, inode + 4, length);
        Put(image, inode + 88, 9);
        Put(image, (10 * size) - 4, 4);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("tail", FileMode.Open, FileAccess.Read);
        file.Position = length - size - 1;
        Assert.Equal(0, file.ReadByte());
        Assert.Contains("reserved metadata", Assert.Throws<IOException>(() => file.ReadByte()).Message);
        Assert.Empty(file.GetExtentsInRange(length - size - 1, 1));
    }

    private static byte[] SizedImage(int size, int shift)
    {
        var source = CreateImage();
        var image = new byte[11 * size];
        Array.Copy(source, Block, image, Block, Block);
        Array.Copy(source, 2 * Block, image, Math.Max(2 * Block, size), Block);
        Array.Copy(source, 5 * Block, image, 5 * size, 2 * Block);
        Array.Copy(source, 7 * Block, image, 7 * size, Block);
        var inodes = Math.Max(16, size / 128);
        Put(image, Block, inodes);
        Put(image, Block + 4, 11);
        Put(image, Block + 20, size == Block ? 1 : 0);
        Put(image, Block + 24, shift);
        Put(image, Block + 28, shift);
        Put(image, Block + 40, inodes);
        Put(image, (5 * size) + 128 + 4, size);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan((7 * size) + 28), (ushort)(size - 24));
        return image;
    }

    [Theory]
    [InlineData(1024, 0)]
    [InlineData(4096, 2)]
    [InlineData(65536, 6)]
    public void LastTripleSlotUsesDepthEvenWhenAllLevelsShareOneAddress(int size, int shift)
    {
        var image = SizedImage(size, shift);
        var inode = (5 * size) + (10 * 128);
        Put(image, Block + 100, 8); // HUGE_FILE allows the full indirect map.
        Put(image, inode + 88, 0);
        Put(image, inode + 96, 9);
        Put(image, (10 * size) - 4, 9);
        var entries = size / 4L;
        var capacity = (12 + entries + (entries * entries) + (entries * entries * entries)) * size;
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(inode + 4), unchecked((uint)capacity));
        Put(image, inode + 108, (int)(capacity >> 32));
        using var raw = new LimitedImage(image);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("tail", FileMode.Open, FileAccess.Read);
        raw.Seeks = 0;
        Assert.Empty(file.GetExtentsInRange(capacity, long.MaxValue));
        Assert.Empty(file.GetExtentsInRange(capacity - 1, 0));
        Assert.Equal(0, raw.Seeks);
        Assert.Equal(new StreamExtent(capacity - 1, 1), Assert.Single(file.GetExtentsInRange(capacity - 1, long.MaxValue)));
        Assert.Equal(3, raw.Seeks);
        Assert.Equal(new StreamExtent(capacity - size, size), Assert.Single(file.Extents));
        Assert.Equal(new StreamExtent(9L * size, size), Assert.Single(fs.PathToExtents("tail")));

        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(inode + 4), unchecked((uint)(capacity + 1)));
        using var invalid = new ExtFileSystem(new MemoryStream(image, writable: false));
        Assert.Throws<IOException>(() => invalid.PathToExtents("tail").First());
    }

    [Fact]
    public void ReservedRootDirectoryWordRejectsMount()
    {
        var image = MappedImage(0);
        Put(image, (5 * Block) + 128 + 40, 3);
        using var raw = new MemoryStream(image, writable: false);
        Assert.Contains("reserved metadata", Assert.Throws<IOException>(() => new ExtFileSystem(raw)).Message);
    }

    [Fact]
    public void ReservedSiblingAndUnusedRootDoNotBlockSelectedReads()
    {
        var image = MappedImage(12);
        Put(image, FileInode + 4, 15 * Block);
        Put(image, FileInode + 92, 3);
        Put(image, Inner + 4, 4);
        Put(image, Inner + 8, 8);
        using var raw = new LimitedImage(image);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("tail", FileMode.Open, FileAccess.Read);
        using var ranges = file.Extents.GetEnumerator();
        Assert.True(ranges.MoveNext());
        Assert.Equal(new StreamExtent(12 * Block, Block), ranges.Current);
        Assert.Throws<IOException>(() => ranges.MoveNext());
        Assert.Throws<IOException>(() => fs.PathToExtents("tail").ToArray());
        file.Position = 14 * Block;
        Assert.Equal(97, file.ReadByte());
        Assert.Single(file.GetExtentsInRange(12 * Block, Block));
        Put(image, Inner + 4, 0);
        Assert.Equal(2, fs.GetAllocatedClustersCount("tail"));
    }

    private const int FirstTriple = FirstDouble + (256 * 256);

    [Theory]
    [InlineData(12, FileInode + 88, 0)]
    [InlineData(12, Inner, 1)]
    [InlineData(FirstDouble, FileInode + 92, 0)]
    [InlineData(FirstDouble, Outer, 1)]
    [InlineData(FirstDouble, Inner, 2)]
    [InlineData(FirstTriple, FileInode + 96, 0)]
    [InlineData(FirstTriple, 11 * Block, 1)]
    [InlineData(FirstTriple, Outer, 2)]
    [InlineData(FirstTriple, Inner, 3)]
    public async Task ReservedIndirectAddressFailsBeforeTargetSeek(int logical, int field, int seeks)
    {
        var image = MappedImage(logical);
        if (logical == FirstTriple)
        {
            Put(image, Block + 4, 12);
            Put(image, FileInode + 92, 0);
            Put(image, FileInode + 96, 11);
            Put(image, 11 * Block, 10);
        }

        Put(image, field, 5);
        using var raw = new LimitedImage(image);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("tail", FileMode.Open, FileAccess.Read);
        var bytes = new byte[] { 0xcc };
        file.Position = logical * Block;
        raw.Seeks = 0;
        Assert.Contains("reserved metadata", Assert.Throws<IOException>(() => file.Read(bytes, 0, 1)).Message);
        Assert.Equal(seeks, raw.Seeks);
        raw.Seeks = 0;
        await Assert.ThrowsAsync<IOException>(() => file.ReadAsync(bytes, 0, 1));
        Assert.Equal(seeks, raw.Seeks);
#if NETCOREAPP
        Assert.Throws<IOException>(() => file.Read(bytes.AsSpan()));
        await Assert.ThrowsAsync<IOException>(() => file.ReadAsync(bytes.AsMemory()).AsTask());
#endif
        Assert.Equal(logical * Block, file.Position);
        Assert.Equal(0xcc, bytes[0]);
        Assert.Throws<IOException>(() => file.GetExtentsInRange(file.Position, 1).ToArray());
        Assert.Throws<IOException>(() => fs.PathToClusters("tail").ToArray());
        Assert.Throws<IOException>(() => fs.PathToExtents("tail").ToArray());
    }

    [Theory]
    [InlineData(40, 1)]
    [InlineData(40, Blocks)]
    [InlineData(84, 1)]
    [InlineData(84, Blocks)]
    public void DirectPointersAreCheckedOnInodeLoadEvenBeyondEof(int field, int pointer)
    {
        var image = MappedImage(0);
        Put(image, FileInode + field, pointer);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("tail"));
        Assert.Throws<IOException>(() => fs.GetUnixFileInfo("tail"));
        Assert.Throws<IOException>(() => fs.OpenFile("tail", FileMode.Open, FileAccess.Read));
        Assert.Throws<IOException>(() => fs.PathToClusters("tail").ToArray());
        Assert.Throws<IOException>(() => fs.PathToExtents("tail").ToArray());
    }

    [Theory]
    [InlineData(12, FileInode + 88, Blocks)]
    [InlineData(12, Inner, Blocks)]
    [InlineData(FirstDouble, FileInode + 92, Blocks)]
    [InlineData(FirstDouble, Outer, Blocks)]
    [InlineData(FirstDouble, Inner, Blocks)]
    public async Task RejectsInvalidPointerBeforeIo(int logical, int field, int pointer)
    {
        var image = MappedImage(logical);
        Put(image, field, pointer);
        var original = (byte[])image.Clone();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var raw = new MemoryStream(image, writable: false);
            using var fs = new ExtFileSystem(raw);
            using var file = fs.OpenFile("tail", FileMode.Open, FileAccess.Read);
            var bytes = new byte[] { 0xCC };
            file.Position = logical * Block;
            Assert.Throws<IOException>(() => file.Read(bytes, 0, 1));
#if NETCOREAPP
            Assert.Throws<IOException>(() => file.Read(bytes.AsSpan()));
            await Assert.ThrowsAsync<IOException>(() => file.ReadAsync(bytes.AsMemory()).AsTask());
#else
            await Assert.ThrowsAsync<IOException>(() => file.ReadAsync(bytes, 0, 1));
#endif
            Assert.Equal(logical * Block, file.Position);
            Assert.Equal(0xCC, bytes[0]);
            Assert.Throws<IOException>(() => fs.PathToExtents("tail").ToArray());
            Assert.Throws<IOException>(() => fs.PathToClusters("tail").ToArray());
            Assert.True(fs.FileExists("tail"));
        }

        Assert.Equal(original, image);
    }

    [Theory]
    [InlineData(0, FileInode + 40)]
    [InlineData(12, FileInode + 88)]
    [InlineData(12, Inner)]
    [InlineData(FirstDouble, FileInode + 92)]
    [InlineData(FirstDouble, Outer)]
    [InlineData(FirstDouble, Inner)]
    public async Task ZeroPointerLeavesAHole(int logical, int field)
    {
        var image = MappedImage(logical);
        Put(image, field, 0);
        using var raw = new MemoryStream(image, writable: false);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("tail", FileMode.Open, FileAccess.Read);
        var bytes = new byte[] { 1, 2, 3, 4, 5 };
        file.Position = logical * Block;
        Assert.Equal(3, file.Read(bytes, 1, 4));
        Assert.Equal(new byte[] { 1, 0, 0, 0, 5 }, bytes);
        file.Position = logical * Block;
        bytes[1] = 2;
        Assert.Equal(3, await file.ReadAsync(bytes, 1, 4));
        Assert.Equal(new byte[] { 1, 0, 0, 0, 5 }, bytes);
        Assert.Empty(fs.PathToClusters("tail"));
        Assert.Empty(fs.PathToExtents("tail"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(12)]
    [InlineData(FirstDouble)]
    public async Task ShortPhysicalReadsCompleteTheRequestedSlice(int logical)
    {
        using var raw = new LimitedImage(MappedImage(logical));
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("tail", FileMode.Open, FileAccess.Read);
        var position = logical * Block;
        var expected = new byte[] { 0xCC, 97, 98, 99, 0xCC };
        var bytes = new byte[5];
        raw.Maximum = 1;
        bytes.AsSpan().Fill(0xCC);
        file.Position = position;
        Assert.Equal(3, file.Read(bytes, 1, 4));
        Assert.Equal(expected, bytes);
#if NETCOREAPP
        bytes.AsSpan().Fill(0xCC);
        file.Position = position;
        Assert.Equal(3, file.Read(bytes.AsSpan(1, 4)));
        Assert.Equal(expected, bytes);
        bytes.AsSpan().Fill(0xCC);
        file.Position = position;
        Assert.Equal(3, await file.ReadAsync(bytes.AsMemory(1, 4)));
        Assert.Equal(expected, bytes);
        Assert.True(raw.AsyncReads >= (logical == FirstDouble ? 11 : logical == 12 ? 7 : 3));
#endif
        bytes.AsSpan().Fill(0xCC);
        file.Position = position;
        Assert.Equal(3, await file.ReadAsync(bytes, 1, 4));
        Assert.Equal(expected, bytes);
        Assert.Equal(file.Length, file.Position);
        Assert.Equal(0, file.Read(bytes, 0, 1));
        var range = Assert.Single(fs.PathToExtents("tail"));
        Assert.Equal(Data, range.Start);
        Assert.Equal(3, range.Length);
        Assert.Equal(8, Assert.Single(fs.PathToClusters("tail")).Offset);
        Assert.Equal(1, fs.GetAllocatedClustersCount("tail"));
    }

    [Theory]
    [InlineData(1024, 0, true)]
    [InlineData(4096, 0, true)]
    [InlineData(1024, 1, true)]
    [InlineData(4096, 1, true)]
    [InlineData(4096, 2, true)]
    [InlineData(4096, 3, true)]
    [InlineData(4096, 4, true)]
    [InlineData(1024, 0, false)]
    [InlineData(4096, 0, false)]
    public async Task TripleIndirectDataAndHoles(int size, int missingDepth, bool laterBranch)
    {
        var image = CreateImage();
        var expanded = new byte[16 * size];
        Array.Copy(image, Block, expanded, Block, Block);
        Array.Copy(image, 2 * Block, expanded, Math.Max(2048, size), Block);
        Array.Copy(image, 5 * Block, expanded, 5 * size, 2 * Block);
        Array.Copy(image, 7 * Block, expanded, 7 * size, Block);
        Put(expanded, Block, size == Block ? 16 : 32);
        Put(expanded, Block + 40, size == Block ? 16 : 32);
        Put(expanded, Block + 4, 16);
        Put(expanded, Block + 20, size == Block ? 1 : 0);
        Put(expanded, Block + 24, size == Block ? 0 : 2);
        Put(expanded, Block + 28, size == Block ? 0 : 2);
        Put(expanded, 5 * size + 128 + 4, size);
        BinaryPrimitives.WriteUInt16LittleEndian(expanded.AsSpan(7 * size + 28), (ushort)(size - 24));

        var inode = 5 * size + 10 * 128;
        var entries = size / 4;
        var firstTriple = 12L + entries + (long)entries * entries;
        var logical = laterBranch ? firstTriple + (long)entries * entries + entries + 1 : firstTriple;
        var index = laterBranch ? 4 : 0;
        var length = logical * size + 3;
        BinaryPrimitives.WriteUInt32LittleEndian(expanded.AsSpan(inode + 4), unchecked((uint)length));
        Put(expanded, inode + 108, (int)(length >> 32));
        Put(expanded, inode + 88, 0);
        Put(expanded, inode + 92, 0);
        Put(expanded, inode + 96, missingDepth == 1 ? 0 : 11);
        Put(expanded, 11 * size + index, missingDepth == 2 ? 0 : 10);
        Put(expanded, 10 * size + index, missingDepth == 3 ? 0 : 9);
        Put(expanded, 9 * size + index, missingDepth == 4 ? 0 : 8);
        "abc"u8.CopyTo(expanded.AsSpan(8 * size));

        if (!laterBranch)
        {
            Put(expanded, inode + 92, 12);
            Put(expanded, 12 * size + size - 4, 13);
            Put(expanded, 13 * size + size - 4, 14);
            expanded[15 * size - 1] = 0x7f;
        }

        var original = (byte[])expanded.Clone();
        using var raw = new LimitedImage(expanded);
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("tail", FileMode.Open, FileAccess.Read);
        var expected = missingDepth == 0 ? new byte[] { 0, 97, 98, 99 } : new byte[4];
        if (!laterBranch)
        {
            expected[0] = 0x7f;
        }

        var actual = new byte[4];
        var position = logical * size - 1;
        Assert.Equal(length, file.Length);
        raw.Seeks = 0;
        var tail = file.GetExtentsInRange(logical * size, long.MaxValue);
        if (missingDepth == 0)
        {
            Assert.Equal(new StreamExtent(logical * size, 3), Assert.Single(tail));
        }
        else
        {
            Assert.Empty(tail);
        }

        Assert.Equal(missingDepth == 0 ? 3 : missingDepth - 1, raw.Seeks);
        raw.Maximum = 1;
        file.Position = position;
        actual.AsSpan().Fill(0xcc);
        Assert.Equal(4, file.Read(actual, 0, 4));
        Assert.Equal(expected, actual);
#if NETCOREAPP
        if (missingDepth == 0)
        {
            using var source = new CancellationTokenSource();
            file.Position = logical * size;
            actual.AsSpan().Fill(0xcc);
            raw.CancelOnRead = source;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => file.ReadAsync(actual.AsMemory(), source.Token).AsTask());
            Assert.Equal(logical * size, file.Position);
            Assert.Equal(0xcc, actual[0]);
            raw.CancelOnRead = null;
        }

        file.Position = position;
        actual.AsSpan().Fill(0xcc);
        Assert.Equal(4, file.Read(actual.AsSpan()));
        Assert.Equal(expected, actual);
        file.Position = position;
        actual.AsSpan().Fill(0xcc);
        Assert.Equal(4, await file.ReadAsync(actual.AsMemory()));
        Assert.Equal(expected, actual);
#endif
        file.Position = position;
        actual.AsSpan().Fill(0xcc);
        Assert.Equal(4, await file.ReadAsync(actual, 0, 4));
        Assert.Equal(expected, actual);
        Assert.Equal(length, file.Position);
        Assert.Equal(0, file.Read(actual, 0, 4));
        if (missingDepth == 0)
        {
            var extents = fs.PathToExtents("tail").ToArray();
            Assert.Equal(laterBranch ? 1 : 2, extents.Length);
            if (!laterBranch)
            {
                Assert.Equal(14 * size, extents[0].Start);
                Assert.Equal(size, extents[0].Length);
            }

            var extent = extents[extents.Length - 1];
            Assert.Equal(8 * size, extent.Start);
            Assert.Equal(3, extent.Length);
            Assert.Equal(laterBranch ? new long[] { 8 } : new long[] { 14, 8 },
                fs.PathToClusters("tail").Select(range => range.Offset));
            Assert.Equal(laterBranch ? 1 : 2, fs.GetAllocatedClustersCount("tail"));
        }
        else
        {
            Assert.Empty(fs.PathToExtents("tail"));
            Assert.Empty(fs.PathToClusters("tail"));
        }

        Assert.Equal(original, expanded);
    }

    internal sealed class LimitedImage(byte[] image) : MemoryStream(image, writable: false)
    {
        public int Seeks { get; set; }

        public override long Position
        {
            get => base.Position;
            set
            {
                Seeks++;
                base.Position = value;
            }
        }

        public int Maximum { get; set; } = int.MaxValue;
        public long StopAt { get; set; } = long.MaxValue;

        // Fail only the targeted block so the outer pointer can still reach a truncated inner block.
        private int Limit(int count)
            => Position / Block == StopAt / Block
                ? (int)Math.Min(Math.Min(count, Maximum), Math.Max(0, StopAt - Position))
                : Math.Min(count, Maximum);

        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Limit(count));

#if NETCOREAPP
        public int AsyncReads { get; private set; }
        public CancellationTokenSource? CancelOnRead { get; set; }

        public override int Read(Span<byte> buffer) => base.Read(buffer[..Limit(buffer.Length)]);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            AsyncReads++;
            CancelOnRead?.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return new(Read(buffer.Span));
        }
#endif
    }

#if NETCOREAPP
    [Theory]
    [InlineData(Outer + 2)]
    [InlineData(Inner + 2)]
    public async Task TruncatedPointerIsNotAHole(int stop)
    {
        using var raw = new LimitedImage(MappedImage(FirstDouble));
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("tail", FileMode.Open, FileAccess.Read);
        file.Position = FirstDouble * Block;
        var bytes = new byte[] { 0xCC };
        raw.StopAt = stop;
        Assert.Throws<EndOfStreamException>(() => file.Extents.First());
        Assert.Throws<EndOfStreamException>(() => file.Read(bytes, 0, 1));
        await Assert.ThrowsAsync<EndOfStreamException>(() => file.ReadAsync(bytes.AsMemory()).AsTask());
        Assert.Equal(0xCC, bytes[0]);
        Assert.Equal(FirstDouble * Block, file.Position);
        raw.StopAt = long.MaxValue;
        Assert.Equal(97, file.ReadByte());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(FirstDouble)]
    public async Task CancellationPreservesPositionAndAllowsRetry(int logical)
    {
        using var raw = new LimitedImage(MappedImage(logical));
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("tail", FileMode.Open, FileAccess.Read);
        using var source = new CancellationTokenSource();
        raw.CancelOnRead = source;
        file.Position = logical * Block;
        var bytes = new byte[] { 0xCC };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => file.ReadAsync(bytes.AsMemory(), source.Token).AsTask());
        Assert.Equal(logical * Block, file.Position);
        Assert.Equal(0xCC, bytes[0]);
        raw.CancelOnRead = null;
        Assert.Equal(1, await file.ReadAsync(bytes.AsMemory()));
        Assert.Equal(97, bytes[0]);
    }

    internal const string GroupName = "ext-physical";

    internal static IsolatedScenarioGroup Group { get; } = new(GroupName, typeof(ExtFileSystem).Assembly,
    [
        new("journal", "rejected", CheckJournal, true),
        new("truncated", "rejected", CheckTruncation, true)
    ]);

    [Theory]
    [InlineData("journal")]
    [InlineData("truncated")]
    public void RequiredReadsTerminateInAChild(string scenario) => ChildProcessRunner.RunScenario(Group, scenario);

    private static Task<string> CheckJournal()
    {
        var image = MappedImage(0);
        const int journal = (5 * Block) + (7 * 128);
        Put(image, Block + 92, 4);
        Put(image, Block + 224, 8);
        Put(image, journal, 0x81A4);
        image[journal + 26] = 1;
        Put(image, journal + 4, Block);
        Put(image, journal + 40, Blocks + 1);
        using var raw = new MemoryStream(image, writable: false);
        Assert.Throws<IOException>(() => new ExtFileSystem(raw));
        Assert.True(raw.CanRead);
        Put(image, journal + 40, 10);
        BinaryPrimitives.WriteUInt32BigEndian(image.AsSpan(Outer), 0xC03B3998);
        BinaryPrimitives.WriteUInt32BigEndian(image.AsSpan(Outer + 4), 4);
        using var fs = new ExtFileSystem(raw);
        Assert.True(fs.FileExists("tail"));
        return Task.FromResult("rejected");
    }

    private static async Task<string> CheckTruncation()
    {
        using var raw = new LimitedImage(MappedImage(0));
        using var fs = new ExtFileSystem(raw);
        using var file = fs.OpenFile("tail", FileMode.Open, FileAccess.Read);
        raw.StopAt = Data + 1;
        var bytes = new byte[] { 1, 2, 3, 4, 5 };
        Assert.Throws<EndOfStreamException>(() => file.Read(bytes, 1, 3));
        Assert.Throws<EndOfStreamException>(() => file.Read(bytes.AsSpan(1, 3)));
        await Assert.ThrowsAsync<EndOfStreamException>(() => file.ReadAsync(bytes.AsMemory(1, 3)).AsTask());
        Assert.Equal(0, file.Position);
        Assert.Equal(new byte[] { 1, 97, 3, 4, 5 }, bytes);
        raw.StopAt = long.MaxValue;
        Assert.Equal(3, await file.ReadAsync(bytes.AsMemory(1, 3)));
        Assert.Equal(new byte[] { 1, 97, 98, 99, 5 }, bytes);
        return "rejected";
    }
#endif

    private static byte[] CreateImage()
    {
        const int blockSize = 1024;
        const int rootBlock = 7;
        const int dataBlock = 8;
        const int indirectBlock = 9;
        const int lastIndirectFileBlock = FirstDouble - 1;
        const int fileSize = (lastIndirectFileBlock + 1) * blockSize;
        const int inodeSize = 128;

        // Minimal dynamic-revision Ext image with one group, one sparse file and a legacy block map.
        var image = new byte[(indirectBlock + 1) * blockSize];
        var superblock = blockSize;
        Write32(superblock + 0, 16); // s_inodes_count
        Write32(superblock + 4, indirectBlock + 1); // s_blocks_count
        Write32(superblock + 16, 5); // s_free_inodes_count
        Write32(superblock + 20, 1); // s_first_data_block
        Write32(superblock + 32, 8192); // s_blocks_per_group
        Write32(superblock + 36, 8192); // s_clusters_per_group
        Write32(superblock + 40, 16); // s_inodes_per_group
        Write16(superblock + 56, 0xEF53); // s_magic
        Write16(superblock + 58, 1); // clean file system
        Write32(superblock + 76, 1); // s_rev_level
        Write32(superblock + 84, 11); // s_first_ino
        Write16(superblock + 88, inodeSize); // s_inode_size
        Write32(superblock + 96, 2); // FILETYPE incompat feature

        const int inodeTableBlock = 5;
        var group = 2 * blockSize;
        Write32(group, 3); // bg_block_bitmap
        Write32(group + 4, 4); // bg_inode_bitmap
        Write32(group + 8, inodeTableBlock); // bg_inode_table
        Write16(group + 14, 5); // bg_free_inodes_count
        Write16(group + 16, 1); // bg_used_dirs_count
        image.AsSpan(3 * blockSize, 2 * blockSize).Fill(0xFF);
        image[4 * blockSize + 1] = 0x07; // inodes 12 through 16 are free

        var rootInode = inodeTableBlock * blockSize + inodeSize; // inode 2
        Write16(rootInode, 0x41ED); // directory, 0755
        Write32(rootInode + 4, blockSize);
        Write16(rootInode + 26, 2); // i_links_count
        Write32(rootInode + 28, 2); // i_blocks_lo in 512-byte units
        Write32(rootInode + 40, rootBlock); // i_block[0]

        const int fileInodeNumber = 11;
        var fileInode = inodeTableBlock * blockSize + (fileInodeNumber - 1) * inodeSize;
        Write16(fileInode, 0x81A4); // regular file, 0644
        Write32(fileInode + 4, fileSize);
        Write16(fileInode + 26, 1);
        Write32(fileInode + 28, 4); // data and indirect blocks
        Write32(fileInode + 88, indirectBlock); // i_block[12]

        var rootEntry = rootBlock * blockSize;
        WriteDirectoryEntry(rootEntry, 2, 12, 2, "."u8);
        WriteDirectoryEntry(rootEntry + 12, 2, 12, 2, ".."u8);
        WriteDirectoryEntry(rootEntry + 24, fileInodeNumber, blockSize - 24, 1, "tail"u8);

        Write32(image.Length - sizeof(uint), dataBlock);

        return image;

        void WriteDirectoryEntry(int offset, uint inode, ushort length, byte type, ReadOnlySpan<byte> name)
        {
            Write32(offset, inode);
            Write16(offset + 4, length);
            image[offset + 6] = (byte)name.Length;
            image[offset + 7] = type;
            name.CopyTo(image.AsSpan(offset + 8));
        }

        void Write16(int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(offset), value);
        void Write32(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(offset), value);
    }
}