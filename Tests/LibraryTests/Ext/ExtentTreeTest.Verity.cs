using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using DiscUtils.Ext;

namespace LibraryTests.Ext;

public partial class ExtentTreeTest
{
    private const int Descriptor = 9 * Block;
    private const int Trailer = Descriptor + Block - 4;

    // One initialized data block. At most one Merkle block of data needs no stored tree.
    // Place the hidden tail before the data physically, with a large logical hole between them.
    private static byte[] VerityImage(int length = 256)
    {
        var image = CreateImage();
        Write32(image, Block + 100, 0x8000);
        Write32(image, Inode + 32, 0x180000);
        Header(image, Root, 0, 2, 4);
        Leaf(image, Root + 24, 64, Descriptor / Block);
        var blocks = (length + 4 + Block - 1) / Block;
        Write16(image, Root + 28, blocks);
        image[Descriptor] = 1;
        image[Descriptor + 1] = 1;
        image[Descriptor + 2] = 10;
        Write32(image, Descriptor + 8, Block);
        Write32(image, Descriptor + (blocks * Block) - 4, length);
        SetSingleUnitRoot(image);
        return image;
    }

    private static void SetSingleUnitRoot(byte[] image)
    {
        var saltSize = image[Descriptor + 3];
        var input = new byte[Block + (saltSize == 0 ? 0 : 64)];
        image.AsSpan(Descriptor + 80, saltSize).CopyTo(input);
        image.AsSpan(Data * Block, Block).CopyTo(input.AsSpan(input.Length - Block));
        using var sha = SHA256.Create();
        sha.ComputeHash(input).CopyTo(image, Descriptor + 16);
    }

