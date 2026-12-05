using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.Ntfs;
using File = DiscUtils.Ntfs.File;

namespace LibraryTests.Ntfs;

/// <summary>
/// Damaged volumes, and valid states only another driver produces. The reader reports damage as an error of the
/// file system instead of looping, overflowing the stack, or carrying on with the wrong record.
/// </summary>
public class CorruptVolumeTest
{
    private const int Sector = 512;

    private static BiosParameterBlock Bpb(MemoryStream image) =>
        BiosParameterBlock.FromBytes(image.GetBuffer().AsSpan(0, Sector));

    // Valid for the records of the first extent of $MFT, which holds every record these small volumes use.
    private static Span<byte> RecordBytes(MemoryStream image, long index)
    {
        var bpb = Bpb(image);
        return image.GetBuffer().AsSpan(
            checked((int)((bpb.MftCluster * bpb.BytesPerCluster) + (index * bpb.MftRecordSize))), bpb.MftRecordSize);
    }

    private static FileRecord ParseRecord(MemoryStream image, long index)
    {
        var record = new FileRecord(Bpb(image).BytesPerSector);
        record.FromBytes(RecordBytes(image, index).ToArray());
        return record;
    }

    private static void EditRecord(MemoryStream image, long index, Action<FileRecord> edit)
    {
        var record = ParseRecord(image, index);
        edit(record);
        var bytes = new byte[Bpb(image).MftRecordSize];
        record.ToBytes(bytes);
        bytes.CopyTo(RecordBytes(image, index));
    }

    private static long IndexOf(NtfsFileSystem fs, string path) => fs.GetFileId(path) & 0x0000ffffffffffffL;

    private static byte[] ReadAll(Stream stream)
    {
        var data = new byte[stream.Length];
        var done = 0;
        while (done < data.Length)
        {
            var read = stream.Read(data, done, data.Length - done);
            Assert.NotEqual(0, read);
            done += read;
        }

        return data;
    }

    private static byte[] Read(NtfsFileSystem fs, string path)
    {
        using var stream = fs.OpenFile(path, FileMode.Open, FileAccess.Read);
        return ReadAll(stream);
    }

    private static MemoryStream VolumeWith(string path, byte[] content, out long index)
    {
        var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        fs.WriteAllBytes(path, content);
        index = IndexOf(fs, path);
        return image;
    }

    private static NtfsFileSystem Remount(MemoryStream image)
    {
        image.Position = 0;
        return new NtfsFileSystem(image);
    }

    [Theory]
    [InlineData("no-length")]
    [InlineData("zeroed")]
    [InlineData("past-record")]
    public void ADamagedAttributeAreaIsRefused(string damage)
    {
        using var image = VolumeWith("a", new byte[10], out var index);
        var record = RecordBytes(image, index);
        int first = BinaryPrimitives.ReadUInt16LittleEndian(record[0x14..]);
        switch (damage)
        {
            case "no-length":
                BinaryPrimitives.WriteUInt32LittleEndian(record[(first + 4)..], 0);
                break;
            case "zeroed":
                record[first..(Sector - 2)].Clear();
                break;
            case "past-record":
                BinaryPrimitives.WriteUInt32LittleEndian(record[(first + 4)..], 0x10000);
                break;
        }

        using var fs = NtfsTestVolume.RemountReadOnly(image);
        Assert.ThrowsAny<IOException>(() => fs.OpenFile("a", FileMode.Open, FileAccess.Read).Dispose());
    }

    [Fact]
    public void AFreeRecordWithLeftoverDamageIsReused()
    {
        using var image = new MemoryStream();
        long index;
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.WriteAllBytes("a", new byte[10]);
            index = IndexOf(fs, "a");
            fs.DeleteFile("a");
        }

        var record = RecordBytes(image, index);
        Assert.Equal(0, record[0x16] & 1);
        int first = BinaryPrimitives.ReadUInt16LittleEndian(record[0x14..]);
        record[first..(Sector - 2)].Clear();

        using (var fs = Remount(image))
        {
            fs.WriteAllBytes("b", [1, 2, 3]);
            Assert.Equal(index, IndexOf(fs, "b"));
        }

