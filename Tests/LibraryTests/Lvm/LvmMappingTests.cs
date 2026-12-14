using DiscUtils;
using DiscUtils.Lvm;
using DiscUtils.Raw;
using DiscUtils.Streams;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static DiscUtils.Streams.EndianUtilities;
using VolumeStatus = DiscUtils.LogicalVolumeStatus;

namespace LibraryTests.Lvm;

public class LvmMappingTests
{
    private const int Extent = 16384;
    private const int Partition = 4096;
    private const int Data = Partition + Extent;
    private const int Chunk = 4096;
    private const string Pv0 = "aaaaaa-aaaa-aaaa-aaaa-aaaa-aaaa-aaaaaa";
    private const string Pv1 = "bbbbbb-bbbb-bbbb-bbbb-bbbb-bbbb-bbbbbb";

    private const string Stripe = """
        type = "striped"
        stripe_count = 2
        stripe_size = 8
        stripes = ["pv1", 1, "pv0", 1]
        """;

    private const string Raid0 = """
        type = "raid0"
        stripe_count = 2
        stripe_size = 8
        raid0_lvs = [
            "data_rimage_1",
            "data_rimage_0"
        ]
        """;

    private const string Raid1 = """
        type = "raid1"
        device_count = 2
        region_size = 16
        raids = [
            "data_rmeta_0", "data_rimage_0",
            "data_rmeta_1", "data_rimage_1"
        ]
        """;