    [Theory]
    [InlineData(0x180800u)]
    [InlineData(0x80800u)]
    public void EncryptedMappedDataIsNeverRead(uint flags)
    {
        var image = VerityImage();
        Write32(image, Inode + 32, flags);
        if (flags == 0x80800)
        {
            Write16(image, Root + 16, 0x8001);
        }

        using var source = new TracedImage(image);
        using var fs = new ExtFileSystem(source);
        Assert.NotEmpty(fs.PathToExtents("tree"));
        source.Visited.Clear();
        var error = Assert.Throws<NotSupportedException>(() => fs.OpenFile("tree", FileMode.Open, FileAccess.Read));
        if (flags == 0x180800)
        {
            Assert.Equal("Encrypted ext verity metadata is unsupported", error.Message);
        }

        Assert.Throws<NotSupportedException>(() => fs.OpenRawFile(["tree"u8.ToArray()]));
        Assert.DoesNotContain(Data, source.Visited);
        Assert.DoesNotContain(Descriptor / Block, source.Visited);
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 0)]
    [InlineData(2, 9)]
    [InlineData(2, 11)]
    [InlineData(2, 255)]
    [InlineData(3, 33)]
    [InlineData(4, 1)]
    [InlineData(8, 1)]
    [InlineData(9, 3)]
    [InlineData(15, 128)]
    [InlineData(112, 1)]
    [InlineData(255, 1)]
    public void VerityInvalidFieldFailsOnlyAtOpen(int field, byte value)
    {
        var image = VerityImage();
        image[Descriptor + field] = value;
        RejectVerity(image);
    }

    private static void RejectVerity(byte[] image)
    {
        using var fs = new ExtFileSystem(new MemoryStream(image, false));
        var raw = new[] { "tree"u8.ToArray() };
        Assert.Equal(Block, fs.GetFileInfoNoFollow("tree").Length);
        Assert.Equal(Block, fs.GetRawFileInfoNoFollow(raw).Length);
        Assert.Equal(1, fs.GetAllocatedClustersCount("tree"));
        Assert.Throws<IOException>(() => fs.OpenFile("tree", FileMode.Open, FileAccess.Read));
        Assert.Throws<IOException>(() => fs.OpenRawFile(raw));
        Assert.Throws<IOException>(() => fs.OpenFile("tree", FileMode.Open, FileAccess.Read));
        Assert.Equal(Block, Assert.Single(fs.PathToExtents("tree")).Length);
        using var sibling = fs.OpenFile("ok", FileMode.Open, FileAccess.Read);
        Assert.Equal(0x55, sibling.ReadByte());
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(255L)]
    [InlineData(1021L)]
    [InlineData(2147483647L)]
    [InlineData(4294967295L)]
    public void VerityTrailerCannotUnderflowOrOverlapData(long length)
    {
        var image = VerityImage();
        Write32(image, Trailer, length);
        RejectVerity(image);
    }

    [Theory]
    [InlineData(256, 0, 0)]
    [InlineData(257, 1, 1)]
    [InlineData(1020, 764, 31)]
    [InlineData(1021, 765, 32)]
    [InlineData(1024, 1, 32)]
    [InlineData(1025, 769, 16)]
    public async Task VerityOpaqueSignatureAndUnusedFieldsPreserveContent(int length, int signature, byte salt)
    {
        var image = VerityImage(length);
        image[Descriptor + 3] = salt;
        Write32(image, Descriptor + 4, signature);
        image.AsSpan(Descriptor + 16, 96).Fill(0x5A);
        image.AsSpan(Descriptor + 256, length - 256).Fill(0xCA);
        image[Data * Block] = 0xFF;
        SetSingleUnitRoot(image);
        using var source = new TracedImage(image);
        using var fs = new ExtFileSystem(source);
        Assert.Equal(Block, fs.GetFileLength("tree"));
        Assert.Equal(1, fs.GetAllocatedClustersCount("tree"));
        Assert.DoesNotContain(Descriptor / Block, source.Visited);
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        Assert.Contains(Descriptor / Block, source.Visited);
        Assert.DoesNotContain(Data, source.Visited);
        Assert.Equal(Block, file.Length);
        Assert.Equal(Block, Assert.Single(file.Extents).Length);
        Assert.Equal(0xFF, file.ReadByte());
        file.Position = Block - 1;
        var buffer = new byte[] { 1, 2, 3 };
        Assert.Equal(1, await file.ReadAsync(buffer, 1, 2));
        Assert.Equal(new byte[] { 1, 0, 3 }, buffer);
        Assert.Equal(-1, file.ReadByte());
        file.Position = 65536;
        Assert.Equal(0, await file.ReadAsync(buffer, 0, buffer.Length));
        source.Visited.Clear();
        using var again = fs.OpenRawFile(["tree"u8.ToArray()]);
        Assert.Equal(0xFF, again.ReadByte());
        Assert.DoesNotContain(Descriptor / Block, source.Visited);
    }

    [Theory]
    [InlineData(16384, 16128, true)]
    [InlineData(16384, 16129, false)]
    [InlineData(16385, 0, false)]
    public void VerityMaximumDescriptorHasIndependentTrailer(int length, int signature, bool valid)
    {
        var image = VerityImage();
        Write32(image, Descriptor + 4, signature);
        Write16(image, Root + 28, 12);
        Header(image, Root, 0, 3, 4);
        Leaf(image, Root + 36, 76, 26);
        Write16(image, Root + 40, 5);
        Write32(image, (31 * Block) - 4, length);
        if (!valid)
        {
            RejectVerity(image);
            return;
        }

        using var source = new TracedImage(image);
        using var fs = new ExtFileSystem(source);
        using var file = fs.OpenRawFile(["tree"u8.ToArray()]);
        Assert.Contains(26, source.Visited);
        Assert.Contains(30, source.Visited);
        Assert.Equal(0x31, file.ReadByte());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void VerityRequiresInitializedDescriptorAndTrailer(bool unwritten, bool last)
    {
        var image = VerityImage();
        Header(image, Root, 0, 3, 4);
        Leaf(image, Root + 36, 66, 27);
        Write32(image, (28 * Block) - 4, 2048);
        if (unwritten)
        {
            Header(image, Root, 0, 4, 4);
            Leaf(image, Root + 36, 65, 26);
            Write16(image, Root + 40, 0x8001);
            Leaf(image, Root + 48, 66, 27);
        }

        if (last)
        {
            Write16(image, Root + 40, 0x8001);
        }

        RejectVerity(image);
    }

    [Theory]
    [InlineData(0L, 1, 0)]
    [InlineData(1L, 1, 64)]
    [InlineData(1023L, 1, 64)]
    [InlineData(1024L, 1, 64)]
    [InlineData(1025L, 1, 65)]
    [InlineData(32768L, 1, 65)]
    [InlineData(32769L, 1, 67)]
    [InlineData(16384L, 2, 65)]
    [InlineData(16385L, 2, 67)]
    [InlineData(65535L, 1, 67)]
    [InlineData(65536L, 1, 67)]
    [InlineData(65537L, 1, 132)]
    [InlineData(17179869185L, 2, 17895768)]
    [InlineData(274877906944L, 1, 277094665)]
    public void VeritySparseGeometryUsesOwnerAndDigestWidth(long size, byte algorithm, int descriptorBlock)
    {
        // Only the descriptor is mapped. This checks placement without scanning tree or data blocks.
        var image = VerityImage();
        Header(image, Root, 0, 1, 4);
        Leaf(image, Root + 12, descriptorBlock, Descriptor / Block);
        Write32(image, Inode + 4, (uint)size);
        Write32(image, Inode + 108, size >> 32);
        image[Descriptor + 1] = algorithm;
        BinaryPrimitives.WriteInt64LittleEndian(image.AsSpan(Descriptor + 8), size);
        using (var fs = new ExtFileSystem(new MemoryStream(image, false)))
        {
            using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
            Assert.Equal(size, file.Length);
            Assert.Empty(file.Extents);
            Assert.Empty(fs.PathToClusters("tree"));
            if (size == 0)
            {
                Assert.Equal(-1, file.ReadByte());
            }
            else
            {
                var readError = Assert.Throws<IOException>(() => file.ReadByte());
                Assert.Contains(size <= Block ? "data digest" : "tree storage", readError.Message);
                Assert.Equal(0, file.Position);
            }
        }

        Leaf(image, Root + 12, descriptorBlock + 1, Descriptor / Block);
        using var changed = new ExtFileSystem(new MemoryStream(image, false));
        var error = Assert.Throws<IOException>(() => changed.OpenRawFile(["tree"u8.ToArray()]));
        Assert.Contains("geometry", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void VerityFlagControlsValidationEvenOnClearedVolume(bool enabled)
    {
        var image = VerityImage();
        image[Descriptor] = 0;
        if (enabled)
        {
            Write32(image, Block + 100, 0);
            RejectVerity(image);
            return;
        }

        Write32(image, Inode + 32, 0x80000);
        using var source = new TracedImage(image);
        using var fs = new ExtFileSystem(source);
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        Assert.Equal(0x31, file.ReadByte());
        Assert.DoesNotContain(Descriptor / Block, source.Visited);
    }

    [Fact]
    public void VerityUnknownAlgorithmIsUnsupported()
    {
        var image = VerityImage();
        image[Descriptor + 1] = 3;
        using var fs = new ExtFileSystem(new MemoryStream(image, false));
        Assert.Throws<NotSupportedException>(() => fs.OpenRawFile(["tree"u8.ToArray()]));
        Assert.Throws<NotSupportedException>(() => fs.OpenFile("tree", FileMode.Open, FileAccess.Read));
    }

    [Fact]
    public void VerityCannotUseIndirectStorage()
    {
        var image = VerityImage();
        Write32(image, Inode + 32, 0x100000);
        image.AsSpan(Root, 60).Clear();
        Write32(image, Root, Data);
        RejectVerity(image);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void VerityRightmostDescentChecksRequiredNodesOnly(int damage)
    {
        var image = VerityImage();
        image.AsSpan(Root, 60).Clear();
        Header(image, Root, 2, 2, 4);
        Index(image, Root + 12, 0, Child);
        Index(image, Root + 24, 64, Child + 1);
        // The unselected left subtree is deliberately unreadable.
        var index = (Child + 1) * Block;
        var leaf = (Child + 2) * Block;
        Header(image, index, 1, 1, Capacity);
        Index(image, index + 12, 64, Child + 2);
        Header(image, leaf, 0, 1, Capacity);
        Leaf(image, leaf + 12, damage == 2 ? 63 : 64, Descriptor / Block);
        if (damage == 3)
        {
            Write16(image, leaf + 2, 0);
        }

        ProtectExtentTree(image, Block, false, 0, Child + 1, Child + 2);
        if (damage == 1)
        {
            image[leaf + 32] ^= 1;
        }

        using var source = new TracedImage(image);
        using var fs = new ExtFileSystem(source);
        Assert.Equal(Block, fs.GetFileLength("tree"));
        Assert.DoesNotContain(Child + 1, source.Visited);
        if (damage == 0)
        {
            using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
            Assert.Equal(Block, file.Length);
        }
        else
        {
            Assert.Throws<IOException>(() => fs.OpenRawFile(["tree"u8.ToArray()]));
            Assert.DoesNotContain(Descriptor / Block, source.Visited);
        }

        Assert.Contains(Child + 2, source.Visited);
        Assert.DoesNotContain(Child, source.Visited);
    }

    [Fact]
    public void VerityTemporaryFailureIsRetriedAcrossAliases()
    {
        var image = VerityImage();
        Write32(image, (DirectoryBlock * Block) + 12, 11);
        Write16(image, Inode + 26, 2);
        using var source = new VerityFaultStream(image);
        using var fs = new ExtFileSystem(source);
        Assert.Equal(fs.GetFiles("", "*", SearchOption.TopDirectoryOnly).ToArray(),
            fs.GetFiles("", "*", SearchOption.AllDirectories).ToArray());
        Assert.Equal(Block, Assert.Single(fs.PathToExtents("ok")).Length);
        Assert.Equal(0, source.Attempts);
        Assert.Throws<IOException>(() => fs.OpenRawFile(["ok"u8.ToArray()]));
        Assert.Equal(1, source.Attempts);
        Assert.Equal(1, fs.GetAllocatedClustersCount("tree"));
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        using var alias = fs.OpenRawFile(["ok"u8.ToArray()]);
        Assert.Equal(2, source.Attempts);
        Assert.Equal(0x31, file.ReadByte());
        Assert.Equal(0x31, alias.ReadByte());
    }

    private sealed class VerityFaultStream(byte[] image) : MemoryStream(image, writable: false)
    {
        internal int Attempts { get; private set; }

        public override long Position
        {
            get => base.Position;
            set
            {
                if ((value == Descriptor) && (++Attempts == 1))
                {
                    throw new IOException("Transient descriptor I/O failure");
                }

                base.Position = value;
            }
        }
    }

    [Fact]
    public void VerityInlineRegularCannotBypassOpenValidation()
    {
        var image = VerityImage();
        Write32(image, Inode + 4, 1);
        Write32(image, Inode + 32, 0x10100000);
        Write16(image, Inode + 128, 32);
        Write32(image, Inode + 160, 0xEA020000);
        InodeAttributeTest.Entry(image.AsSpan(Inode + 164), 7, "data"u8, ushort.MaxValue, 0);
        using var fs = new ExtFileSystem(new MemoryStream(image, false));
        Assert.Equal(1, fs.GetFileLength("tree"));
        Assert.Empty(fs.PathToClusters("tree"));
        Assert.Throws<IOException>(() => fs.OpenRawFile(["tree"u8.ToArray()]));
    }

    [Fact]
    public void VerityDirectoryAndLinkFlagsDoNotTriggerDescriptorReads()
    {
        var image = VerityImage();
        Write32(image, Table + 256 + 32, 0x100000);
        var link = Inode + 256;
        Write16(image, link, 0xA1FF);
        Write32(image, link + 4, 4);
        Write32(image, link + 32, 0x100000);
        "tree"u8.CopyTo(image.AsSpan(link + 40));
        image[(DirectoryBlock * Block) + 19] = 7;
        image[Descriptor] = 2;
        using var source = new TracedImage(image);
        using var fs = new ExtFileSystem(source);
        Assert.Equal(4, fs.GetFileInfoNoFollow("ok").Length);
        Assert.Equal(fs.GetFileSystemEntries("", "*", SearchOption.TopDirectoryOnly).ToArray(),
            fs.GetFileSystemEntries("", "*", SearchOption.AllDirectories).ToArray());
        Assert.DoesNotContain(Descriptor / Block, source.Visited);
        Assert.Throws<IOException>(() => fs.OpenFile("ok", FileMode.Open, FileAccess.Read));
        Assert.Contains(Descriptor / Block, source.Visited);
    }

    [Theory]
    [InlineData(12, 10, 274877906944L, 69273667, true)]
    [InlineData(12, 10, 274877906944L, 67108865, false)]
    [InlineData(14, 14, 49152L, 5, true)]
    [InlineData(16, 16, 65537L, 3, true)]
    [InlineData(16, 17, 65537L, 3, false)]
    public void VerityGeometryIsIndependentOfNativePageSize(int blockLog, byte merkleLog, long size,
        int descriptorBlock, bool valid)
    {
        var blockSize = 1 << blockLog;
        var image = ResizeTestBlocks(CreateImage(), blockSize);
        Write32(image, Block, blockSize / 256);
        Write32(image, Block + 40, blockSize / 256);
        Write32(image, Block + 24, blockLog - 10);
        Write32(image, Block + 28, blockLog - 10);
        var inode = (5 * blockSize) + (10 * 256);
        Write32(image, inode + 4, (uint)size);
        Write32(image, inode + 108, size >> 32);
        Write32(image, inode + 32, 0x180000);
        Leaf(image, inode + 52, descriptorBlock, Data);
        var descriptor = Data * blockSize;
        image[descriptor] = 1;
        image[descriptor + 1] = 1;
        image[descriptor + 2] = merkleLog;
        BinaryPrimitives.WriteInt64LittleEndian(image.AsSpan(descriptor + 8), size);
        Write32(image, descriptor + blockSize - 4, 256);
        using var fs = new ExtFileSystem(new MemoryStream(image, false));
        if (valid)
        {
            using var file = fs.OpenRawFile(["tree"u8.ToArray()]);
            Assert.Equal(size, file.Length);
            Assert.Empty(file.Extents);
        }
        else
        {
            var error = Assert.Throws<IOException>(() => fs.OpenFile("tree", FileMode.Open, FileAccess.Read));
            Assert.Contains(merkleLog > blockLog ? "block size" : "geometry", error.Message);
        }
    }
}