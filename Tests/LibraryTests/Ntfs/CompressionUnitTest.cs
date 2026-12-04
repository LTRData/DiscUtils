using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DiscUtils.Compression;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class CompressionUnitTest
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DetachedResidentRecordExposesReadOnlyContent(bool extension)
    {
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        var context = fs.GetFile(0).Context;
        var record = new FileRecord(512, 1024, 42, context.State);
        if (extension)
        {
            record.Flags = FileRecordFlags.InUse;
            record.BaseFile = new FileRecordReference(41, 1);
        }

        var id = record.CreateAttribute(AttributeType.Data, null, false, AttributeFlags.None);
        var resident = (ResidentAttributeRecord)record.GetAttribute(id);
        byte[] expected = [17, 29];
        resident.DataBuffer.Write(0, expected, 0, expected.Length);
        var entry = new DiscUtils.Ntfs.Internals.MasterFileTableEntry(context, record);
        var locator = entry.EnumerateAttributes(AttributeType.Data).Single();
        foreach (var buffer in new[] { entry.GetRawBuffer(locator), locator.Content, entry.Attributes.Single().Content })
        {
            Assert.False(buffer.CanWrite);
            Assert.Throws<IOException>(() => buffer.Write(0, new byte[1], 0, 1));
            Assert.Equal(expected, buffer.ReadAll());
        }
        Assert.Throws<IOException>(() => entry.Open(locator, FileAccess.ReadWrite));
        using var stream = entry.Open(locator, FileAccess.Read);
        Assert.False(stream.CanWrite);
        Assert.Equal(17, stream.ReadByte());
    }

    [Fact]
    public void InspectionBufferIsInvalidatedByConversion()
    {
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        var content = new byte[16 * 4096];
        new Random(23).NextBytes(content);
        fs.WriteAllBytes("sample", content);
        var entry = fs.GetMasterFileTable()[fs.GetFileId("sample") & 0x0000FFFFFFFFFFFFL];
        var locator = entry.EnumerateAttributes(AttributeType.Data).Single();
        var original = entry.GetRawBuffer(locator);
        fs.SetAttributes("sample", fs.GetAttributes("sample") | FileAttributes.Compressed);
        Assert.False(original.CanWrite);
        Assert.Throws<IOException>(() => original.Write(0, content, 0, 1));
        var current = entry.GetRawBuffer(locator);
        var read = new byte[content.Length];
        Assert.Equal(read.Length, current.Read(0, read, 0, read.Length));
        Assert.Equal(content, read);
    }

    [Fact]
    public void ConversionPublishesCompressedHeadersInEveryExtent()
    {
        const int cluster = 4096;
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        using var target = fs.OpenFile("target", FileMode.Create);
        using var donor = fs.OpenFile("donor", FileMode.Create);
        var block = new byte[cluster];
        new Random(73).NextBytes(block);
        for (var i = 0; i < 1120; ++i)
        {
            donor.Write(block, 0, block.Length);
        }
        donor.Flush();
        fs.SetAttributes("donor", fs.GetAttributes("donor") | FileAttributes.SparseFile);
        using var filler = fs.OpenFile("filler", FileMode.Create);
        filler.SetLength(fs.AvailableSpace - 48L * cluster);
        filler.Flush();
        for (var i = 0; i < 1120; i += 2)
        {
            donor.Position = (long)i * cluster;
            donor.Clear(cluster);
        }
        donor.Flush();
        for (var i = 0; i < 470; ++i)
        {
            target.Write(block, 0, block.Length);
        }
        target.Flush();

        fs.SetAttributes("target", fs.GetAttributes("target") | FileAttributes.Compressed);
        using var reopened = NtfsTestVolume.RemountReadOnly(image);
        var file = reopened.GetFile(reopened.GetDirectoryEntry("target")!.Value.Reference);
        var records = file.GetAttribute(AttributeType.Data, null).Records;
        Assert.True(records.Count > 1);
        Assert.All(records, record =>
        {
            Assert.Equal(AttributeFlags.Compressed, record.Flags);
            Assert.Equal(16, ((NonResidentAttributeRecord)record).CompressionUnitSize);
        });
        Assert.Equal(Enumerable.Range(0, 470).SelectMany(_ => block), reopened.ReadAllBytes("target"));
    }

    [Fact]
    public void PreparedCompressedUnitClearsTheStoredClusterPadding()
    {
        using var image = new SparseMemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        var context = fs.GetFile(0).Context;
        int cluster = (int)fs.ClusterSize;
        var logical = Enumerable.Repeat((byte)73, 16 * cluster).ToArray();
        var reference = new byte[logical.Length];
        context.Options.Compressor.BlockSize = cluster;
        Assert.Equal(DiscUtils.Compression.CompressionResult.Compressed,
            context.Options.Compressor.TryCompress(logical, reference, out int encoded));
        Assert.InRange(encoded, 1, cluster - 1);

        var destination = Enumerable.Repeat((byte)0xab, logical.Length).ToArray();
        Assert.Equal(1, CompressedClusterStream.PrepareUnit(context, logical, destination));
        Assert.Equal(reference.Take(encoded), destination.Take(encoded));
        Assert.All(destination.Skip(encoded).Take(cluster - encoded), b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task IndependentMountsKeepTheirOwnCompressorSettings()
    {
        using var firstImage = new SparseMemoryStream();
        using var secondImage = new SparseMemoryStream();
        using var first = NtfsTestVolume.Format(firstImage);
        using var second = NtfsTestVolume.Format(secondImage);
        var builtIn = Assert.IsType<LZNT1>(first.NtfsOptions.Compressor);
        builtIn.BlockSize = 1024;
        Assert.Equal(4096, second.NtfsOptions.Compressor.BlockSize);
        var custom = new RecordingCompressor();
        second.NtfsOptions.Compressor = custom;

        static void WriteUnit(NtfsFileSystem fs, byte fill)
        {
            var data = Enumerable.Repeat(fill, (int)fs.ClusterSize * 16).ToArray();
            CreateCompressed(fs, data.Length);
            using (var stream = fs.OpenFile("file", FileMode.Open, FileAccess.Write))
                stream.Write(data, 0, data.Length);
        }

        await Task.WhenAll(Task.Run(() => WriteUnit(first, 65)), Task.Run(() => WriteUnit(second, 66)));
        Assert.Equal(1024, builtIn.BlockSize);
        Assert.Equal((int)second.ClusterSize, custom.SizeDuringCompression);
        using var firstReader = new NtfsFileSystem(firstImage);
        using var secondReader = new NtfsFileSystem(secondImage);
        Assert.Equal(Enumerable.Repeat((byte)65, (int)first.ClusterSize * 16), firstReader.ReadAllBytes("file"));
        Assert.Equal(Enumerable.Repeat((byte)66, (int)second.ClusterSize * 16), secondReader.ReadAllBytes("file"));
    }

    [Theory]
    [InlineData(512)]
    [InlineData(1024)]
    public void SmallClusterGeometryUsesStandardChunksAndConfiguresExternalCodecs(int clusterSize)
    {
        var context = new NtfsContext
        {
            BiosParameterBlock = new BiosParameterBlock { BytesPerSector = 512, SectorsPerCluster = clusterSize / 512 },
            Options = new NtfsOptions()
        };
        var data = Enumerable.Repeat((byte)99, 16 * clusterSize).ToArray();
        var expected = new byte[data.Length];
        Assert.Equal(CompressionResult.Compressed, LZNT1.TryCompressBlock(data, expected, out int length));
        var physical = new byte[data.Length];
        Assert.Equal(1, CompressedClusterStream.PrepareUnit(context, data, physical));
        Assert.Equal(expected.Take(length), physical.Take(length));
        var custom = new RecordingCompressor();
        context.Options.Compressor = custom;
        Assert.Equal(1, CompressedClusterStream.PrepareUnit(context, data, physical));
        Assert.Equal(clusterSize, custom.SizeDuringCompression);
    }

    private sealed class RecordingCompressor : IBlockCompressor
    {
        public int BlockSize { get; set; }
        public int SizeDuringCompression { get; private set; }

        public CompressionResult TryCompress(ReadOnlySpan<byte> source, Span<byte> compressed, out int compressedLength)
        {
            SizeDuringCompression = BlockSize;
            return LZNT1.TryCompressBlock(source, compressed, out compressedLength);
        }

        public bool TryDecompress(ReadOnlySpan<byte> source, Span<byte> decompressed, out int decompressedSize)
            => LZNT1.TryDecompressBlock(source, decompressed, out decompressedSize);
    }

    private static void CreateCompressed(NtfsFileSystem fs, int length)
    {
        using var stream = fs.OpenFile("file", FileMode.CreateNew, FileAccess.ReadWrite,
            new NewFileOptions(true, false, null));
        stream.SetLength(length);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(0, 4)]
    [InlineData(1, 4)]
    [InlineData(2, 4)]
    public async Task WritesCurrentUnit(int overload, int units)
    {
        using var image = new SparseMemoryStream();
        byte[] expected;
        using (var fs = NtfsTestVolume.Format(image))
        {
            int unit = (int)fs.ClusterSize * 16;
            expected = Enumerable.Repeat((byte)41, unit * units).ToArray();
            if (units == 4)
            {
                var noise = new byte[unit];
                new Random(313).NextBytes(noise);
                noise.CopyTo(expected, unit);
                Array.Clear(expected, 2 * unit, unit);
                for (int i = 3 * unit; i < expected.Length; i++)
                    expected[i] = 92;
            }

            var source = new byte[expected.Length + 7];
            expected.CopyTo(source, 7);
            CreateCompressed(fs, expected.Length);
            using var stream = NtfsTestVolume.OpenData(fs, "file", out var buffer);
            switch (overload)
            {
                case 0: buffer.Write(0, source, 7, expected.Length); break;
                case 1: buffer.Write(0, source.AsSpan(7)); break;
                case 2: await buffer.WriteAsync(0, source.AsMemory(7), default); break;
            }
        }

        using var reopened = new NtfsFileSystem(image);
        Assert.Equal(expected, reopened.ReadAllBytes("file"));
        Assert.Equal(units == 1 ? 1 : 18, reopened.GetAllocatedClustersCount("file"));
    }

    [Fact]
    public async Task ColdAsyncReadOfWindowsCompressedAttribute()
    {
        using var image = Journal.NtfsJournalWindowsSampleTest.LoadVolume("x4k-a");
        NtfsJournal.Replay(image);

        IBuffer GetWindowsData(NtfsFileSystem fs)
        {
            const string path = "w1/d015/f00183_xxxxxxxxxxxxxxxxxxxxx.dat";
            var entry = fs.GetMasterFileTable()[fs.GetFileId(path) & 0x0000ffffffffffffL];
            var data = entry.EnumerateAttributes(AttributeType.Data).Single(a => string.IsNullOrEmpty(a.Name));
            Assert.True((data.Flags & AttributeFlags.Compressed) != 0);
            return entry.GetRawBuffer(data);
        }

        byte[] expected;
        using (var fs = new NtfsFileSystem(image))
        {
            var data = GetWindowsData(fs);
            expected = new byte[data.Capacity];
            Assert.Equal(23566, expected.Length);
            Assert.Equal(expected.Length, data.Read(0, expected, 0, expected.Length));
        }

        using var reopened = new NtfsFileSystem(image);
        var cold = GetWindowsData(reopened);
        int offset = (int)reopened.ClusterSize + 1;
        var actual = new byte[expected.Length];
        Assert.Equal(actual.Length - offset, await cold.ReadAsync(offset, actual.AsMemory(offset), default));
        Assert.Equal(offset, await cold.ReadAsync(0, actual.AsMemory(0, offset), default));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CachedUnitReflectsDirectChanges(bool asyncIo, bool clear)
    {
        using var image = new SparseMemoryStream();
        byte[] expected;
        using (var fs = NtfsTestVolume.Format(image))
        {
            int unit = (int)fs.ClusterSize * 16;
            expected = Enumerable.Repeat(clear ? (byte)0 : (byte)97, unit).ToArray();
            CreateCompressed(fs, unit);
            using var stream = NtfsTestVolume.OpenData(fs, "file", out var buffer);
            var original = Enumerable.Repeat((byte)42, unit).ToArray();
            buffer.Write(0, original, 0, unit);
            var actual = new byte[unit];
            Assert.Equal(unit, buffer.Read(0, actual, 0, unit));
            Assert.Equal(original, actual);

            if (clear && asyncIo)
                await buffer.ClearAsync(0, unit, default);
            else if (clear)
                buffer.Clear(0, unit);
            else if (asyncIo)
                await buffer.WriteAsync(0, expected, default);
            else
                buffer.Write(0, expected.AsSpan());

            Assert.Equal(unit, buffer.Read(0, actual, 0, unit));
            Assert.Equal(expected, actual);
            expected[7] = 123;
            buffer.Write(7, expected, 7, 1);
        }

        using var reopened = new NtfsFileSystem(image);
        Assert.Equal(expected, reopened.ReadAllBytes("file"));
    }

    [Fact]
    public void RemovedUnitIsColdAfterExpansion()
    {
        using var image = new SparseMemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        int unit = (int)fs.ClusterSize * 16;
        CreateCompressed(fs, 2 * unit);
        using var stream = NtfsTestVolume.OpenData(fs, "file", out var buffer);
        var data = Enumerable.Repeat((byte)84, 2 * unit).ToArray();
        buffer.Write(0, data, 0, data.Length);
        Assert.Equal(1, buffer.Read(unit, data, 0, 1));
        buffer.SetCapacity(unit);
        buffer.SetCapacity(unit * 2);
        // Inspect the unit directly, before the file stream masks uninitialized bytes.
        Assert.Equal(unit, buffer.Read(unit, data, 0, unit));
        Assert.Equal(new byte[unit], data.Take(unit));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ClearCrossesUnitBoundaries(bool asyncIo, bool partialEnds)
    {
        using var image = new SparseMemoryStream();
        byte[] expected;
        using (var fs = NtfsTestVolume.Format(image))
        {
            int cluster = (int)fs.ClusterSize;
            int unit = cluster * 16;
            expected = Enumerable.Range(0, 4 * unit).Select(i => (byte)(21 + i / unit)).ToArray();
            CreateCompressed(fs, expected.Length);
            using var stream = NtfsTestVolume.OpenData(fs, "file", out var buffer);
            buffer.Write(0, expected, 0, expected.Length);

            var actual = new byte[expected.Length];
            Assert.Equal(1, buffer.Read(2 * unit, actual, 0, 1));
            int start = partialEnds ? cluster : unit;
            int count = expected.Length - 2 * start;
            if (asyncIo)
                await buffer.ClearAsync(start, count, default);
            else
                buffer.Clear(start, count);
            Array.Clear(expected, start, count);
            Assert.Equal(actual.Length, buffer.Read(0, actual, 0, actual.Length));
            Assert.Equal(expected, actual);
        }

        using var reopened = new NtfsFileSystem(image);
        Assert.Equal(expected, reopened.ReadAllBytes("file"));
        Assert.Equal(2, reopened.GetAllocatedClustersCount("file"));
    }

    [Theory]
    [InlineData("raw", false)]
    [InlineData("raw", true)]
    [InlineData("compressed", false)]
    [InlineData("compressed", true)]
    [InlineData("sparse", false)]
    [InlineData("sparse", true)]
    public void TruncateAndExpandRetainsUnitContents(string storage, bool boundary)
    {
        using var image = new SparseMemoryStream();
        byte[] expected;
        int retained;
        using (var fs = NtfsTestVolume.Format(image))
        {
            int unit = (int)fs.ClusterSize * 16;
            expected = new byte[2 * unit];
            new Random(313).NextBytes(expected);
            if (storage != "raw")
            {
                for (int i = 0; i < unit; i++)
                    expected[i] = storage == "sparse" ? (byte)0 : (byte)45;
            }

            retained = boundary ? unit : unit / 2 - 7;
            CreateCompressed(fs, expected.Length);
            using var stream = fs.OpenFile("file", FileMode.Open);
            stream.Write(expected, 0, expected.Length);
            stream.SetLength(retained);
        }

        using (var fs = new NtfsFileSystem(image))
        {
            Assert.Equal(expected.Take(retained), fs.ReadAllBytes("file"));
            using var stream = fs.OpenFile("file", FileMode.Open);
            stream.SetLength(expected.Length);
            Array.Clear(expected, retained, expected.Length - retained);
            Assert.Equal(expected, fs.ReadAllBytes("file"));
            stream.Position = expected.Length - 1;
            stream.WriteByte(101);
            expected[expected.Length - 1] = 101;
        }

        using var reopened = new NtfsFileSystem(image);
        Assert.Equal(expected, reopened.ReadAllBytes("file"));
    }

    [Fact]
    public void CompressedExtentsDescribeLogicalUnitsAndClipAtEof()
    {
        using var image = new SparseMemoryStream();
        int unit;
        void Verify(NtfsFileSystem fs, int unitSize)
        {
            using var stream = fs.OpenFile("file", FileMode.Open, FileAccess.Read);
            Assert.Equal(new[] { new StreamExtent(unitSize, unitSize), new StreamExtent(3L * unitSize, 17) }, stream.Extents);
            Assert.Equal(new[] { new StreamExtent(2L * unitSize - 5, 5), new StreamExtent(3L * unitSize, 9) },
                stream.GetExtentsInRange(2L * unitSize - 5, unitSize + 14));
            Assert.Equal(2, fs.GetAllocatedClustersCount("file"));
        }
        using (var fs = NtfsTestVolume.Format(image))
        {
            unit = (int)fs.ClusterSize * 16;
            CreateCompressed(fs, 3 * unit + 17);
            using (var stream = fs.OpenFile("file", FileMode.Open))
            {
                stream.Position = unit;
                stream.WriteByte(91);
                stream.Position = 3 * unit;
                stream.WriteByte(73);
            }
            Verify(fs, unit);
        }
        using var cold = new NtfsFileSystem(image);
        Verify(cold, unit);
    }
}
