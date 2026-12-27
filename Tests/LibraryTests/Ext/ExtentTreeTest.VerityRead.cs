using DiscUtils.Ext;
using DiscUtils.Vfs;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace LibraryTests.Ext;

public partial class ExtentTreeTest
{
    private const int VerityBlock = 4096;
    private const int VerityData = 10 * VerityBlock;
    private const int VerityTree = 18 * VerityBlock;
    private const int VerityHeader = 19 * VerityBlock;
    private const int VerityRoot = (5 * VerityBlock) + (10 * 256) + 40;

    // Independent encoder for at most two levels packed into one filesystem block.
    // The logical data pattern and fixed OpenSSL roots below also cover partial units.
    private static byte[] MerkleImage(int size = 16385, int algorithm = 2, int saltSize = 1,
        int unitLog = 10, int blockLog = 12, bool zeros = false)
    {
        var blockSize = 1 << blockLog;
        var unit = 1 << unitLog;
        var width = algorithm * 32;
        var image = ResizeTestBlocks(CreateImage(), blockSize);
        Write32(image, Block, blockSize / 256);
        Write32(image, Block + 40, blockSize / 256);
        Write32(image, Block + 24, blockLog - 10);
        Write32(image, Block + 28, blockLog - 10);
        Write32(image, Block + 100, 0x8000);
        var inode = (5 * blockSize) + (10 * 256);
        Write32(image, inode + 4, size);
        Write32(image, inode + 32, 0x180000);
        var tree = 18 * blockSize;
        var header = 19 * blockSize;
        var data = 10 * blockSize;
        var first = ((size + 65535) / 65536) * 65536 / blockSize;
        Header(image, inode + 40, 0, 3, 4);
        Leaf(image, inode + 52, 0, 10);
        Write16(image, inode + 56, (size + blockSize - 1) / blockSize);
        Leaf(image, inode + 64, first, 18);
        Leaf(image, inode + 76, first + 1, 19);
        image[header] = 1;
        image[header + 1] = (byte)algorithm;
        image[header + 2] = (byte)unitLog;
        image[header + 3] = (byte)saltSize;
        Write32(image, header + 8, size);
        Write32(image, header + blockSize - 4, 256);
        var prefix = saltSize == 0 ? 0 : width * 2;
        var input = new byte[prefix + unit];
        for (var i = 0; i < saltSize; i++)
        {
            image[header + 80 + i] = input[i] = (byte)(i + 1);
        }

        if (!zeros)
        {
            for (var i = 0; i < size; i++)
            {
                image[data + i] = (byte)(i % 251);
            }
        }

        using HashAlgorithm hash = algorithm == 1 ? SHA256.Create() : SHA512.Create();
        byte[] Digest(int address)
        {
            Array.Copy(image, address, input, prefix, unit);
            return hash.ComputeHash(input);
        }

        var leaves = (size + unit - 1) / unit;
        var bottom = leaves * width > unit ? tree + unit : tree;
        for (var i = 0; i < leaves; i++)
        {
            Digest(data + (i * unit)).CopyTo(image, bottom + (i * width));
        }

        if (bottom != tree)
        {
            Digest(bottom).CopyTo(image, tree);
            Digest(bottom + unit).CopyTo(image, tree + width);
        }

        Digest(tree).CopyTo(image, header + 16);
        return image;
    }

    [Theory]
    [InlineData(16385, 2, 1, 10, 12, "56f37f56cd4dc1a572bde4d846a97e64383231f2dfa2ccc71852786becb91b58ee10aaac8505dc5ac9d2dddeeefd165a95fc512fff7f5d67b1fd85ee43f40277")]
    [InlineData(4097, 2, 32, 12, 12, "2d55187b7fc9dc03e574dfc0ee5bc00b42a6314b6ca32b420704d8c3287c495967225bbd7299e227233163d94568c18e5a3d9b3e97797e6b8d399a64a46691aa")]
    [InlineData(32768, 1, 17, 10, 12, "cb931ac897b2c026fde81711113a69f336d5cc260b0b44684e731c3fbf0a2bc0")]
    [InlineData(65537, 1, 0, 16, 16, "33d4ef61c746f78558b0b79d67f7f2eb0adcc89589fcc578b4fba9e0c66af0d6")]
    public async Task VerityStoredVectors(int size, int algorithm, int saltSize, int unitLog, int blockLog, string root)
    {
        var image = MerkleImage(size, algorithm, saltSize, unitLog, blockLog);
        var blockSize = 1 << blockLog;
        Assert.Equal(root, BitConverter.ToString(image, (19 * blockSize) + 16, algorithm * 32).Replace("-", ""), true);
        using var fs = new ExtFileSystem(new MemoryStream(image, false));
        await CheckReads(fs, 0, size + 1, image.AsSpan(10 * blockSize, size).ToArray());
        using var file = fs.OpenRawFile(["tree"u8.ToArray()]);
        file.Position = size - 1;
        Assert.Equal((size - 1) % 251, file.ReadByte());
        Assert.Equal(-1, file.ReadByte());
    }