        using var check = NtfsTestVolume.RemountReadOnly(image);
        Assert.Equal([1, 2, 3], Read(check, "b"));
    }

    [Theory]
    [InlineData((byte)2)] // The second sector would go unverified, its last two bytes still the sequence number.
    [InlineData((byte)0)]
    [InlineData((byte)4)]
    public void AnUpdateSequenceArrayOfTheWrongSizeIsRefused(byte count)
    {
        using var image = VolumeWith("a", new byte[10], out var index);
        Assert.Equal(1024, Bpb(image).MftRecordSize);
        Assert.Equal(3, RecordBytes(image, index)[6]);
        RecordBytes(image, index)[6] = count;

        using var fs = NtfsTestVolume.RemountReadOnly(image);
        Assert.ThrowsAny<IOException>(() => fs.OpenFile("a", FileMode.Open, FileAccess.Read).Dispose());
    }

    [Theory]
    [InlineData("oversized")]
    [InlineData("negative")]
    [InlineData("unterminated")]
    public void DamagedMappingPairsAreRefused(string damage)
    {
        using var image = VolumeWith("a", new byte[16 * 4096], out var index);
        var parsed = ParseRecord(image, index);
        var data = (NonResidentAttributeRecord)parsed.GetAttribute(AttributeType.Data);
        var attribute = checked((int)parsed.GetAttributeOffset(data.AttributeId));

        var record = RecordBytes(image, index);
        var pairs = attribute + BinaryPrimitives.ReadUInt16LittleEndian(record[(attribute + 0x20)..]);
        var end = attribute + BinaryPrimitives.ReadInt32LittleEndian(record[(attribute + 4)..]);
        Assert.True(end < Sector - 2);
        var lengthBytes = record[pairs] & 0x0F;
        switch (damage)
        {
            case "oversized":
                record[pairs] = (byte)(0x90 | lengthBytes);
                break;
            case "negative":
                record[pairs + lengthBytes] |= 0x80;
                break;
            case "unterminated":
                var terminator = pairs;
                while (record[terminator] != 0)
                {
                    terminator += 1 + (record[terminator] & 0x0F) + (record[terminator] >> 4);
                }

                // A hole whose cluster count takes every byte up to the end of the attribute.
                var room = end - terminator;
                Assert.InRange(room, 2, 9);
                record[terminator] = (byte)(room - 1);
                record[terminator + 1] = 1;
                break;
        }

        using var fs = NtfsTestVolume.RemountReadOnly(image);
        Assert.ThrowsAny<IOException>(() => fs.OpenFile("a", FileMode.Open, FileAccess.Read).Dispose());
    }

    [Fact]
    public void MappingPairsAreDecodedWithinTheirBounds()
    {
        var run = new DataRun();
        Assert.Equal(4, run.Read([0x21, 0x10, 0x00, 0x01, 0x00]));
        Assert.Equal(16, run.RunLength);
        Assert.Equal(0x100, run.RunOffset);

        Assert.Throws<IOException>(() => new DataRun().Read([0x91, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0]));
        Assert.Throws<IOException>(() => new DataRun().Read([0x11, 0x80, 0x10]));
        Assert.Throws<IOException>(() => new DataRun().Read([0x21, 0x10]));
    }

    [Fact]
    public void TheCheckerReadsARecordWhateverTheSectorSize()
    {
        using var image = VolumeWith("a", new byte[10], out _);
        var bytes = RecordBytes(image, 0).ToArray();
        var record = new GenericFixupRecord(4096);
        record.FromBytes(bytes);
        Assert.Equal(bytes.Length, record.Content.Length);
    }

    private const int IndexBlockHeader = 0x18;

    private static ushort U16(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16LittleEndian(bytes);

    // The offset of the end entry in a node that starts with its index header.
    private static int EndEntry(ReadOnlySpan<byte> node)
    {
        var entry = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(node));
        while ((U16(node[(entry + 0x0C)..]) & 2) == 0)
        {
            entry += U16(node[(entry + 8)..]);
        }

        return entry;
    }

    // The block with its update sequence array applied, as the driver sees it after reading.
    private static byte[] ReadBlock(Stream allocation, long position, int size)
    {
        var block = new byte[size];
        allocation.Position = position;
        var done = 0;
        while (done < size)
        {
            done += allocation.Read(block, done, size - done);
        }

        int array = U16(block.AsSpan(4));
        for (var i = 1; i < U16(block.AsSpan(6)); i++)
        {
            block.AsSpan(array + (2 * i), 2).CopyTo(block.AsSpan((i * Sector) - 2));
        }

        return block;
    }

    private static void WriteBlock(Stream allocation, long position, byte[] block)
    {
        int array = U16(block.AsSpan(4));
        for (var i = 1; i < U16(block.AsSpan(6)); i++)
        {
            block.AsSpan((i * Sector) - 2, 2).CopyTo(block.AsSpan(array + (2 * i)));
            block.AsSpan(array, 2).CopyTo(block.AsSpan((i * Sector) - 2));
        }

        allocation.Position = position;
        allocation.Write(block, 0, block.Length);
    }

    private delegate void IndexEdit(Stream allocation, IndexRoot root, byte[] rootNode);

    // A directory "d" with enough names for several index blocks, whose index allocation is then edited.
    private static MemoryStream VolumeWithIndex(IndexEdit edit)
    {
        var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        fs.CreateDirectory("d");
        for (var i = 0; i < 300; i++)
        {
            fs.WriteAllBytes($@"d\a-file-with-quite-a-long-name-{i:D5}.txt", []);
        }

        var directory = fs.GetFile(fs.GetDirectoryEntry("d")!.Value.Reference);
        var root = directory.GetStream(AttributeType.IndexRoot, "$I30")!.Value.GetContent<IndexRoot>();
        byte[] rootBytes;
        using (var stream = directory.OpenStream(AttributeType.IndexRoot, "$I30", FileAccess.Read))
        {
            rootBytes = ReadAll(stream);
        }

        using var allocation = directory.OpenStream(AttributeType.IndexAllocation, "$I30", FileAccess.ReadWrite);
        Assert.True(allocation.Length >= 2 * root.IndexAllocationSize);
        edit(allocation, root, rootBytes.AsSpan(IndexRoot.HeaderOffset).ToArray());
        return image;
    }

    [Theory]
    [InlineData("enumerate")]
    [InlineData("find")]
    [InlineData("add")]
    public void AnIndexThatLeadsBackToItselfIsRefused(string operation)
    {
        using var image = VolumeWithIndex((allocation, root, rootNode) =>
        {
            var size = checked((int)root.IndexAllocationSize);

            // Follow the last child pointer of each node down to a leaf.
            var node = rootNode;
            long vcn = -1;
            byte[]? block = null;
            while (true)
            {
                var end = EndEntry(node);
                if ((U16(node.AsSpan(end + 0x0C)) & 1) == 0)
                {
                    break;
                }

                vcn = BinaryPrimitives.ReadInt64LittleEndian(node.AsSpan(end + U16(node.AsSpan(end + 8)) - 8));
                block = ReadBlock(allocation, root.GetBlockIndex(vcn) * size, size);
                node = block.AsSpan(IndexBlockHeader).ToArray();
            }

            Assert.NotNull(block);

            // Give the end entry of the leaf a child pointer: the leaf itself.
            var leaf = block.AsSpan(IndexBlockHeader);
            var last = EndEntry(leaf);
            var used = BinaryPrimitives.ReadUInt32LittleEndian(leaf[4..]);
            Assert.True(used + 8 <= BinaryPrimitives.ReadUInt32LittleEndian(leaf[8..]));
            BinaryPrimitives.WriteUInt16LittleEndian(leaf[(last + 8)..], 0x18);
            BinaryPrimitives.WriteUInt16LittleEndian(leaf[(last + 0x0C)..], 3);
            BinaryPrimitives.WriteInt64LittleEndian(leaf[(last + 0x10)..], vcn);
            BinaryPrimitives.WriteUInt32LittleEndian(leaf[4..], used + 8);
            leaf[0x0C] = 1;
            WriteBlock(allocation, root.GetBlockIndex(vcn) * size, block);
        });

        using var fs = Remount(image);
        const string AfterEveryName = @"d\~after-every-name";
        switch (operation)
        {
            case "enumerate":
                Assert.Throws<InvalidDataException>(() => fs.GetFiles("d").Count());
                break;
            case "find":
                Assert.Throws<InvalidDataException>(() => fs.FileExists(AfterEveryName));
                break;
            case "add":
                Assert.Throws<InvalidDataException>(() => fs.WriteAllBytes(AfterEveryName, []));
                break;
        }
    }

    [Fact]
    public void AnIndexBlockFromAnotherPositionIsRefused()
    {
        using var image = VolumeWithIndex((allocation, root, _) =>
        {
            var size = checked((int)root.IndexAllocationSize);
            var first = new byte[size];
            allocation.Position = 0;
            Assert.Equal(size, allocation.Read(first, 0, size));
            Assert.Equal("INDX"u8.ToArray(), first.AsSpan(0, 4).ToArray());
            allocation.Position = size;
            allocation.Write(first, 0, size);
        });

        using var fs = NtfsTestVolume.RemountReadOnly(image);
        Assert.Throws<InvalidDataException>(() => fs.GetFiles("d").Count());
    }

    [Fact]
    public void AnIndexEntryThatLeavesItsBlockIsRefused()
    {
        using var image = VolumeWithIndex((allocation, root, _) =>
        {
            var size = checked((int)root.IndexAllocationSize);
            var block = ReadBlock(allocation, 0, size);
            var node = block.AsSpan(IndexBlockHeader);
            var entry = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(node));
            BinaryPrimitives.WriteUInt16LittleEndian(node[(entry + 0x0A)..], 0xFFF0);
            WriteBlock(allocation, 0, block);
        });

        using var fs = NtfsTestVolume.RemountReadOnly(image);
        Assert.Throws<InvalidDataException>(() => fs.GetFiles("d").Count());
    }

    [Theory]
    [InlineData(0x0D, (byte)0)] // No sectors in a cluster.
    [InlineData(0x0D, (byte)3)] // Not a power of two.
    [InlineData(0x0D, (byte)0x81)] // Two to the power 127.
    [InlineData(0x0D, (byte)0xF0)] // 32 MiB clusters.
    [InlineData(0x0C, (byte)3)] // 768-byte sectors.
    [InlineData(0x40, (byte)0x81)]
    [InlineData(0x40, (byte)3)]
    [InlineData(0x44, (byte)0)]
    [InlineData(0x44, (byte)3)]
    [InlineData(0x44, (byte)0x90)]
    public void ABootSectorWithImpossibleGeometryIsNotNtfs(int offset, byte value)
    {
        using var image = VolumeWith("a", new byte[10], out _);
        Assert.True(NtfsFileSystem.Detect(image));
        image.GetBuffer()[offset] = value;

        Assert.False(NtfsFileSystem.Detect(image));
        image.Position = 0;
        Assert.Throws<InvalidFileSystemException>(() => new NtfsFileSystem(image, NtfsJournalMode.Ignore));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("version")]
    public void AVolumeWithoutASupportedVersionIsRefused(string damage)
    {
        using var image = VolumeWith("a", new byte[10], out _);
        EditRecord(image, 3, record =>
        {
            var information = (ResidentAttributeRecord)record.GetAttribute(AttributeType.VolumeInformation);
            if (damage == "missing")
            {
                record.RemoveAttribute(information.AttributeId);
            }
            else
            {
                information.DataBuffer.Write(8, [4], 0, 1);
            }
        });

        image.Position = 0;
        Assert.Throws<InvalidFileSystemException>(() => new NtfsFileSystem(image, NtfsJournalMode.Ignore));
    }

    [Fact]
    public void IndexGeometryMustFitAnUpdateSequenceArray()
    {
        using var image = VolumeWith("geometry", [1], out _);
        var bpb = Bpb(image);
        bpb.RawIndexBufferSize = 16;
        Assert.True(bpb.IsValid(image.Length));
        bpb.RawIndexBufferSize = 32;
        Assert.False(bpb.IsValid(image.Length));
    }

    [Theory]
    [InlineData(0x10, 0)]
    [InlineData(0x11, 0)]
    public void NonterminalMappingPairMustAdvance(byte header, byte clusters)
    {
        Assert.Throws<IOException>(() => new DataRun().Read([header, clusters, 1]));
    }

    [Fact]
    public void ViewIndexValueCanFollowPaddingBeforeTheChildPointer()
    {
        byte[] entry =
        [
            0x18, 0, 3, 0, 0, 0, 0, 0, 0x28, 0, 2, 0, 1, 0, 0, 0,
            0x12, 0x34, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
            0xAA, 0xBB, 0xCC, 0, 0, 0, 0, 0,
            0x09, 0, 0, 0, 0x01, 0, 0, 0,
        ];
        var parsed = new IndexEntry(false);
        Assert.Equal(entry.Length, parsed.Read(entry));
        Assert.Equal([0x12, 0x34], parsed.KeyBuffer);
        Assert.Equal([0xAA, 0xBB, 0xCC], parsed.DataBuffer);
        Assert.Equal(0x100000009L, parsed.ChildrenVirtualCluster);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(255)]
    [InlineData(131074)]
    [InlineData(131072)]
    public void UnusableUpCaseTableRefusesMount(int length)
    {
        using var image = VolumeWith("name", [1], out _);
        EditRecord(image, 10, record =>
        {
            var data = (NonResidentAttributeRecord)record.GetAttribute(AttributeType.Data);
            data.DataLength = length;
            if (length == 131072)
            {
                var physical = data.DataRuns[0].RunOffset * Bpb(image).BytesPerCluster;
                image.GetBuffer()[physical + 2 * 'a'] = (byte)'a';
            }
        });
        var before = image.ToArray();
        Assert.Throws<InvalidDataException>(() => Remount(image));
        Assert.Throws<InvalidDataException>(() => NtfsTestVolume.RemountReadOnly(image));
        Assert.Equal(before, image.ToArray());
    }

    [Fact]
    public void AShortUpperCaseTableStillComparesEveryCharacter()
    {
        using var image = VolumeWith("a", new byte[10], out _);
        const string Name = "中文";
        using (var fs = Remount(image))
        {
            fs.WriteAllBytes(Name, [1]);
        }
        EditRecord(image, 10, record =>
        {
            var data = (NonResidentAttributeRecord)record.GetAttribute(AttributeType.Data);
            data.InitializedDataLength = 1000;
            data.DataLength = 1000;
        });

        var before = image.ToArray();
        Assert.Throws<InvalidDataException>(() => Remount(image));
        using var reader = NtfsTestVolume.RemountReadOnly(image);
        Assert.Equal([1], reader.ReadAllBytes(Name));
        Assert.True(reader.FileExists("A"));
        Assert.Equal(before, image.ToArray());
    }

    [Fact]
    public void ARecordThatNamesAnotherSlotIsRefused()
    {
        using var image = new MemoryStream();
        long a, b;
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.WriteAllBytes("a", [1]);
            fs.WriteAllBytes("b", [2]);
            a = IndexOf(fs, "a");
            b = IndexOf(fs, "b");
        }

        RecordBytes(image, a).CopyTo(RecordBytes(image, b));

        using var damaged = NtfsTestVolume.RemountReadOnly(image);
        var error = Assert.Throws<IOException>(() => damaged.OpenFile("b", FileMode.Open, FileAccess.Read).Dispose());
        Assert.Contains($"record {b}: it identifies itself as record {a}", error.Message);
        Assert.Equal([1], Read(damaged, "a"));
    }

    [Fact]
    public void NoRecordExistsPastTheEndOfTheMft()
    {
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        Assert.Null(fs.GetMasterFileTable()[1_000_000]);
        Assert.Null(fs.GetFile(1_000_000));
    }

    [Fact]
    public void ARecordInUseIsNotAllocatedAgain()
    {
        using var image = VolumeWith("a", [1, 2, 3], out var index);

        // Clear the record's bit in $MFT:$BITMAP, as a bitmap that lags behind the records has it.
        var bitmap = (NonResidentAttributeRecord)ParseRecord(image, 0).GetAttribute(AttributeType.Bitmap);
        var position = (bitmap.DataRuns[0].RunOffset * Bpb(image).BytesPerCluster) + (index / 8);
        image.GetBuffer()[position] &= (byte)~(1 << (int)(index % 8));

        using (var fs = Remount(image))
        {
            var error = Assert.Throws<IOException>(() => fs.WriteAllBytes("b", [4]));
            Assert.Contains($"MFT record {index} is marked free", error.Message);

            fs.WriteAllBytes("c", [5]);
            Assert.NotEqual(index, IndexOf(fs, "c"));
            Assert.Equal([1, 2, 3], Read(fs, "a"));
        }

        using var check = NtfsTestVolume.RemountReadOnly(image);
        Assert.Equal([1, 2, 3], Read(check, "a"));
        Assert.Equal([5], Read(check, "c"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ANameWithAnImpossibleTimeCanStillBeRemoved(bool rename)
    {
        const string Old = @"d\a";
        const string New = @"d\b";
        using var image = new MemoryStream();
        long directory;
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.CreateDirectory("d");
            fs.WriteAllBytes(Old, [1]);
            directory = IndexOf(fs, "d");
        }

        // The creation time in the copy of the name that the directory index holds as its key.
        EditRecord(image, directory, record =>
        {
            var root = (ResidentAttributeRecord)record.GetAttribute(AttributeType.IndexRoot, "$I30");
            var header = new byte[4];
            root.DataBuffer.Read(IndexRoot.HeaderOffset, header, 0, header.Length);
            var key = IndexRoot.HeaderOffset + BinaryPrimitives.ReadInt32LittleEndian(header) + 0x10;
            var time = new byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(time, long.MaxValue);
            root.DataBuffer.Write(key + 0x08, time, 0, time.Length);
        });

        using (var fs = Remount(image))
        {
            if (rename)
            {
                fs.MoveFile(Old, New);
            }
            else
            {
                fs.DeleteFile(Old);
            }

            Assert.False(fs.FileExists(Old));
        }

        using var check = NtfsTestVolume.RemountReadOnly(image);
        Assert.False(check.FileExists(Old));
        Assert.Equal(rename, check.FileExists(New));
    }

    // Rewrites $MFT so that its data is described in two pieces: the first stays in record 0, the second goes to
    // an ordinary record, and an attribute list ties them together. Returns a file whose record lies in the
    // second piece. With extentInSecondPiece the list names a record that only the second piece could locate.
    private static MemoryStream VolumeWithASplitMft(bool extentInSecondPiece, out string farFile) =>
        VolumeWithASplitMft(extentInSecondPiece, FileRecordFlags.InUse, out farFile);

    private static MemoryStream VolumeWithASplitMft(bool extentInSecondPiece, FileRecordFlags carrierFlags, out string farFile, bool relocatedLowSlot = false)
    {
        var image = new MemoryStream();
        long hole;
        long relocation = 0;
        long far;
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.WriteAllBytes("first", [1]);
            hole = IndexOf(fs, "first");
            for (var i = 0; i < 40; i++)
            {
                fs.WriteAllBytes($"f{i}", [(byte)i]);
            }

            farFile = "f39";
            far = IndexOf(fs, farFile);
            fs.DeleteFile("first");
            if (relocatedLowSlot)
            {
                relocation = fs.TotalClusters - 2;
                while (fs.IsClusterInUse(relocation))
                {
                    --relocation;
                }
            }
        }

        Assert.True(hole >= 24);
        if (relocatedLowSlot)
        {
            hole = 16;
        }
        var bpb = Bpb(image);
        var mft = ParseRecord(image, 0);
        var data = (NonResidentAttributeRecord)mft.GetAttribute(AttributeType.Data, null);

        // The cluster after the one that holds the freed record starts the second piece.
        var split = (hole * bpb.MftRecordSize / bpb.BytesPerCluster) + 1;
        Assert.True(far * bpb.MftRecordSize >= split * bpb.BytesPerCluster);

        var firstRuns = new System.Collections.Generic.List<DataRun>();
        var secondRuns = new System.Collections.Generic.List<DataRun>();
        long vcn = 0, lcn = 0, firstPrevious = 0, secondPrevious = 0;
        foreach (var run in data.DataRuns)
        {
            Assert.False(run.IsSparse);
            lcn += run.RunOffset;
            var inFirst = Math.Max(0, Math.Min(split - vcn, run.RunLength));
            if (inFirst > 0)
            {
                firstRuns.Add(new DataRun(lcn - firstPrevious, inFirst, false));
                firstPrevious = lcn;
            }

            if (inFirst < run.RunLength)
            {
                secondRuns.Add(new DataRun(lcn + inFirst - secondPrevious, run.RunLength - inFirst, false));
                secondPrevious = lcn + inFirst;
            }

            vcn += run.RunLength;
        }

        Assert.NotEmpty(secondRuns);
        long Offset(long index)
        {
            // Both records written here lie in the first run.
            Assert.True((index + 1) * bpb.MftRecordSize <= firstRuns[0].RunLength * bpb.BytesPerCluster);
            return (firstRuns[0].RunOffset * bpb.BytesPerCluster) + (index * bpb.MftRecordSize);
        }

        var carrierOffset = Offset(hole);
        var baseOffset = Offset(0);
        if (relocatedLowSlot)
        {
            // Relocate the cluster holding slot 16 and leave its original bytes untouched.
            var sourceLcn = carrierOffset / bpb.BytesPerCluster;
            var bytes = image.GetBuffer();
            Array.Copy(bytes, sourceLcn * bpb.BytesPerCluster, bytes, relocation * bpb.BytesPerCluster, bpb.BytesPerCluster);
            carrierOffset = relocation * bpb.BytesPerCluster + carrierOffset % bpb.BytesPerCluster;
            Assert.Single(firstRuns);
            firstRuns[0].RunLength--;
            firstRuns.Add(new DataRun(relocation - firstRuns[0].RunOffset, 1, false));
            var allocation = (NonResidentAttributeRecord)ParseRecord(image, 6).GetAttribute(AttributeType.Data);
            var bits = allocation.DataRuns[0].RunOffset * bpb.BytesPerCluster;
            bytes[bits + sourceLcn / 8] &= (byte)~(1 << (int)(sourceLcn % 8));
            bytes[bits + relocation / 8] |= (byte)(1 << (int)(relocation % 8));
        }

        var firstPiece = new NonResidentAttributeRecord(AttributeType.Data, null, data.AttributeId, data.Flags, 0, firstRuns)
        {
            AllocatedLength = data.AllocatedLength,
            DataLength = data.DataLength,
            InitializedDataLength = data.InitializedDataLength,
        };
        var secondPiece = new NonResidentAttributeRecord(AttributeType.Data, null, 0, data.Flags, split, secondRuns);

        ushort sequence = 1;
        if (!relocatedLowSlot)
        {
            var old = ParseRecord(image, hole);
            Assert.Equal((FileRecordFlags)0, old.Flags & FileRecordFlags.InUse);
            sequence = (ushort)(old.SequenceNumber + 1);
        }
        var extension = new FileRecord(bpb.BytesPerSector, bpb.MftRecordSize, (uint)hole)
        {
            SequenceNumber = sequence,
            Flags = carrierFlags,
            BaseFile = mft.Reference,
        };
        extension.AddAttribute(secondPiece);
        var extensionBytes = new byte[bpb.MftRecordSize];
        extension.ToBytes(extensionBytes);
        extensionBytes.CopyTo(image.GetBuffer().AsSpan(checked((int)carrierOffset)));

        mft.Attributes[mft.Attributes.IndexOf(data)] = firstPiece;
        var list = new AttributeList();
        foreach (var attribute in mft.Attributes)
        {
            list.Add(AttributeListRecord.FromAttribute(attribute, mft.Reference));
        }

        // A record in the second piece cannot be found before that piece has been described.
        list.Add(AttributeListRecord.FromAttribute(secondPiece,
            extentInSecondPiece ? new FileRecordReference(far, 0) : extension.Reference));
        var listBytes = new byte[list.Size];
        list.WriteTo(listBytes);
        var listId = mft.CreateAttribute(AttributeType.AttributeList, null, false, AttributeFlags.None);
        ((ResidentAttributeRecord)mft.GetAttribute(listId)).DataBuffer.Write(0, listBytes);

        var mftBytes = new byte[bpb.MftRecordSize];
        mft.ToBytes(mftBytes);
        mftBytes.CopyTo(image.GetBuffer().AsSpan(checked((int)baseOffset)));
        mftBytes.CopyTo(image.GetBuffer().AsSpan(checked((int)(bpb.MftMirrorCluster * bpb.BytesPerCluster))));

        // The record that carries the second piece is in use.
        var bitmap = (NonResidentAttributeRecord)mft.GetAttribute(AttributeType.Bitmap, null);
        image.GetBuffer()[checked((int)((bitmap.DataRuns[0].RunOffset * bpb.BytesPerCluster) + (hole / 8)))] |= (byte)(1 << (int)(hole % 8));
        return image;
    }

    [Fact]
    public void BootstrapReadsLowCarrierThroughItsActualMapping()
    {
        using var image = VolumeWithASplitMft(false, FileRecordFlags.InUse, out var farFile, relocatedLowSlot: true);
        using var fs = NtfsTestVolume.RemountReadOnly(image);
        Assert.Equal([39], fs.ReadAllBytes(farFile));
    }

    [Theory]
    [InlineData("overlap")]
    [InlineData("volume")]
    [InlineData("overflow")]
    [InlineData("coverage")]
    [InlineData("sparse")]
    [InlineData("length")]
    [InlineData("base")]
    public void BootstrapRejectsContradictoryInitialMapping(string condition)
    {
        const int cluster = 512;
        using var disk = new MemoryStream(new byte[16 * cluster]);
        var bpb = new BiosParameterBlock { BytesPerSector = cluster, SectorsPerCluster = 1,
            RawMftRecordSize = 2, MftCluster = 4, TotalSectors64 = 16 };
        using var mft = new MasterFileTable(new NtfsContext { BiosParameterBlock = bpb, RawStream = disk });
        var root = new FileRecord(cluster, 1024, 0) { SequenceNumber = 1, Flags = FileRecordFlags.InUse };
        var data = new NonResidentAttributeRecord(AttributeType.Data, null, 0, AttributeFlags.None, 0,
            [new DataRun(4, 2, false), new DataRun(4, 2, false)])
        {
            AllocatedLength = 2048, DataLength = 2048, InitializedDataLength = 2048,
        };
        root.AddAttribute(data);
        switch (condition)
        {
            case "overlap":
                data.DataRuns[1].RunOffset = 1;
                break;
            case "volume":
                data.DataRuns[1].RunOffset = 11;
                break;
            case "overflow":
                data.DataRuns[1].RunOffset = long.MaxValue;
                break;
            case "coverage":
                --data.LastVcn;
                break;
            case "sparse":
                data.Flags = AttributeFlags.Sparse;
                break;
            case "length":
                ++data.InitializedDataLength;
                break;
            case "base":
                root.BaseFile = new FileRecordReference(0, 1);
                break;
        }
        Assert.Throws<IOException>(() => mft.StartBootstrap(root));
        Assert.Equal(0, disk.Position);
    }

    [Fact]
    public void BootstrapAssemblesAFileRecordAcrossDataExtents()
    {
        const int cluster = 512;
        using var disk = new MemoryStream(new byte[16 * cluster]);
        var bpb = new BiosParameterBlock { BytesPerSector = cluster, SectorsPerCluster = 1,
            RawMftRecordSize = 2, MftCluster = 4, TotalSectors64 = 16 };
        var context = new NtfsContext { BiosParameterBlock = bpb, RawStream = disk, Options = new NtfsOptions() };
        using var mft = new MasterFileTable(context);
        var root = new FileRecord(cluster, 1024, 0) { SequenceNumber = 1, Flags = FileRecordFlags.InUse };
        var primary = new NonResidentAttributeRecord(AttributeType.Data, null, 0, AttributeFlags.None, 0, [new DataRun(4, 3, false)])
        {
            AllocatedLength = 2048, DataLength = 2048, InitializedDataLength = 2048,
        };
        var secondary = new NonResidentAttributeRecord(AttributeType.Data, null, 0, AttributeFlags.None, 3, [new DataRun(10, 1, false)]);
        root.AddAttribute(primary);
        root.AddAttribute(secondary);
        var list = new AttributeList();
        list.Add(AttributeListRecord.FromAttribute(primary, root.Reference));
        list.Add(AttributeListRecord.FromAttribute(secondary, root.Reference));

        var next = new FileRecord(cluster, 1024, 1) { SequenceNumber = 29, Flags = FileRecordFlags.InUse };
        var id = next.CreateAttribute(AttributeType.Data, null, false, AttributeFlags.None);
        var value = Enumerable.Repeat((byte)0xBC, 700).ToArray();
        ((ResidentAttributeRecord)next.GetAttribute(id)).DataBuffer.Write(0, value);
        var bytes = new byte[1024];
        next.ToBytes(bytes);
        disk.Position = 6 * cluster;
        disk.Write(bytes, 0, cluster);
        disk.Position = 10 * cluster;
        disk.Write(bytes, cluster, cluster);
        mft.StartBootstrap(root);
        Assert.Null(mft.GetRecord(1, false));
        mft.ResolveBootstrapExtents(root, list);
        var actual = mft.GetRecord(1, false);
        Assert.Equal(29, actual.SequenceNumber);
        var read = new byte[value.Length];
        Assert.Equal(value.Length, ((ResidentAttributeRecord)actual.GetAttribute(id)).DataBuffer.Read(0, read));
        Assert.Equal(value, read);
    }

    [Theory]
    [InlineData("sequence")]
    [InlineData("owner")]
    [InlineData("type")]
    [InlineData("name")]
    [InlineData("id")]
    [InlineData("vcn")]
    public void ListedMftExtentMustMatchEveryPartOfItsIdentity(string mismatch)
    {
        var root = new FileRecord(512, 1024, 0) { SequenceNumber = 1, Flags = FileRecordFlags.InUse };
        var carrier = new FileRecord(512, 1024, 16) { SequenceNumber = 2, Flags = FileRecordFlags.InUse, BaseFile = root.Reference };
        var data = new NonResidentAttributeRecord(AttributeType.Data, null, 0, AttributeFlags.None, 8, [new DataRun(32, 4, false)]);
        carrier.AddAttribute(data);
        var entry = AttributeListRecord.FromAttribute(data, carrier.Reference);
        Assert.Same(data, MasterFileTable.ValidateListedRecord(root, carrier, entry));
        switch (mismatch)
        {
            case "sequence":
                entry.BaseFileReference = new FileRecordReference(16, 1);
                break;
            case "owner":
                carrier.BaseFile = default;
                break;
            case "type":
                entry.Type = AttributeType.Bitmap;
                break;
            case "name":
                entry.Name = "other";
                break;
            case "id":
                ++entry.AttributeId;
                break;
            case "vcn":
                ++entry.StartVcn;
                break;
        }
        Assert.Throws<IOException>(() => MasterFileTable.ValidateListedRecord(root, carrier, entry));
    }

    [Fact]
    public void APieceOfTheMftDescribedInAnOrdinaryRecordIsRead()
    {
        using var image = VolumeWithASplitMft(extentInSecondPiece: false, out var farFile);

        using (var fs = NtfsTestVolume.RemountReadOnly(image))
        {
            Assert.Equal([39], Read(fs, farFile));
            for (var i = 0; i < 40; i++)
            {
                Assert.Equal([(byte)i], Read(fs, $"f{i}"));
            }
        }

        // The table still grows and takes new files with its data described this way.
        using (var fs = Remount(image))
        {
            for (var i = 0; i < 200; i++)
            {
                fs.WriteAllBytes($"g{i}", [(byte)i]);
            }
        }

        using var check = NtfsTestVolume.RemountReadOnly(image);
        Assert.Equal([39], Read(check, farFile));
        Assert.Equal([199], Read(check, "g199"));
    }

    [Fact]
    public void APieceOfTheMftInARecordThatIsNotInUseIsRefused()
    {
        using var image = VolumeWithASplitMft(extentInSecondPiece: false, FileRecordFlags.None, out _);
        image.Position = 0;
        var e = Assert.ThrowsAny<IOException>(() => new NtfsFileSystem(image).Dispose());
        Assert.Contains("not a record of $MFT", e.Message);
    }

    [Fact]
    public void APieceOfTheMftThatCannotBeFoundIsRefused()
    {
        using var image = VolumeWithASplitMft(extentInSecondPiece: true, out _);
        image.Position = 0;
        var e = Assert.ThrowsAny<IOException>(() => new NtfsFileSystem(image).Dispose());
        Assert.Contains("$MFT", e.Message);
    }
}
