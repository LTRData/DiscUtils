using DiscUtils.Ext;
using DiscUtils.Vfs;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

namespace LibraryTests.Ext;

public partial class ExtentTreeTest
{
    // Keep the synthetic image small by mapping alternating logical blocks to the same data.
    private static byte[] FragmentedLeaf(int entries, int size = Block)
    {
        var image = ResizeTestBlocks(Tree(1), size);
        var log = size switch { 1024 => 0, 2048 => 1, 4096 => 2, _ => 6 };
        Write32(image, Block + 24, log);
        Write32(image, Block + 28, log);
        Write32(image, Block, Math.Max(16, size / 256));
        Write32(image, Block + 40, Math.Max(16, size / 256));
        var inode = (5 * size) + (10 * 256);
        Write32(image, inode + 4, 2 * entries * size);
        Write16(image, inode + 26, 2);
        Write32(image, (DirectoryBlock * size) + 12, 11);
        Header(image, Child * size, 0, entries, (size - 12) / 12);
        for (var i = 0; i < entries; i++)
        {
            Leaf(image, (Child * size) + 12 + (i * 12), i * 2, Data);
        }

        return image;
    }

    // Inspect admission independently of wall-clock time and backing transfers.
    private static object? LeafState(ExtFileSystem fs, bool resident = true)
    {
        const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
        var vfs = typeof(VfsFileSystemFacade).GetField("_wrapped", Internal)?.GetValue(fs)
            ?? throw new MissingFieldException("_wrapped");
        var context = vfs.GetType().GetProperty("Context", Internal)?.GetValue(vfs)
            ?? throw new MissingMemberException("Context");
        var property = context.GetType().GetProperty("LastExtentLeaf", Internal)
            ?? throw new MissingMemberException("LastExtentLeaf");
        var visit = property.GetValue(context);
        return resident ? visit?.GetType().GetProperty("Resident", Internal)?.GetValue(visit) : visit;
    }

    [Theory]
    [InlineData(31, 1024, false)]
    [InlineData(32, 1024, true)]
    [InlineData(33, 2048, true)]
    [InlineData(340, 4096, true)]
    [InlineData(340, 65536, false)]
    public async Task LeafReuseAdmissionAcrossAliases(int entries, int size, bool eligible)
    {
        var image = FragmentedLeaf(entries, size);
        using var fs = new ExtFileSystem(new MemoryStream(image, false));
        using var file = fs.OpenFile("tree", FileMode.Open, FileAccess.Read);
        using var alias = fs.OpenRawFile(["ok"u8.ToArray()]);
        Assert.Null(LeafState(fs, false));
        Assert.Equal(0x31, file.ReadByte());
        Assert.Equal(eligible, LeafState(fs, false) != null);
        Assert.Null(LeafState(fs));
        alias.Position = (entries - 1) * 2 * size;
        var b = new byte[1];
        Assert.Equal(1, await alias.ReadAsync(b, 0, 1));
        Assert.Equal(0x31, b[0]);
        var snapshot = LeafState(fs);
        Assert.Equal(eligible, snapshot != null);
        Assert.Equal(entries, fs.GetAllocatedClustersCount("tree"));
        Assert.Equal(entries, alias.Extents.Count());
        Assert.Same(snapshot, LeafState(fs));
        using var other = new ExtFileSystem(new MemoryStream(image, false));
        Assert.Equal(entries, other.GetAllocatedClustersCount("tree"));
        Assert.Null(LeafState(other));
    }

    [Theory]
    [InlineData(0, "Invalid extent header magic")]
    [InlineData(2, "Invalid extent node capacity or entry count")]
    [InlineData(800, "Invalid ext extent block checksum")]
    [InlineData(1023, "Invalid ext extent block checksum")]
    public async Task LeafReuseRequiresFreshChecksummedBytes(int damage, string error)
    {
        var image = FragmentedLeaf(32);
        Assert.Equal(0u, ProtectExtentTree(image, Block, true, 0xdeb79bab, Child));
        using var fs = new ExtFileSystem(new MemoryStream(image, false));
        await CheckReads(fs, 0, 1, [0x31]);
        var snapshot = LeafState(fs);
        Assert.NotNull(snapshot);
        using var file = fs.OpenRawFile(["tree"u8.ToArray()]);
        var bytes = new byte[] { 77 };
        var offset = (Child * Block) + damage;
        image[offset] ^= 0x80;
        Assert.Equal(error, Assert.Throws<IOException>(() => file.ReadByte()).Message);
        Assert.Equal(error, (await Assert.ThrowsAsync<IOException>(() => file.ReadAsync(bytes, 0, 1))).Message);
        Assert.Equal(77, bytes[0]);
        Assert.Equal(0, file.Position);
        Assert.Same(snapshot, LeafState(fs));
        image[offset] ^= 0x80;
        Assert.Equal(0x31, file.ReadByte());
        Assert.Same(snapshot, LeafState(fs));
    }

