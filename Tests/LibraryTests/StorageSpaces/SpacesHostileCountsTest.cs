using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using DiscUtils.StorageSpaces;
using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Layout;
using DiscUtils.StorageSpaces.Overlays;
using DiscUtils.StorageSpaces.Overlays.Internal;
using DiscUtils.StorageSpaces.Records;
using DiscUtils.StorageSpaces.Records.Internal;
using DiscUtils.StorageSpaces.Store;

namespace LibraryTests.StorageSpaces;

/// <summary>
///     Counts and sizes a damaged or hostile image stores must be rejected before anything is allocated or looped over from them (no dataset): the
///     list counts of a record body against the bytes the body has left, the pool's logical sector size against what a slot log can use, and a space's or
///     tier's columns and copies against Windows' limits. The records are synthetic: their bodies are laid out by the wire field tables, not taken from a
///     Windows pool.
/// </summary>
public class SpacesHostileCountsTest
{
    /// <summary>Allocation a rejected record may make: far below what its stored count would have allocated.</summary>
    private const long SmallAllocation = 64 * 1024;

    private static byte[] BigEndian(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    private static StoreRecord Record(RecordType type, byte version, byte[] body)
    {
        var header = new byte[StoreRecord.HeaderSize];
        header[0] = (byte)type;
        header[1] = version;
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(6), (ushort)body.Length);
        return new StoreRecord(1, header, body);
    }

    /// <summary>A version 1 metadata record: record id 5, sequence 0, the stored drive count, then <paramref name="guids" /> GUID entries.</summary>
    private static byte[] MetadataBody(uint storedCount, int guids) =>
        Concat([1, 5, 1, 0, 4], BigEndian(storedCount), new byte[16 * guids]);

    /// <summary>A version 1 tier record: record id 5, sequence 0, two GUIDs, two empty strings, a byte, the stored region count, then <paramref name="regions" /> entries.</summary>
    private static byte[] TierBody(uint storedCount, int regions) =>
        Concat([1, 5, 1, 0], new byte[16], new byte[16], [0, 0, 0, 0, 0], BigEndian(storedCount), new byte[16 * regions]);

    [Theory]
    [InlineData(0u, 0)]
    [InlineData(1u, 1)]
    [InlineData(7u, 7)]
    public void Metadata_CountThatExactlyFits_Decodes(uint count, int guids)
    {
        Assert.True(MetadataRecord.TryCreate(Record(RecordType.Metadata, 1, MetadataBody(count, guids)), out var metadata));
        Assert.NotNull(metadata);
        Assert.Equal((int)count, metadata.Layout.Drives.Count);
    }

    [Theory]
    [InlineData(1u, 0)]
    [InlineData(8u, 7)]
    public void Metadata_CountOneBeyondTheBody_IsRejected(uint count, int guids) => Assert.False(MetadataRecord.TryCreate(Record(RecordType.Metadata, 1, MetadataBody(count, guids)), out _));

