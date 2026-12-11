using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using DiscUtils.Setup;
using DiscUtils.Streams;
using DiscUtils.Vhd;

namespace LibraryTests.Vhd;

public class DifferencingCreationTest
{
    private const int SectorSize = 512;
    private const int BlockSize = 2 * 1024 * 1024;
    private const int BatOffset = 3 * SectorSize;
    private const string AbsoluteParent = @"C:\images\bäse.vhd";
    private const string RelativeParent = @".\bäse.vhd";

    private static readonly DateTime ParentTime = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private static readonly byte[] ParentSector = Enumerable.Repeat((byte)0xA5, SectorSize).ToArray();

    [Theory]
    [InlineData(1, 512)]
    [InlineData(128, 512)]
    [InlineData(129, 1024)]
    [InlineData(256, 1024)]
    [InlineData(257, 1536)]
    public void InitializesBatAndReopensWithFixedAndDynamicParents(int entries, int batSize)
    {
        foreach (var fixedParent in new[] { true, false })
        {
            // Fixed disks use the default block size. Use a smaller block size for
            // dynamic parents to check that the child inherits it.
            var blockSize = fixedParent ? BlockSize : 64 * 1024;
            var capacity = (long)entries * blockSize - (entries % 2 == 0 ? 0 : SectorSize);
            using var parentStream = new SparseMemoryStream();
            using var childStream = new WriteTrackingStream();
            Guid parentId;
            using (var parent = CreateParent(parentStream, capacity, blockSize, fixedParent))
            {
                parentId = parent.UniqueId;
                using var child = Initialize(childStream, Ownership.None, parent);
                Assert.Equal(parentId, child.ParentUniqueId);
                Assert.True(child.NeedsParent);
            }

            Assert.True(childStream.CanWrite);
            AssertLayout(childStream, capacity, blockSize, entries, batSize, parentId, AbsoluteParent, RelativeParent, ParentTime);
            using var reopenedParent = new DiskImageFile(parentStream);
            using var reopenedChild = new DiskImageFile(new MemoryStream(childStream.ToArray(), writable: false), Ownership.Dispose);
            using var chain = new Disk([reopenedChild, reopenedParent], Ownership.None);
            Assert.Equal(capacity, chain.Capacity);
            AssertInheritsParentSector(chain);
        }
    }

    [Theory]
    [InlineData(256, 1024, Ownership.None)]
    [InlineData(256, 1024, Ownership.Dispose)]
    [InlineData(257, 1536, Ownership.None)]
    [InlineData(257, 1536, Ownership.Dispose)]
    public void StreamCreationPreservesWriteErrorAndCallerOwnership(int entries, int batSize, Ownership ownership)
    {
        var capacity = (long)entries * BlockSize;
        using var parentStream = new SparseMemoryStream();
        using var parent = CreateParent(parentStream, capacity, BlockSize, fixedParent: false);

        VerifyWriteFailures(
            output => Initialize(output, ownership, parent),
            ownedOnSuccess: ownership == Ownership.Dispose, ownedOnFailure: false,
            capacity, entries, batSize, parent.UniqueId, AbsoluteParent, RelativeParent, ParentTime);
    }