    [Fact]
    public void LeafReusePreservesSuspendedWalkAndRejectsBadLaterRecords()
    {
        var image = FragmentedLeaf(32);
        using var fs = new ExtFileSystem(new MemoryStream(image, false));
        using var file = fs.OpenRawFile(["tree"u8.ToArray()]);
        Assert.Equal(0x31, file.ReadByte());
        using var walk = file.Extents.GetEnumerator();
        Assert.True(walk.MoveNext());
        var snapshot = LeafState(fs);
        Assert.NotNull(snapshot);
        const int Last = (Child * Block) + (32 * 12);
        file.Position = 0;
        Write16(image, Last + 4, 0);
        Assert.Equal("Invalid zero-length extent", Assert.Throws<IOException>(() => file.ReadByte()).Message);
        Write16(image, Last + 4, 1);
        Write32(image, Last + 8, 5);
        Assert.Contains("overlaps reserved metadata", Assert.Throws<IOException>(() => file.ReadByte()).Message);
        Assert.Equal(0, file.Position);
        Assert.Same(snapshot, LeafState(fs));
        Write32(image, Last + 8, Data);
        Leaf(image, (Child * Block) + 12, 0, Data + 2);
        Write16(image, (Child * Block) + 28, 0x8001);
        Assert.Equal(0x55, file.ReadByte());
        Assert.NotSame(snapshot, LeafState(fs));
        file.Position = 2 * Block;
        Assert.Equal(0, file.ReadByte());
        Assert.Equal(32, fs.GetAllocatedClustersCount("tree"));
        Assert.Equal(31, file.Extents.Count());
        Assert.True(walk.MoveNext());
        Assert.Equal(2 * Block, walk.Current.Start);
    }

    [Fact]
    public void LeafReuseRechecksChangedParentKeysAndInheritedLimit()
    {
        var image = FragmentedLeaf(32);
        const int Parent = Child * Block;
        const int Node = Parent + Block;
        Array.Copy(image, Parent, image, Node, Block);
        Header(image, Root, 2, 1, 4);
        Header(image, Parent, 1, 3, Capacity);
        Index(image, Parent + 12, 0, Child + 2);
        Index(image, Parent + 24, 2, Child + 1);
        Index(image, Parent + 36, 66, Child + 3);
        for (var i = 1; i <= 32; i++)
        {
            Write32(image, Node + (12 * i), 2 * i);
        }

        Write16(image, Node + (32 * 12) + 4, 2);
        Write32(image, Inode + 4, 68 * Block);
        ProtectExtentTree(image, Block, false, 0, Child, Child + 1);
        using var fs = new ExtFileSystem(new MemoryStream(image, false));
        using var file = fs.OpenRawFile(["tree"u8.ToArray()]);
        file.Position = 2 * Block;
        Assert.Equal(0x31, file.ReadByte());
        Assert.Equal(0x32, file.ReadByte());
        var snapshot = LeafState(fs);
        Assert.NotNull(snapshot);
        Write32(image, Parent + 36, 65);
        ProtectExtentTree(image, Block, false, 0, Child);
        file.Position = 2 * Block;
        Assert.Equal(0x31, file.ReadByte());
        file.Position = 64 * Block;
        Assert.Equal("Invalid allocation extent range", Assert.Throws<IOException>(() => file.ReadByte()).Message);
        Write32(image, Parent + 24, 1);
        ProtectExtentTree(image, Block, false, 0, Child);
        Assert.Equal("Invalid extent logical block order", Assert.Throws<IOException>(() => file.ReadByte()).Message);
        Assert.Same(snapshot, LeafState(fs));
        Write32(image, Parent + 24, 2);
        Write32(image, Parent + 36, 66);
        ProtectExtentTree(image, Block, false, 0, Child);
        Assert.Equal(0x31, file.ReadByte());
    }

    [Fact]
    public void LeafReuseReplacesOnlyAfterConsecutiveVisitsAndReadsEveryBlock()
    {
        var image = FragmentedLeaf(32);
        Header(image, Root, 1, 2, 4);
        Index(image, Root + 24, 64, Child + 1);
        Write32(image, Inode + 4, 128 * Block);
        const int Next = (Child + 1) * Block;
        Header(image, Next, 0, 32, Capacity);
        for (var i = 0; i < 32; i++)
        {
            Leaf(image, Next + 12 + (i * 12), 64 + (2 * i), Data + 2);
        }

        using var source = new MemoryStream(image, writable: true);
        using var fs = new ExtFileSystem(source);
        using var file = fs.OpenRawFile(["tree"u8.ToArray()]);
        void ReadAt(int block)
        {
            file.Position = block * Block;
            Assert.Equal(block == 0 ? 0x31 : 0x55, file.ReadByte());
        }

        ReadAt(0);
        ReadAt(0);
        var first = LeafState(fs);
        Assert.NotNull(first);
        ReadAt(64);
        ReadAt(0);
        ReadAt(64);
        Assert.Same(first, LeafState(fs));
        ReadAt(64);
        var second = LeafState(fs);
        Assert.NotNull(second);
        Assert.NotSame(first, second);

        // A short transfer must fail even when the missing suffix was previously verified.
        var tail = image.AsSpan(Next + Block - 1).ToArray();
        source.SetLength(Next + Block - 1);
        file.Position = 64 * Block;
        Assert.Throws<EndOfStreamException>(() => file.ReadByte());
        Assert.Equal(64 * Block, file.Position);
        Assert.Same(second, LeafState(fs));
        source.SetLength(image.Length);
        tail.CopyTo(image, Next + Block - 1);
        Assert.Equal(0x55, file.ReadByte());
        Assert.Same(second, LeafState(fs));
    }
}