    [Fact]
    public void Metadata_HugeCount_IsRejectedWithoutAllocatingForIt()
    {
        foreach (var count in new[] { 0x10000000u, uint.MaxValue / 16, (uint.MaxValue / 16) + 1, uint.MaxValue })
        {
            var record = Record(RecordType.Metadata, 1, MetadataBody(count, 2));
#if NETCOREAPP
            var before = GC.GetAllocatedBytesForCurrentThread();
#endif
            Assert.False(MetadataRecord.TryCreate(record, out _), $"count {count}");
#if NETCOREAPP
            // .NET Framework has no per-thread allocation counter; the rejection is still checked there.
            Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < SmallAllocation, $"count {count} allocated for the stored count.");
#endif
        }
    }

    [Fact]
    public void RecordImage_TryDecodeGuids_BoundsTheCountByTheBytesLeft()
    {
        foreach (var (count, guids, expected) in new[] { (0u, 0, true), (3u, 3, true), (4u, 3, false), (uint.MaxValue, 3, false), ((uint.MaxValue / 16) + 1, 3, false) })
        {
            // The metadata field table ends before the GUID entries; the count is not read from the body here, so the fields' own bytes come first.
            Assert.True(RecordImage.TryCreate(MetadataBody(0, guids), RecordFieldTables.Metadata, out var image, out _));
            Assert.NotNull(image);

            Assert.Equal(expected, image.TryDecodeGuids(count, out var decoded));
            Assert.Equal(expected ? (int)count : 0, decoded.Length);
        }
    }

    [Fact]
    public void RecordImage_FitsEntries_DoesNotOverflow()
    {
        Assert.True(RecordImage.TryCreate(MetadataBody(0, 5), RecordFieldTables.Metadata, out var image, out _));
        Assert.NotNull(image);

        Assert.True(image.FitsEntries(5, 16));
        Assert.False(image.FitsEntries(6, 16));
        Assert.False(image.FitsEntries(uint.MaxValue, 16));
        Assert.True(image.FitsEntries(0, 16));
    }

    [Theory]
    [InlineData(0u, 0)]
    [InlineData(1u, 1)]
    [InlineData(5u, 5)]
    public void Tier_RegionCountThatExactlyFits_Decodes(uint count, int regions)
    {
        Assert.True(TierRecord.TryCreate(Record(RecordType.Tier, 1, TierBody(count, regions)), out var tier));
        Assert.NotNull(tier);
        Assert.Equal((int)count, tier.Layout.Regions.Count());
    }

    [Fact]
    public void Tier_RegionKeepsBothBigEndianValues()
    {
        var body = TierBody(1, 1);
        const ulong start = 0x0102030405060708;
        const ulong length = 0x1020304050607080;
        BinaryPrimitives.WriteUInt64BigEndian(body.AsSpan(body.Length - 16), start);
        BinaryPrimitives.WriteUInt64BigEndian(body.AsSpan(body.Length - 8), length);
        Assert.True(TierRecord.TryCreate(Record(RecordType.Tier, 1, body), out var tier));
        Assert.NotNull(tier);
        Assert.Equal(new TierRegion(start, length), Assert.Single(tier.Layout.Regions));
    }

    [Theory]
    [InlineData(0, 1u)]
    [InlineData(31, 0x80000000u)]
    [InlineData(255, 0u)]
    public void Log2Field_AcceptsRepresentableExponentsAndTheZeroSentinel(byte exponent, uint expected)
    {
        WireField[] fields = [new WireField(WireFieldType.Log2, 4, 1, 0)];
        Assert.True(RecordImage.TryCreateRaw(new byte[] { exponent }, fields, out var image));
        Assert.NotNull(image);
        Assert.Equal(expected, image.U32(0));
    }

    [Theory]
    [InlineData(1u, 0)]
    [InlineData(6u, 5)]
    public void Tier_RegionCountOneBeyondTheBody_IsRejected(uint count, int regions) => Assert.False(TierRecord.TryCreate(Record(RecordType.Tier, 1, TierBody(count, regions)), out _));

    [Fact]
    public void Tier_HugeRegionCount_IsRejectedWithoutAllocatingForIt()
    {
        foreach (var count in new[] { 0x10000000u, (uint.MaxValue / 16) + 1, uint.MaxValue })
        {
            var record = Record(RecordType.Tier, 1, TierBody(count, 2));
#if NETCOREAPP
            var before = GC.GetAllocatedBytesForCurrentThread();
#endif
            Assert.False(TierRecord.TryCreate(record, out _), $"count {count}");
#if NETCOREAPP
            Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < SmallAllocation, $"count {count} allocated for the stored count.");
#endif
        }
    }

    [Theory]
    [InlineData(0u, false)]
    [InlineData(1u, false)]
    [InlineData(256u, false)]
    [InlineData(511u, false)]
    [InlineData(512u, true)]
    [InlineData(513u, false)]
    [InlineData(1024u, true)]
    [InlineData(2048u, true)]
    [InlineData(4096u, true)]
    [InlineData(4097u, false)]
    [InlineData(6144u, false)]
    [InlineData(8192u, false)]
    [InlineData(1u << 30, false)]
    [InlineData(1u << 31, false)]
    [InlineData(uint.MaxValue, false)]
    public void SlotLog_SectorSize_IsAPowerOfTwoFrom512To4096(uint sectorSize, bool valid) => Assert.Equal(valid, SlotLog.IsValidSectorSize(sectorSize));

    [Theory]
    [InlineData(0u)]
    [InlineData(100u)]
    [InlineData(8192u)]
    [InlineData(1u << 31)]
    [InlineData(uint.MaxValue)]
    public void ValidDataTable_SectorSizeOutsideTheBound_DoesNotLoadAndAllocatesLittle(uint sectorSize)
    {
        using var child = new MemoryStream(new byte[1 << 16]);
#if NETCOREAPP
        var before = GC.GetAllocatedBytesForCurrentThread();
#endif
        Assert.False(ValidDataTable.TryLoad(child, Guid.NewGuid(), 1UL << 30, sectorSize, NullLogger.Instance, out var table));
        Assert.Null(table);
#if NETCOREAPP
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < SmallAllocation, $"sector size {sectorSize} allocated a unit of that size.");
#endif
    }

    [Theory]
    [InlineData(ResiliencyType.Simple, 1u, 1u)]
    [InlineData(ResiliencyType.Simple, 128u, 1u)]
    [InlineData(ResiliencyType.Mirror, 1u, 1u)]
    [InlineData(ResiliencyType.Mirror, 3u, 3u)]
    [InlineData(ResiliencyType.Mirror, 128u, 8u)]
    [InlineData(ResiliencyType.Parity, 7u, 1u)]
    public void SpaceMap_CheckGeometry_AcceptsTheLimits(ResiliencyType resiliency, uint columns, uint copies) => SpaceMap.CheckGeometry("Space test", resiliency, columns, copies);

    [Theory]
    [InlineData(ResiliencyType.Simple, 0u, 1u, "column count of 0")]
    [InlineData(ResiliencyType.Simple, 129u, 1u, "column count of 129")]
    [InlineData(ResiliencyType.Simple, uint.MaxValue, 1u, "column count of 4294967295")]
    [InlineData(ResiliencyType.Mirror, 0u, 2u, "column count of 0")]
    [InlineData(ResiliencyType.Mirror, 129u, 2u, "column count of 129")]
    [InlineData(ResiliencyType.Mirror, uint.MaxValue, 2u, "column count of 4294967295")]
    [InlineData(ResiliencyType.Parity, 0u, 1u, "column count of 0")]
    [InlineData(ResiliencyType.Parity, uint.MaxValue, 1u, "column count of 4294967295")]
    [InlineData(ResiliencyType.Simple, 1u, 0u, "copy count of 0")]
    [InlineData(ResiliencyType.Simple, 1u, 2u, "copy count of 2")]
    [InlineData(ResiliencyType.Simple, 1u, uint.MaxValue, "copy count of 4294967295")]
    [InlineData(ResiliencyType.Mirror, 1u, 0u, "copy count of 0")]
    [InlineData(ResiliencyType.Mirror, 1u, 9u, "copy count of 9")]
    [InlineData(ResiliencyType.Mirror, 1u, uint.MaxValue, "copy count of 4294967295")]
    [InlineData(ResiliencyType.Parity, 7u, 0u, "copy count of 0")]
    [InlineData(ResiliencyType.Parity, 7u, 9u, "copy count of 9")]
    public void SpaceMap_CheckGeometry_RejectsValuesOutOfRangeNamingTheField(ResiliencyType resiliency, uint columns, uint copies, string expected)
    {
        var e = Assert.Throws<InvalidDataException>(() => SpaceMap.CheckGeometry("Space test", resiliency, columns, copies));
        Assert.Contains("Space test", e.Message);
        Assert.Contains(expected, e.Message);
    }
}