    [Theory]
    [InlineData(256, 1024, false)]
    [InlineData(257, 1536, true)]
    public void PathCreationPreservesWriteErrorAndClosesItsStream(int entries, int batSize, bool useAsync)
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "vhd-bat-" + Guid.NewGuid().ToString("N")));
        var parentPath = Path.Combine(directory.FullName, "bäse.vhd");
        var childName = Guid.NewGuid().ToString("N") + ".vhd";
        var childPath = Path.Combine(directory.FullName, childName);
        var capacity = (long)entries * BlockSize;

        try
        {
            Guid parentId;
            using (var parentStream = File.Create(parentPath))
            using (var parent = CreateParent(parentStream, capacity, BlockSize, fixedParent: false))
            {
                parentId = parent.UniqueId;
            }

            File.SetLastWriteTimeUtc(parentPath, ParentTime);
            VerifyWriteFailures(CreateChild, ownedOnSuccess: true, ownedOnFailure: true,
                capacity, entries, batSize, parentId, parentPath, "." + Path.DirectorySeparatorChar + "bäse.vhd",
                File.GetLastWriteTimeUtc(parentPath));

            // Start the chain again through the public path API after creation closes its handles.
            using (var output = new WriteTrackingStream())
            {
                using (var child = CreateChild(output))
                {
                    AssertInheritsParentSector(child);
                }

                File.WriteAllBytes(childPath, output.ToArray());
            }

            using var reopened = new Disk(childPath, FileAccess.Read);
            AssertInheritsParentSector(reopened);
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        Disk CreateChild(WriteTrackingStream output)
        {
            // Intercept only this test's destination so every write can be faulted deterministically.
            SetupHelper.OpeningFile += OpenChild;
            try
            {
                return Disk.InitializeDifferencing(childPath, parentPath, useAsync);
            }
            finally
            {
                SetupHelper.OpeningFile -= OpenChild;
            }

            void OpenChild(object? sender, FileOpenEventArgs args)
            {
                if (args.FileName == childName && args.FileMode == FileMode.Create)
                {
                    args.Result = output;
                }
            }
        }
    }

    private static DiskImageFile CreateParent(Stream storage, long capacity, int blockSize, bool fixedParent)
    {
        var parent = fixedParent
            ? DiskImageFile.InitializeFixed(storage, Ownership.None, capacity)
            : DiskImageFile.InitializeDynamic(storage, Ownership.None, capacity, blockSize);

        using var disk = new Disk([parent], Ownership.None);
        disk.Content.Position = SectorSize;
        disk.Content.Write(ParentSector, 0, ParentSector.Length);
        return parent;
    }

    private static DiskImageFile Initialize(Stream output, Ownership ownership, DiskImageFile parent)
        => DiskImageFile.InitializeDifferencing(output, ownership, parent, AbsoluteParent, RelativeParent, ParentTime);

    private static void AssertInheritsParentSector(Disk child)
    {
        child.Content.Position = SectorSize;
        Assert.Equal(ParentSector, child.Content.ReadExactly(SectorSize));
    }

    private static void VerifyWriteFailures(
        Func<WriteTrackingStream, IDisposable> create, bool ownedOnSuccess, bool ownedOnFailure,
        long capacity, int entries, int batSize, Guid parentId, string absolutePath, string relativePath, DateTime parentTime)
    {
        int[] writeSizes = [SectorSize, 2 * SectorSize, batSize, SectorSize, SectorSize, SectorSize];
        for (var index = 0; index < writeSizes.Length; index++)
        {
            var error = new IOException($"Injected VHD write failure at write {index + 1}");
            using var failed = new WriteTrackingStream(index, error);
            Assert.Same(error, Record.Exception(() =>
            {
                using var unexpectedChild = create(failed);
            }));
            Assert.Equal(!ownedOnFailure, failed.CanWrite);
            AssertWrites(failed, writeSizes.Take(index + 1));

            using var retry = new WriteTrackingStream();
            using (create(retry))
            {
                Assert.True(retry.CanWrite);
            }

            Assert.Equal(!ownedOnSuccess, retry.CanWrite);
            AssertLayout(retry, capacity, BlockSize, entries, batSize, parentId, absolutePath, relativePath, parentTime);

            // The failed write is submitted but does not commit any bytes in this stream.
            Assert.Equal(failed.Writes.Take(index).SelectMany(write => write.Bytes).ToArray(), failed.ToArray());
            for (var submitted = 0; submitted <= index; submitted++)
            {
                var bytes = failed.Writes[submitted].Bytes;
                switch (submitted)
                {
                    case 0:
                    case 5:
                        // Each creation generates a new UUID and timestamp.
                        AssertFooter(bytes, capacity);
                        break;
                    case 3:
                        AssertLocatorPath(bytes, absolutePath);
                        break;
                    case 4:
                        AssertLocatorPath(bytes, relativePath);
                        break;
                    default:
                        Assert.Equal(retry.Writes[submitted].Bytes, bytes);
                        break;
                }
            }

            if (index == 5)
            {
                Assert.Equal(failed.Writes[0].Bytes, failed.Writes[5].Bytes);
            }
        }
    }

    private static void AssertLayout(
        WriteTrackingStream output, long capacity, int blockSize, int entries, int batSize,
        Guid parentId, string absolutePath, string relativePath, DateTime parentTime)
    {
        // VHD 1.0 uses one big-endian uint per logical block and rounds the BAT
        // to a 512-byte boundary. The writer also fills the padding with 0xFF.
        Assert.Equal(entries, (capacity + blockSize - 1) / blockSize);
        Assert.Equal(batSize, (entries * sizeof(uint) + SectorSize - 1) / SectorSize * SectorSize);
        AssertWrites(output, [SectorSize, 2 * SectorSize, batSize, SectorSize, SectorSize, SectorSize]);

        var image = output.ToArray();
        Assert.Equal(BatOffset + batSize + 3 * SectorSize, image.Length);
        AssertFooter(image.AsSpan(0, SectorSize), capacity);
        Assert.True(image.AsSpan(0, SectorSize).SequenceEqual(image.AsSpan(image.Length - SectorSize)));
        Assert.All(image.Skip(BatOffset).Take(batSize), value => Assert.Equal(0xFF, value));

        var header = image.AsSpan(SectorSize, 2 * SectorSize);
        Assert.True(header[..8].SequenceEqual("cxsparse"u8));
        Assert.Equal(ulong.MaxValue, BinaryPrimitives.ReadUInt64BigEndian(header[8..]));
        Assert.Equal((ulong)BatOffset, BinaryPrimitives.ReadUInt64BigEndian(header[16..]));
        Assert.Equal(0x00010000u, BinaryPrimitives.ReadUInt32BigEndian(header[24..]));
        Assert.Equal((uint)entries, BinaryPrimitives.ReadUInt32BigEndian(header[28..]));
        Assert.Equal((uint)blockSize, BinaryPrimitives.ReadUInt32BigEndian(header[32..]));
        AssertChecksum(header, 36);
        var parentIdBytes = header.Slice(40, 16);
        Assert.Equal(parentId.ToString("N"), string.Concat(parentIdBytes.ToArray().Select(value => value.ToString("x2"))));
        Assert.Equal((uint)(parentTime - new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds,
            BinaryPrimitives.ReadUInt32BigEndian(header[56..]));

        AssertLocator(header.Slice(576 + 7 * 24, 24), image, BatOffset + batSize, "W2ku", absolutePath);
        AssertLocator(header.Slice(576 + 6 * 24, 24), image, BatOffset + batSize + SectorSize, "W2ru", relativePath);
    }

    private static void AssertWrites(WriteTrackingStream output, IEnumerable<int> sizes)
    {
        var offset = 0L;
        var index = 0;
        foreach (var size in sizes)
        {
            Assert.True(index < output.Writes.Count, $"Missing write {index + 1}");
            Assert.Equal(offset, output.Writes[index].Offset);
            Assert.Equal(size, output.Writes[index].Bytes.Length);
            offset += size;
            index++;
        }

        Assert.Equal(index, output.Writes.Count);
    }

    private static void AssertFooter(ReadOnlySpan<byte> footer, long capacity)
    {
        Assert.True(footer[..8].SequenceEqual("conectix"u8));
        Assert.Equal(0x00010000u, BinaryPrimitives.ReadUInt32BigEndian(footer[12..]));
        Assert.Equal((ulong)SectorSize, BinaryPrimitives.ReadUInt64BigEndian(footer[16..]));
        Assert.Equal((ulong)capacity, BinaryPrimitives.ReadUInt64BigEndian(footer[40..]));
        Assert.Equal((ulong)capacity, BinaryPrimitives.ReadUInt64BigEndian(footer[48..]));
        Assert.Equal(4u, BinaryPrimitives.ReadUInt32BigEndian(footer[60..]));
        AssertChecksum(footer, 64);
    }

    private static void AssertLocator(ReadOnlySpan<byte> locator, byte[] image, int offset, string code, string path)
    {
        Assert.Equal(code, Encoding.ASCII.GetString(locator[..4].ToArray()));
        // Preserve the writer's existing 512-byte data-space convention.
        Assert.Equal((uint)SectorSize, BinaryPrimitives.ReadUInt32BigEndian(locator[4..]));
        Assert.Equal((uint)Encoding.Unicode.GetByteCount(path), BinaryPrimitives.ReadUInt32BigEndian(locator[8..]));
        Assert.Equal((ulong)offset, BinaryPrimitives.ReadUInt64BigEndian(locator[16..]));
        AssertLocatorPath(image.AsSpan(offset, SectorSize), path);
    }

    private static void AssertLocatorPath(ReadOnlySpan<byte> data, string path)
    {
        var expected = Encoding.Unicode.GetBytes(path);
        Assert.True(data[..expected.Length].SequenceEqual(expected));
    }

    private static void AssertChecksum(ReadOnlySpan<byte> bytes, int checksumOffset)
    {
        var sum = 0u;
        for (var index = 0; index < bytes.Length; index++)
        {
            if (index < checksumOffset || index >= checksumOffset + sizeof(uint))
            {
                sum += bytes[index];
            }
        }

        Assert.Equal(~sum, BinaryPrimitives.ReadUInt32BigEndian(bytes[checksumOffset..]));
    }

    private sealed class WriteTrackingStream(int failIndex = -1, IOException? failure = null) : MemoryStream
    {
        public List<(long Offset, byte[] Bytes)> Writes { get; } = [];

        public override void Write(byte[] buffer, int offset, int count)
        {
            Track(buffer.AsSpan(offset, count));
            base.Write(buffer, offset, count);
        }

#if NETCOREAPP
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            var bytes = buffer.ToArray();
            Write(bytes, 0, bytes.Length);
        }
#endif

        private void Track(ReadOnlySpan<byte> bytes)
        {
            Writes.Add((Position, bytes.ToArray()));
            if (Writes.Count - 1 == failIndex && failure is not null)
            {
                throw failure;
            }
        }
    }
}
