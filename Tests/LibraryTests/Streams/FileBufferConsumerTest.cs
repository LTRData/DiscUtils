using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.Btrfs;
using DiscUtils.Ext;
using DiscUtils.Iso9660;
using DiscUtils.OpticalDisk;
using DiscUtils.SquashFs;
using DiscUtils.Streams;
using DiscUtils.Udf;
using DiscUtils.Xfs;

namespace LibraryTests.Streams;

public class FileBufferConsumerTest
{
    [Theory]
    [InlineData("Btrfs", "btrfs.vhdx.gz", "folder/subfolder/compressed")]
    [InlineData("Xfs", "xfs5.vhdx.gz", "folder/file.random")]
    public async Task PartitionedSample(string format, string fixture, string path)
    {
        using var vhdx = Helpers.Helpers.LoadTestDataFileFromGZipFile(format, fixture);
        using var disk = new DiscUtils.Vhdx.Disk(vhdx, Ownership.None);
        using var volume = new VolumeManager(disk).GetLogicalVolumes().Single().Open();
        using DiscFileSystem fs = format == "Btrfs" ? new BtrfsFileSystem(volume) : new XfsFileSystem(volume);
        await CompareFile(fs, path);
    }

    [Fact]
    public async Task ExtSample()
    {
        using var data = Helpers.Helpers.LoadTestDataFileFromGZipFile("Ext", "data.ext4.dat.gz");
        using var fs = new ExtFileSystem(data);
        await CompareFile(fs, "bar/blah.txt");
    }

    [Theory]
    [InlineData("ISO")]
    [InlineData("UDF")]
    [InlineData("SquashFS")]
    public async Task BuiltImage(string format)
    {
        var bytes = new byte[9007];
        new Random(87).NextBytes(bytes);
        using var image = new MemoryStream();
        using var source = new MemoryStream(bytes);
        using DiscFileSystem fs = Build();
        await CompareFile(fs, "FILE.BIN");

        DiscFileSystem Build()
        {
            switch (format)
            {
                case "ISO":
                    var iso = new CDBuilder();
                    iso.AddFile("FILE.BIN", bytes);
                    iso.Build(image);
                    return new CDReader(image, false);
                case "UDF":
                    var udf = new UdfBuilder();
                    udf.AddFile("FILE.BIN", bytes);
                    udf.Build(image);
                    return new UdfReader(image);
                default:
                    var squash = new SquashFileSystemBuilder();
                    squash.AddFile("FILE.BIN", source);
                    squash.Build(image);
                    return new SquashFileSystemReader(image);
            }
        }
    }

    [Fact]
    public async Task Mode2CrossesRawSectorHeaders()
    {
        byte[] raw = new byte[2 * 2352];
        new Random(89).NextBytes(raw);
        using var data = new MemoryStream(raw, false);
        using var disc = new Disc(data, Ownership.None, OpticalFormat.Mode2);
        var file = disc.Content;
        file.Position = 2047;
        byte[] slice = new byte[5];
        Assert.Equal(3, await file.ReadAsync(slice, 1, 3));
        Assert.Equal(new byte[] { 0, raw[24 + 2047], raw[2352 + 24], raw[2352 + 25], 0 }, slice);
        Assert.Equal(2050, file.Position);
    }

    private static async Task CompareFile(DiscFileSystem fs, string path)
    {
        using var sync = fs.OpenFile(path, FileMode.Open, FileAccess.Read);
        using var file = fs.OpenFile(path, FileMode.Open, FileAccess.Read);
        Assert.True(file.Length > 2);
        foreach (long offset in new[] { 1L, Math.Max(0, file.Length - 7), file.Length })
        {
            sync.Position = file.Position = offset;
            sync.Flush();
            await file.FlushAsync();
            Assert.Equal(offset, sync.Position);
            Assert.Equal(offset, file.Position);
            byte[] expected = new byte[513], actual = new byte[513];
            int count = sync.Read(expected, 1, 511);
            Assert.Equal(count, await file.ReadAsync(actual.AsMemory(1, 511)));
            Assert.Equal(expected, actual);
            Assert.Equal(sync.Position, file.Position);
        }
        var token = new CancellationToken(true);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => file.ReadAsync(new byte[1], 0, 1, token));
        Assert.Equal(token, error.CancellationToken);
    }
}
