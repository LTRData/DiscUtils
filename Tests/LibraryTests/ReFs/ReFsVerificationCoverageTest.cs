using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using DiscUtils.ReFs;
using DiscUtils.ReFs.BTree.Enums;
using DiscUtils.ReFs.Checksums;
using DiscUtils.ReFs.Compat;
using DiscUtils.ReFs.Entries.Files;
using DiscUtils.ReFs.Entries.Streams;
using DiscUtils.ReFs.IO;
using DiscUtils.ReFs.SystemTables;
using static LibraryTests.ReFs.ReFsFixtureTest;

namespace LibraryTests.ReFs;

public class ReFsVerificationCoverageTest
{
    private const int Block = 4096;
    private static readonly byte[] Data = Enumerable.Range(0, 2 * Block).Select(i => (byte)(i % 239)).ToArray();

    private static RunFileStream Open(bool firstChecked, bool verify, int length, bool bad = false)
    {
        using var sha = SHA256.Create();
        var first = firstChecked ? sha.ComputeHash(Data, 0, Block)
            : Enumerable.Range(0, 8).SelectMany(_ => new byte[] { 0xab, 0xba, 0xff, 0xfe }).ToArray();
        var second = sha.ComputeHash(Data, Block, Block);
        if (bad) second[0] ^= 1;
        return new RunFileStream(new StreamBlockSource(new MemoryStream(Data)), ContainerMap.IdentityOnly, Block,
            [new Run(0, 2, 0, EntryProperties.Valid | EntryProperties.Checksums, first.Concat(second).ToArray())],
            (ulong)length, new StreamChecksumPolicy(ChecksumKind.Sha256, Block), verify, NullLogger.Instance, "mixed");
    }

    [Theory]
    [InlineData(false, true, Block + 1, 1)]
    [InlineData(false, true, 17, 0)]
    [InlineData(true, true, 17, 17)]
    [InlineData(true, true, Block + 1, Block + 1)]
    [InlineData(true, false, Block + 1, 0)]
    public void SequentialVerificationCountsLogicalCoverage(bool firstChecked, bool verify, int length, int expected)
    {
        var result = ReFsVolume.VerifyStreams([Open(firstChecked, verify, length)]);
        Assert.Equal((ulong)length, result.Bytes);
        Assert.Equal((ulong)expected, result.VerifiedBytes);
        Assert.Equal((ulong)(length - expected), result.UncheckedBytes);
        Assert.Equal(0UL, result.UnwrittenBytes);
    }

    [Fact]
    public void CachedAndRepeatedReadsCreditOnlyTheDeliveredSlice()
    {
        using var stream = Open(false, true, Block + 1);
        stream.Position = Block - 1;
        var bytes = new byte[2];
        Assert.Equal(2, stream.Read(bytes, 0, 2));
        Assert.Equal(Data.Skip(Block - 1).Take(2), bytes);
        Assert.Equal(1L, stream.VerifiedBytes);
        stream.Position = Block;
        Assert.Equal((int)Data[Block], stream.ReadByte());
        Assert.Equal(2L, stream.VerifiedBytes);
        using var damaged = Open(false, true, Block + 1, bad: true);
        damaged.Position = Block;
        Assert.Throws<ReFsCorruptionException>(() => damaged.ReadByte());
        Assert.Equal(0L, damaged.VerifiedBytes);
    }

    [Fact]
    public void HoleAndAllocatedUnwrittenRunAreUnwritten()
    {
        var stream = new RunFileStream(new StreamBlockSource(new MemoryStream(Data)), ContainerMap.IdentityOnly, Block,
            [new Run(1, 1, 0, EntryProperties.None)], 2 * Block, null, true, NullLogger.Instance, "unwritten");
        var result = ReFsVolume.VerifyStreams([stream]);
        Assert.Equal((ulong)(2 * Block), result.UnwrittenBytes);
        Assert.Equal(0UL, result.UncheckedBytes);
        Assert.Equal(0UL, result.VerifiedBytes);
    }

    [FixtureFact("w2025-refsdedup-shared-lz4")]
    public void CompressedAndIntegrityChecksCoverTheSameLogicalByteOnce()
    {
        using var fs = OpenVolume("w2025-refsdedup-shared-lz4", out var image);
        using (image)
        {
            const string path = "d/a.bin";
            var covered = fs.VerifyData(path);
            Assert.Equal(1048576UL, covered.VerifiedBytes);
            Assert.True(covered.FullyVerified);
            Assert.True(fs.Volume.TryGetEntry(path, out var entry));
            using var real = fs.Volume.OpenRead(entry!);
            var first = Assert.IsType<RunFileStream>(real).Runs.First();
            byte[] block = new byte[Block];
            Assert.Equal(Block, real.Read(block, 0, Block));
            using var hash = SHA256.Create();
            var run = new Run(0, 1, first.Lcn, EntryProperties.Valid | EntryProperties.Checksums, hash.ComputeHash(block));
            var overlap = new RunFileStream(new StreamBlockSource(Stream.Null), fs.Volume.Containers, Block,
                [run], 1, new StreamChecksumPolicy(ChecksumKind.Sha256, Block), true, NullLogger.Instance, "overlap");
            var result = ReFsVolume.VerifyStreams([overlap]);
            Assert.Equal(1UL, result.VerifiedBytes);
            Assert.True(result.FullyVerified);
        }
    }

    [FixtureFact("w2025-dedup")]
    public void PublicVerificationSeparatesStoredStubAndUncheckedAds()
    {
        using var fs = OpenVolume("w2025-dedup", out var image);
        using (image)
        {
            var result = fs.VerifyData(@"d\withads.bin");
            Assert.Equal(1048576UL, result.UnwrittenBytes);
            Assert.Equal(100000UL, result.UncheckedBytes);
            Assert.Equal(0UL, result.VerifiedBytes);
        }
    }

    [FixtureFact("w2025-dedup")]
    public void UncheckedVirtualRunsRequireMappedAddressesIncludingContainerZero()
    {
        using var lab = ReFsLabVolume.Open("w2025-dedup");
        var map = lab.Volume.Containers;
        foreach (ulong address in new[] { 0UL, 1UL << 54 })
        {
            Assert.Equal(address, ContainerMap.IdentityOnly.Translate(address));
            Assert.Throws<ReFsFormatException>(() => map.Translate(address));
            using var stream = new RunFileStream(new StreamBlockSource(new MemoryStream(Data)), map, Block,
                [new Run(0, 1, address, EntryProperties.Valid)], 1, null, false, NullLogger.Instance, "unchecked");
            Assert.Throws<ReFsFormatException>(() => stream.ReadByte());
        }
    }
}