    [Theory]
    [InlineData(Stripe)]
    [InlineData(Raid0)]
    [InlineData(Raid1)]
    public async Task MapsVisibleVolumeInMetadataOrder(string layout)
    {
        var mirror = layout == Raid1;
        var metadata = Volumes(layout);
        var left = Image(0, metadata, mirror);
        var right = Image(1, metadata, mirror);
        var expected = new byte[mirror ? 2 * Extent : 4 * Extent];
        for (var i = 0; i < expected.Length; i++)
        {
            expected[i] = (byte)(i / Chunk * 13 + i % 251);
            var offset = Data + Extent;
            if (mirror)
            {
                left[offset + i] = right[offset + i] = expected[i];
            }
            else
            {
                var member = i / Chunk % 2 == 0 ? right : left;
                member[offset + i / (2 * Chunk) * Chunk + i % Chunk] = expected[i];
            }
        }

        using var first = OpenDisk(left);
        using var second = OpenDisk(right);
        var direct = new LogicalVolumeManager([first, second]);
        var volume = Assert.Single(direct.GetLogicalVolumes());
        Assert.Equal("Linux LVM data", volume.TypeAsString);
        Assert.Equal(VolumeStatus.Healthy, volume.Status);
        Assert.Equal(expected.Length, volume.Length);
        using (var stream = volume.Open())
        {
            Assert.False(stream.CanWrite);
            Assert.Throws<InvalidOperationException>(() => stream.WriteByte(0));
            Assert.Equal(expected, stream.ReadExactly(expected.Length));
            Assert.Equal(-1, stream.ReadByte());
        }

        var manager = Discover(second, first);
        Assert.Equal(2, manager.GetPhysicalVolumes().Length);
        var generic = Assert.Single(manager.GetLogicalVolumes());
        Assert.Equal(volume.Identity, generic.Identity);
        using var asyncStream = generic.Open();
        var output = new byte[expected.Length + 2];
        Assert.Equal(expected.Length, await asyncStream.ReadAsync(output, 1, expected.Length, CancellationToken.None));
        Assert.Equal(expected, output.AsSpan(1, expected.Length).ToArray());
        Assert.Equal(0, await asyncStream.ReadAsync(output.AsMemory(), CancellationToken.None));

        asyncStream.Position = Chunk - 1;
        using var reopened = generic.Open();
        Assert.Equal(0, reopened.Position);
        Assert.Equal(Chunk + 3, await asyncStream.ReadAsync(output.AsMemory(1, Chunk + 3), CancellationToken.None));
        Assert.Equal(expected.AsSpan(Chunk - 1, Chunk + 3).ToArray(), output.AsSpan(1, Chunk + 3).ToArray());
        Assert.Equal(expected[0], reopened.ReadByte());
        asyncStream.Seek(-1, SeekOrigin.End);
        Assert.Equal(expected[expected.Length - 1], asyncStream.ReadByte());
        asyncStream.Position = Chunk - 1;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            asyncStream.ReadAsync(output, 0, 4, new CancellationToken(canceled: true)));
        Assert.Equal(Chunk - 1, asyncStream.Position);
        Assert.Equal(expected[Chunk - 1], asyncStream.ReadByte());
        Assert.True(first.Content.CanRead);
        Assert.True(second.Content.CanRead);
    }

    [Fact]
    public void WholeDiskPhysicalVolumesAreNotPublishedAsData()
    {
        var metadata = Volumes(Raid0);
        using var first = OpenDisk(Image(0, metadata).AsSpan(Partition).ToArray());
        using var second = OpenDisk(Image(1, metadata).AsSpan(Partition).ToArray());
        var volume = Assert.Single(Discover(first, second).GetLogicalVolumes());
        Assert.Equal(VolumeStatus.Healthy, volume.Status);
        Assert.Equal(4 * Extent, volume.Length);
    }

    [Fact]
    public void MixedSegmentsReadAcrossBoundariesInLogicalOrder()
    {
        var metadata = $$"""
            data {
            id = "mixed-data-0123456789abcdef"
            status = ["READ", "WRITE", "VISIBLE"]
            segment_count = 2
            segment2 {
            start_extent = 1
            extent_count = 4
            {{Stripe}}
            }
            segment1 {
            start_extent = 0
            extent_count = 1
            type = "striped"
            stripe_count = 1
            stripes = ["pv0", 0]
            }
            }
            """;
        var left = Image(0, metadata);
        var right = Image(1, metadata);
        left[Data + Extent - 1] = 9;
        right[Data + Extent] = 10;
        left[Data + Extent] = 11;
        using var first = OpenDisk(left);
        using var second = OpenDisk(right);
        var volume = Assert.Single(Discover(first, second).GetLogicalVolumes());
        Assert.Equal(5 * Extent, volume.Length);
        using var stream = volume.Open();
        Assert.False(stream.CanWrite);
        stream.Position = Extent - 1;
        var bytes = stream.ReadExactly(Chunk + 2);
        Assert.Equal(9, bytes[0]);
        Assert.Equal(10, bytes[1]);
        Assert.Equal(11, bytes[Chunk + 1]);
    }

    [Theory]
    [InlineData(Raid0)]
    [InlineData(Raid1)]
    public void InlineComponentNamesResolveWithoutDependingOnDeclarationOrder(string layout)
    {
        var metadata = Volumes(layout);
        var start = metadata.IndexOf('[', metadata.IndexOf(layout == Raid0 ? "raid0_lvs" : "raids", StringComparison.Ordinal));
        var end = metadata.IndexOf(']', start);
        metadata = metadata[..start] + metadata[start..end].Replace("\r", "").Replace("\n", "") + metadata[end..];
        using var first = OpenDisk(Image(0, metadata, layout == Raid1));
        using var second = OpenDisk(Image(1, metadata, layout == Raid1));
        var volume = Assert.Single(Discover(first, second).GetLogicalVolumes());
        Assert.Equal(VolumeStatus.Healthy, volume.Status);
    }

    [Fact]
    public void MetadataOutsidePartitionIsRejectedBeforeReadingIt()
    {
        var image = Image(0, Volumes(Stripe));
        const int label = Partition + 512;
        WriteBytesLittleEndian(ulong.MaxValue, image, label + 112);
        WriteBytesLittleEndian(PhysicalVolume.CalcCrc(image.AsSpan(label + 20, 492)), image, label + 16);
        using var disk = OpenDisk(image);
        var manager = Discover(disk);
        Assert.Throws<IOException>(() => manager.GetLogicalVolumes());
        Assert.True(disk.Content.CanRead);
    }

    [Fact]
    public void ConflictingMetadataFailsRegardlessOfInputOrder()
    {
        var metadata = Volumes(Raid0);
        using var first = OpenDisk(Image(0, metadata));
        using var second = OpenDisk(Image(1, metadata.Replace("stripe_size = 8", "stripe_size = 16")));
        Assert.Equal(VolumeStatus.Failed, Assert.Single(Discover(first, second).GetLogicalVolumes()).Status);
        Assert.Equal(VolumeStatus.Failed, Assert.Single(Discover(second, first).GetLogicalVolumes()).Status);
    }

    [Fact]
    public void UnsupportedSegmentDoesNotHideLinearSiblingOrPublishItsComponents()
    {
        var metadata = Volumes(Raid0.Replace("raid0", "other")) + Linear("other", 'z', 0, 3, 1, true);
        using var first = OpenDisk(Image(0, metadata));
        using var second = OpenDisk(Image(1, metadata));
        var volumes = Discover(first, second).GetLogicalVolumes();
        Assert.Equal(2, volumes.Length);
        var failed = Assert.Single(volumes, v => v.Status == VolumeStatus.Failed);
        Assert.Throws<NotSupportedException>(() => failed.Open());
        var linear = Assert.Single(volumes, v => v.Status == VolumeStatus.Healthy);
        using var stream = linear.Open();
        Assert.Equal(Extent, stream.Length);
        Assert.True(stream.CanWrite);
        stream.WriteByte(0x5a);
        first.Content.Position = Data + 3 * Extent;
        Assert.Equal(0x5a, first.Content.ReadByte());
    }

    [Theory]
    [InlineData(Raid0, "stripe_size = 8", "stripe_size = 0")]
    [InlineData(Raid0, "stripe_size = 8", "stripe_size = 8\ndevice_count = 0")]
    [InlineData(Raid0, "stripe_size = 8", "stripe_size = 8\nstripe_size = 8")]
    [InlineData(Raid0, "stripe_size = 8", "stripe_size = 128")]
    [InlineData(Raid0, "stripe_count = 2", "stripe_count = 3")]
    [InlineData(Raid0, "\"data_rimage_1\"", "\"missing\"")]
    [InlineData(Raid0, "\"data_rimage_1\"", "\"data\"")]
    [InlineData(Raid0, "\"data_rimage_1\"", "\"data_rimage_0\"")]
    [InlineData(Raid0, "extent_count = 4", "extent_count = 2")]
    [InlineData(Stripe, "stripe_size = 8", "")]
    [InlineData(Stripe, "stripe_size = 8", "stripe_size = -1")]
    [InlineData(Stripe, "stripe_size = 8", "stripe_size = 18446744073709551616")]
    [InlineData(Stripe, "\"pv0\", 1", "\"pv1\", 2")]
    [InlineData(Stripe, "\"pv0\", 1", "\"pv0\", -1")]
    [InlineData(Stripe, "\"pv0\", 1", "\"pv0\"")]
    [InlineData(Raid1, "\"pv0\", 1", "\"pv0\", 0")]
    [InlineData(Stripe, "stripe_count = 2", "stripe_count = 1")]
    [InlineData(Stripe, "\"pv0\", 1", "\"pv0\", 3")]
    [InlineData(Stripe, "extent_count = 4", "extent_count = 3")]
    [InlineData(Stripe, "extent_count = 4", "extent_count = 18446744073709551615")]
    [InlineData(Raid1, "device_count = 2", "device_count = 3")]
    [InlineData(Raid1, "region_size = 16", "region_size = 32")]
    [InlineData(Raid1, "\"data_rmeta_1\"", "\"data_rmeta_0\"")]
    [InlineData(Raid1, "\"data_rimage_0\"", "\"data_rmeta_0\"")]
    public void InvalidMappingIsNeverReadable(string layout, string before, string after)
    {
        var metadata = Volumes(layout).Replace(before, after);
        using var first = OpenDisk(Image(0, metadata, layout == Raid1));
        using var second = OpenDisk(Image(1, metadata, layout == Raid1));
        var volume = Assert.Single(Discover(first, second).GetLogicalVolumes());
        Assert.Equal(VolumeStatus.Failed, volume.Status);
        Assert.ThrowsAny<IOException>(() => volume.Open());
    }

    [Theory]
    [InlineData(Stripe)]
    [InlineData(Raid0)]
    [InlineData(Raid1)]
    public void MissingMemberIsReevaluatedAfterAddDisk(string layout)
    {
        var metadata = Volumes(layout);
        using var first = OpenDisk(Image(0, metadata, layout == Raid1));
        using var second = OpenDisk(Image(1, metadata, layout == Raid1));
        var manager = Discover(first);
        var missing = Assert.Single(manager.GetLogicalVolumes());
        Assert.Equal(VolumeStatus.Failed, missing.Status);
        Assert.ThrowsAny<IOException>(() => missing.Open());
        manager.AddDisk(second);
        var complete = Assert.Single(manager.GetLogicalVolumes());
        Assert.Equal(VolumeStatus.Healthy, complete.Status);
        using var stream = complete.Open();
        Assert.Equal(0, stream.ReadByte());
    }

    [Fact]
    public void CleanBitmapsWithDifferentMirrorGenerationsAreNotSufficient()
    {
        var metadata = Volumes(Raid1);
        using var first = OpenDisk(Image(0, metadata, true));
        var other = Image(1, metadata, true);
        WriteBytesLittleEndian(22UL, other, Data + 16);
        WriteBytesLittleEndian(22UL, other, Data + 4096 + 24);
        using var second = OpenDisk(other);
        var volume = Assert.Single(Discover(first, second).GetLogicalVolumes());
        Assert.Equal(VolumeStatus.Failed, volume.Status);
        Assert.Contains("generations", Assert.Throws<IOException>(() => volume.Open()).Message);
    }

    [Theory]
    [InlineData(0)] // magic
    [InlineData(12)] // wrong member position
    [InlineData(16)] // event generation
    [InlineData(24)] // failed devices
    [InlineData(32)] // incomplete recovery
    [InlineData(40)] // incomplete resynchronization
    [InlineData(60)] // active reshape
    [InlineData(96)] // data offset
    [InlineData(120)] // extended failure mask
    [InlineData(144)] // incompatible feature
    [InlineData(4096 + 4)] // bitmap version
    [InlineData(4096 + 24)] // stale bitmap
    [InlineData(4096 + 48)] // bitmap state
    [InlineData(4096 + 256)] // dirty region
    public void RejectsUncertainMirrorEvenWhenFirstLegLooksClean(int field)
    {
        var metadata = Volumes(Raid1);
        using var first = OpenDisk(Image(0, metadata, true));
        var other = Image(1, metadata, true);
        other[Data + field] ^= 1;
        using var second = OpenDisk(other);
        var volume = Assert.Single(Discover(first, second).GetLogicalVolumes());
        Assert.Equal(VolumeStatus.Failed, volume.Status);
        Assert.ThrowsAny<IOException>(() => volume.Open());
    }

    private static Disk OpenDisk(byte[] image) => new(new MemoryStream(image), Ownership.Dispose);

    /// <summary>Builds one member of a small synchronized mirror for command-line tests.</summary>
    internal static byte[] Raid1Member(int member) => Image(member, Volumes(Raid1), mirror: true);

    private static VolumeManager Discover(params Disk[] disks)
    {
        DiscUtils.Lvm.Formats.Register();
        var manager = new VolumeManager();
        foreach (var disk in disks)
        {
            manager.AddDisk(disk);
        }

        return manager;
    }

    private static string Volumes(string layout)
    {
        var mirror = layout == Raid1;
        var main = Volume("data", 'c', true, mirror ? 2 : 4, layout);
        if (layout == Stripe)
        {
            return main;
        }

        var images = Linear("data_rimage_0", 'd', 0, 1, 2) + Linear("data_rimage_1", 'e', 1, 1, 2);
        return main + images + (mirror ? Linear("data_rmeta_0", 'f', 0, 0, 1) + Linear("data_rmeta_1", 'g', 1, 0, 1) : "");
    }

    private static string Linear(string name, char id, int pv, int start, int count, bool visible = false) =>
        Volume(name, id, visible, count, $"""
            type = "striped"
            stripe_count = 1
            stripes = [
                "pv{pv}", {start}
            ]
            """);

    private static string Volume(string name, char id, bool visible, int count, string layout) => $$"""
        {{name}} {
        id = "{{new string(id, 32)}}"
        status = ["READ", "WRITE"{{(visible ? ", \"VISIBLE\"" : "")}}]
        segment_count = 1
        segment1 {
        start_extent = 0
        extent_count = {{count}}
        {{layout}}
        }
        }

        """;

    // One small MBR partition per disk with a label, a committed metadata area and four PEs.
    private static byte[] Image(int member, string volumes, bool mirror = false)
    {
        var image = new byte[Data + 4 * Extent];
        image[450] = 0x8e;
        WriteBytesLittleEndian(Partition / 512, image, 454);
        WriteBytesLittleEndian((image.Length - Partition) / 512, image, 458);
        WriteBytesLittleEndian((ushort)0xaa55, image, 510);
        const int label = Partition + 512;
        Encoding.ASCII.GetBytes("LABELONE").CopyTo(image, label);
        WriteBytesLittleEndian(1UL, image, label + 8);
        WriteBytesLittleEndian(32, image, label + 20);
        Encoding.ASCII.GetBytes("LVM2 001").CopyTo(image, label + 24);
        Encoding.ASCII.GetBytes((member == 0 ? Pv0 : Pv1).Replace("-", "")).CopyTo(image, label + 32);
        WriteBytesLittleEndian(5UL * Extent, image, label + 64);
        WriteBytesLittleEndian((ulong)Extent, image, label + 72);
        WriteBytesLittleEndian(4096UL, image, label + 104);
        WriteBytesLittleEndian(Extent - 4096UL, image, label + 112);
        WriteBytesLittleEndian(PhysicalVolume.CalcCrc(image.AsSpan(label + 20, 492)), image, label + 16);

        var text = Encoding.ASCII.GetBytes($$"""
            vg {
            id = "testgroup"
            seqno = 2
            extent_size = 32
            physical_volumes {
            pv0 {
            id = "{{Pv0}}"
            pe_start = 32
            pe_count = 4
            }
            pv1 {
            id = "{{Pv1}}"
            pe_start = 32
            pe_count = 4
            }
            }
            logical_volumes {
            {{volumes}}
            }
            }
            """);
        const int area = Partition + 4096;
        Encoding.ASCII.GetBytes(" LVM2 x[5A%r0N*>").CopyTo(image, area + 4);
        WriteBytesLittleEndian(1, image, area + 20);
        WriteBytesLittleEndian(4096UL, image, area + 24);
        WriteBytesLittleEndian(Extent - 4096UL, image, area + 32);
        WriteBytesLittleEndian(512UL, image, area + 40);
        WriteBytesLittleEndian((ulong)text.Length, image, area + 48);
        WriteBytesLittleEndian(PhysicalVolume.CalcCrc(text), image, area + 56);
        WriteBytesLittleEndian(PhysicalVolume.CalcCrc(image.AsSpan(area + 4, 508)), image, area);
        text.CopyTo(image, area + 512);
        if (mirror)
        {
            WriteMirrorMetadata(image, member);
        }

        return image;
    }

    // Linux dm-raid 1.9 extensions, followed by a little-endian v4 bitmap at 4 KiB.
    private static void WriteMirrorMetadata(byte[] image, int member)
    {
        WriteBytesLittleEndian(0x64526d44, image, Data);
        WriteBytesLittleEndian(1, image, Data + 4);
        WriteBytesLittleEndian(2, image, Data + 8);
        WriteBytesLittleEndian(member, image, Data + 12);
        WriteBytesLittleEndian(21UL, image, Data + 16);
        WriteBytesLittleEndian(ulong.MaxValue, image, Data + 32);
        WriteBytesLittleEndian(ulong.MaxValue, image, Data + 40);
        WriteBytesLittleEndian(1, image, Data + 48);
        WriteBytesLittleEndian(ulong.MaxValue, image, Data + 64);
        WriteBytesLittleEndian(1, image, Data + 72);
        WriteBytesLittleEndian(64UL, image, Data + 88);
        WriteBytesLittleEndian(64UL, image, Data + 112);
        const int bitmap = Data + 4096;
        WriteBytesLittleEndian(0x6d746962, image, bitmap);
        WriteBytesLittleEndian(4, image, bitmap + 4);
        WriteBytesLittleEndian(21UL, image, bitmap + 24);
        WriteBytesLittleEndian(20UL, image, bitmap + 32);
        WriteBytesLittleEndian(64UL, image, bitmap + 40);
        WriteBytesLittleEndian(8192, image, bitmap + 52);
        image[bitmap + 256] = 0xf0; // Padding bits are outside the four regions.
    }
}