    [Theory]
    [InlineData(VerityHeader + 16, true)]
    [InlineData(VerityHeader + 80, true)]
    [InlineData(VerityTree + 900, true)]
    [InlineData(VerityTree + Block + 64, false)]
    [InlineData(VerityTree + (2 * Block) - 1, false)]
    public async Task VerityChecksCompleteVisitedHashBlocks(int damage, bool shared)
    {
        var image = MerkleImage();
        image[damage] ^= 1;
        using var fs = new ExtFileSystem(new MemoryStream(image, false));
        using var file = fs.OpenRawFile(["tree"u8.ToArray()]);
        var bytes = new byte[] { 5, 6, 7 };
        var error = Assert.Throws<IOException>(() => file.Read(bytes, 1, 1));
        Assert.Contains(shared ? "level 1" : "level 0", error.Message);
        Assert.Equal(0, file.Position);
        Assert.Equal(new byte[] { 5, 6, 7 }, bytes);
        file.Position = 16384;
        if (shared)
        {
            await Assert.ThrowsAsync<IOException>(() => file.ReadAsync(bytes, 1, 1));
        }
        else
        {
            Assert.Equal(1, await file.ReadAsync(bytes, 1, 1));
            Assert.Equal(16384 % 251, bytes[1]);
        }

        file.Position = 0;
        Assert.Equal(error.Message, Assert.Throws<IOException>(() => file.ReadByte()).Message);
        Assert.Equal(16385, Assert.Single(file.Extents).Length);
        Assert.Equal(16385, Assert.Single(fs.PathToExtents("tree")).Length);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(63)]
    [InlineData(900)]
    public void VeritySecondLeafIsLazy(int offset)
    {
        var image = MerkleImage();
        image[VerityTree + (2 * Block) + offset] ^= 1;
        using var source = new TracedImage(image);
        using var fs = new ExtFileSystem(source);
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        source.Visited.Clear();
        Assert.Equal(0, file.ReadByte());
        Assert.DoesNotContain((VerityTree / Block) + 2, source.Visited);
        file.Position = 16384;
        Assert.Contains("level 0", Assert.Throws<IOException>(() => file.ReadByte()).Message);
        file.Position = 1;
        Assert.Equal(1, file.ReadByte());
    }

    [Fact]
    public async Task VerityNeverPublishesFailingUnit()
    {
        var image = MerkleImage();
        image[VerityData + (2 * Block) - 1] ^= 1;
        Write32(image, (DirectoryBlock * VerityBlock) + 12, 11);
        Write16(image, VerityRoot - 40 + 26, 2);
        using var fs = new ExtFileSystem(new MemoryStream(image, false));
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        using var alias = fs.OpenRawFile(["ok"u8.ToArray()]);
        var bytes = new byte[5];
        var expected = new byte[] { 0xCC, (Block - 1) % 251, 0xCC, 0xCC, 0xCC };
        void Reset()
        {
            bytes.AsSpan().Fill(0xCC);
            file.Position = Block - 1;
        }

        void Check()
        {
            Assert.Equal(Block - 1, file.Position);
            Assert.Equal(expected, bytes);
        }

        Reset();
        Assert.Contains("data digest", Assert.Throws<IOException>(() => file.Read(bytes, 1, 3)).Message);
        Check();
        Reset();
        await Assert.ThrowsAsync<IOException>(() => file.ReadAsync(bytes, 1, 3));
        Check();
#if NETCOREAPP
        Reset();
        Assert.Throws<IOException>(() => file.Read(bytes.AsSpan(1, 3)));
        Check();
        Reset();
        await Assert.ThrowsAsync<IOException>(() => file.ReadAsync(bytes.AsMemory(1, 3)).AsTask());
        Check();
#endif
        alias.Position = Block;
        Assert.Equal(0, alias.Read(bytes, 0, 0));
        Assert.Throws<IOException>(() => alias.ReadByte());
        alias.Position = 2 * Block;
        Assert.Equal((2 * Block) % 251, alias.ReadByte());
        file.Position = 0;
        using var copy = new MemoryStream();
        Assert.Throws<IOException>(() => file.CopyTo(copy, Block));
        Assert.Equal(Block, copy.Length);
        Assert.Equal(Block, file.Position);
        await Assert.ThrowsAsync<IOException>(() => file.CopyToAsync(copy, Block));
        Assert.Equal(Block, copy.Length);
        file.Position = long.MaxValue;
        Assert.Equal(-1, file.ReadByte());
    }

    [Theory]
    [InlineData(18432, 18432)]
    [InlineData(18432, 19456)]
    [InlineData(18432, 20479)]
    [InlineData(18433, 18433)]
    [InlineData(18433, 19455)]
    public async Task VerityChecksStoragePastEofOnlyInLastFileSystemBlock(int size, int damage)
    {
        var image = MerkleImage(size);
        image[VerityData + damage] = 1;
        using var fs = new ExtFileSystem(new MemoryStream(image, false));
        using var file = fs.OpenRawFile(["tree"u8.ToArray()]);
        file.Position = 16383;
        Assert.Equal(16383 % 251, file.ReadByte());
        var bytes = new byte[] { 77 };
        var error = await Assert.ThrowsAsync<IOException>(() => file.ReadAsync(bytes, 0, 1));
        Assert.Contains("padding after EOF", error.Message);
        Assert.Equal(77, bytes[0]);
        Assert.Equal(16384, file.Position);
        file.Position = size - 1;
        Assert.Throws<IOException>(() => file.ReadByte());
        file.Position = size;
        Assert.Equal(-1, file.ReadByte());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task VerityRequiresActualTreeStorageEvenForLogicalZeros(bool unwritten, bool missingTree)
    {
        var image = MerkleImage(zeros: true);
        image[VerityData] = 1;
        image[VerityData + 18000] = 1;
        if (unwritten)
        {
            Write16(image, VerityRoot + 16, 0x8005);
        }
        else
        {
            Header(image, VerityRoot, 0, 2, 4);
            Leaf(image, VerityRoot + 12, 16, 18);
            Leaf(image, VerityRoot + 24, 17, 19);
        }

        if (missingTree)
        {
            Write16(image, VerityRoot + (unwritten ? 28 : 16), 0x8001);
        }

        using var fs = new ExtFileSystem(new MemoryStream(image, false));
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        Assert.Empty(file.Extents);
        if (missingTree)
        {
            Assert.Contains("tree storage", Assert.Throws<IOException>(() => file.ReadByte()).Message);
        }
        else
        {
            await CheckReads(fs, 0, 16385, new byte[16385]);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(1023)]
    public void VeritySingleUnitUsesRootDirectly(int damage)
    {
        var image = VerityImage();
        image[(Data * Block) + damage] ^= 1;
        using var fs = new ExtFileSystem(new MemoryStream(image, false));
        using var file = fs.OpenRawFile(["tree"u8.ToArray()]);
        Assert.Equal(Block, file.Length);
        Assert.Contains("data digest", Assert.Throws<IOException>(() => file.ReadByte()).Message);
        Assert.Equal(0, file.Position);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1023)]
    public async Task VerityShortDataUsesZeroPadding(int length)
    {
        var image = VerityImage();
        Write32(image, Inode + 4, length);
        Write32(image, Descriptor + 8, length);
        image.AsSpan((Data * Block) + length, Block - length).Clear();
        SetSingleUnitRoot(image);
        using (var fs = new ExtFileSystem(new MemoryStream(image, false)))
        {
            await CheckReads(fs, 0, Block, image.AsSpan(Data * Block, length).ToArray());
        }

        // Even a root computed over nonzero bytes past EOF cannot authorize that padding.
        image[(Data * Block) + length] = 1;
        SetSingleUnitRoot(image);
        using var changed = new ExtFileSystem(new MemoryStream(image, false));
        using var file = changed.OpenFile("tree", FileMode.Open, FileAccess.Read);
        Assert.Contains("padding after EOF", Assert.Throws<IOException>(() => file.ReadByte()).Message);
    }

    [Theory]
    [InlineData(15360)]
    [InlineData(16384)]
    [InlineData(16385)]
    public async Task VerityTreeReadsAreBoundedPerCall(int size)
    {
        var image = MerkleImage(size);
        using var source = new CountedVerityImage(image);
        using var fs = new ExtFileSystem(source);
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        Assert.Equal(0, source.TreeReads);
        var bytes = new byte[size];
        var expected = size > 16384 ? 3 : 1;
        Assert.Equal(size, file.Read(bytes, 0, size));
        Assert.Equal(expected, source.TreeReads);
        Assert.Equal(-1, file.ReadByte());
        file.Position = 0;
        Assert.Equal(size, await file.ReadAsync(bytes, 0, size));
        Assert.Equal(expected * 2, source.TreeReads);
    }

    // Observe admission independently of timing. A warmed path still requires every transfer.
    private static object? VerityVisit(ExtFileSystem fs, bool resident = false)
    {
        const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
        var vfs = typeof(VfsFileSystemFacade).GetField("_wrapped", Internal)?.GetValue(fs)
            ?? throw new MissingFieldException("_wrapped");
        var context = vfs.GetType().GetProperty("Context", Internal)?.GetValue(vfs)
            ?? throw new MissingMemberException("Context");
        var property = context.GetType().GetProperty("LastVerityVisit", Internal)
            ?? throw new MissingMemberException("LastVerityVisit");
        var visit = property.GetValue(context);
        return resident ? visit?.GetType().GetProperty("Resident", Internal)?.GetValue(visit) : visit;
    }

    [Fact]
    public async Task VerityAdmitsOnlyConsecutiveSuccessfulVisitsAcrossAliases()
    {
        var image = MerkleImage(17409);
        Write32(image, (DirectoryBlock * VerityBlock) + 12, 11);
        Write16(image, VerityRoot - 14, 2);
        using var source = new CountedVerityImage(image);
        using var fs = new ExtFileSystem(source);
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        using var alias = fs.OpenRawFile(["ok"u8.ToArray()]);
        var bytes = new byte[2];
        Assert.Equal(0, file.ReadByte());
        var first = VerityVisit(fs);
        Assert.NotNull(first);
        Assert.Null(VerityVisit(fs, true));
        file.Position = 1023;
        Assert.Equal(2, file.Read(bytes, 0, 2));
        Assert.Same(first, VerityVisit(fs));
        alias.Position = 15360;
        Assert.Equal(1, await alias.ReadAsync(bytes, 0, 1));
        var resident = VerityVisit(fs, true);
        Assert.NotNull(resident);
        Assert.Equal(6, source.TreeReads);

        foreach (var position in new[] { 16384, 0, 17408 })
        {
            file.Position = position;
            Assert.Equal(position % 251, file.ReadByte());
            Assert.Same(resident, VerityVisit(fs, true));
        }

        var pending = VerityVisit(fs);
        Assert.Equal(-1, file.ReadByte());
        alias.Position = 16384;
        image[VerityData + 16385] ^= 1;
        await Assert.ThrowsAsync<IOException>(() => alias.ReadAsync(bytes, 0, 1));
        Assert.Same(pending, VerityVisit(fs));
        image[VerityData + 16385] ^= 1;
        Assert.Equal(16384 % 251, alias.ReadByte());
        var replacement = VerityVisit(fs, true);
        Assert.NotNull(replacement);
        Assert.NotSame(resident, replacement);
        file.Position = 17408;
        Assert.Equal(1, await file.ReadAsync(bytes, 0, 2));
        Assert.Same(replacement, VerityVisit(fs, true));
        Assert.Equal(18, source.TreeReads);
        using var other = new ExtFileSystem(new MemoryStream(image, false));
        using var reopened = other.OpenRawFile(["tree"u8.ToArray()]);
        Assert.Equal(0, reopened.ReadByte());
        Assert.Null(VerityVisit(other, true));
        Assert.Same(replacement, VerityVisit(fs, true));
    }

    [Theory]
    [InlineData(10, 1024, false)]
    [InlineData(10, 1025, true)]
    [InlineData(15, 32769, true)]
    [InlineData(16, 65537, false)]
    public void VerityLimitsResidentTreeBytes(int log, int size, bool eligible)
    {
        var image = size == Block ? VerityImage() : MerkleImage(size, 1, 0, log, Math.Max(12, log), zeros: true);
        using var fs = new ExtFileSystem(new MemoryStream(image, false));
        using var file = fs.OpenRawFile(["tree"u8.ToArray()]);
        for (var i = 0; i < 3; i++)
        {
            Assert.True(file.ReadByte() >= 0);
            Assert.Equal(eligible, VerityVisit(fs) != null);
            Assert.Equal(eligible && i > 0, VerityVisit(fs, true) != null);
        }
    }

    [Theory]
    [InlineData(VerityTree, "level 1")]
    [InlineData(VerityTree + 1023, "level 1")]
    [InlineData(VerityTree + 2048, "level 0")]
    [InlineData(VerityTree + 3071, "level 0")]
    [InlineData(VerityData + 16390, "data digest")]
    [InlineData(VerityData + 16391, "padding after EOF")]
    public async Task VerityWarmPathRequiresFreshCompleteUnits(int damage, string failure)
    {
        var image = MerkleImage(16391);
        using var fs = new ExtFileSystem(new MemoryStream(image, false));
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        const int Position = 16384;
        file.Position = Position;
        Assert.Equal(Position % 251, file.ReadByte());
        Assert.Equal((Position + 1) % 251, file.ReadByte());
        var resident = VerityVisit(fs, true);
        Assert.NotNull(resident);
        image[damage] ^= 1;
        file.Position = Position;
        var bytes = new byte[] { 77 };
        Assert.Contains(failure, Assert.Throws<IOException>(() => file.Read(bytes, 0, 1)).Message);
        Assert.Equal(Position, file.Position);
        Assert.Contains(failure, (await Assert.ThrowsAsync<IOException>(() => file.ReadAsync(bytes, 0, 1))).Message);
        Assert.Equal(Position, file.Position);
        Assert.Equal(77, bytes[0]);
        Assert.Same(resident, VerityVisit(fs, true));
        image[damage] ^= 1;
        Assert.Equal(Position % 251, file.ReadByte());
        Assert.Same(resident, VerityVisit(fs, true));
    }

    private sealed class CountedVerityImage(byte[] image) : MemoryStream(image, writable: false)
    {
        internal int TreeReads { get; private set; }

        public override long Position
        {
            get => base.Position;
            set
            {
                if (value is >= VerityTree and < VerityHeader)
                {
                    TreeReads++;
                }

                base.Position = value;
            }
        }
    }

#if NETCOREAPP
    [Theory]
    [InlineData(VerityTree, false)]
    [InlineData(VerityTree + Block, false)]
    [InlineData(VerityData, false)]
    [InlineData(VerityData + 16385, false)]
    [InlineData(VerityTree, true)]
    [InlineData(VerityTree + Block, true)]
    [InlineData(VerityData, true)]
    [InlineData(VerityData + 16385, true)]
    public async Task VerityAsyncTransfersRespectCancellationAndRetry(int fault, bool warm)
    {
        using var source = new ShortVerityImage(MerkleImage());
        using var fs = new ExtFileSystem(source);
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        var position = fault == VerityData + 16385 ? 16384 : 1;
        if (warm)
        {
            for (var i = 0; i < 2; i++)
            {
                file.Position = position;
                Assert.Equal(position % 251, file.ReadByte());
            }

            Assert.NotNull(VerityVisit(fs, true));
        }

        file.Position = position;
        var bytes = new byte[] { 77 };
        source.AsyncOnly = true;
        source.Fault = fault;
        using var cancellation = new CancellationTokenSource();
        source.Cancel = cancellation;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => file.ReadAsync(bytes, 0, 1, cancellation.Token));
        Assert.Equal(position, file.Position);
        Assert.Equal(77, bytes[0]);
        source.Cancel = null;
        await Assert.ThrowsAsync<EndOfStreamException>(() => file.ReadAsync(bytes.AsMemory()).AsTask());
        Assert.Equal(position, file.Position);
        Assert.Equal(77, bytes[0]);
        source.Fault = -1;
        Assert.Equal(1, await file.ReadAsync(bytes.AsMemory()));
        Assert.Equal(position % 251, bytes[0]);
        file.Position = position;
        source.AsyncOnly = false;
        source.Fault = fault;
        Assert.Throws<EndOfStreamException>(() => file.ReadByte());
        source.Fault = -1;
        Assert.Equal(position % 251, file.ReadByte());
    }

    private sealed class ShortVerityImage(byte[] image) : MemoryStream(image, writable: false)
    {
        internal bool AsyncOnly { get; set; }
        internal long Fault { get; set; } = -1;
        internal CancellationTokenSource? Cancel { get; set; }

        public override int Read(Span<byte> buffer)
        {
            Assert.False(AsyncOnly);
            return Position == Fault ? 0 : base.Read(buffer[..Math.Min(buffer.Length, 173)]);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (Position == Fault)
            {
                Cancel?.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
                return 0;
            }

            return base.Read(buffer.Span[..Math.Min(buffer.Length, 173)]);
        }
    }
#endif
}