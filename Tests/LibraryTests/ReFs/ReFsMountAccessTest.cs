using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.DeduplicationRole;
using DiscUtils.ReFs;
using DiscUtils.ReFs.Entries;
using LibraryTests.Dataset;
using static LibraryTests.ReFs.ReFsFixtureTest;

namespace LibraryTests.ReFs;

public class ReFsMountAccessTest
{
    [FixtureTheory("w2025-dedup")]
    [InlineData(true)]
    [InlineData(false)]
    public void LogicalReadersRejectUnreadableDedupMetadata(bool transparent)
    {
        using var fs = OpenVolume("w2025-dedup", out var image, new ReFsFileSystemOptions { ReadDeduplicatedFiles = transparent });
        using (image)
        using (var generic = new DedupFileSystemReader(fs))
        {
            // Replace only the parsed entry in this private mount's directory cache. The image and store stay read-only.
            _ = ((ReFsDirectory)fs.Real.Resolve("")).AllEntries;
            var directory = (ReFsDirectory)fs.Real.Resolve("d");
            var entries = (Dictionary<string, ReFsDirEntry>)directory.AllEntries;
            var healthy = entries["withads.bin"].Entry;
            Assert.Equal(0x80000013u, healthy.StoredReparseTag);
            var point = Assert.IsType<ReFsReparsePointDto>(healthy.Reparse);
            long id = long.MinValue;
            foreach (var broken in new[] { healthy with { Reparse = null }, healthy with { StoredReparseTag = 0 },
                         healthy with { StoredReparseTag = 0, Attributes = 0, Reparse = null }, healthy with { Reparse = point with { Tag = 1 } },
                         healthy with { Reparse = point with { Data = [] } } })
            {
                entries["withads.bin"] = new ReFsDirEntry(broken, ++id);
                const string path = "d/withads.bin";
                if (broken.Reparse?.Tag != broken.StoredReparseTag)
                    Assert.Throws<ReFsFormatException>(() => fs.GetReparsePoint(path));

                Assert.ThrowsAny<IOException>(() => generic.OpenRead(path));
                if (transparent)
                    Assert.ThrowsAny<IOException>(() => fs.OpenFile(path, FileMode.Open, FileAccess.Read));
                else
                {
                    using var raw = fs.OpenFile(path, FileMode.Open, FileAccess.Read);
                    Assert.Equal(0, raw.ReadByte());
                }
                using var ads = generic.OpenRead(path + ":ads");
                Assert.Equal(100000L, ads.Length);
                using var other = generic.OpenRead("d/small.bin");
                Assert.Equal(201, other.ReadByte());
            }
        }
    }

    [FixtureTheory("w2025-dedup")]
    [InlineData("d/withads.bin")]
    [InlineData(@"d\withads.bin")]
    public void NamedStreamMetadataMatchesOpenedContent(string path)
    {
        using var fs = OpenVolume("w2025-dedup", out var image);
        using (image)
        {
            foreach (var suffix in new[] { "", ":", "::$DATA", ":ads", ":ADS:$DATA" })
            {
                var name = path + suffix;
                long length = suffix.IndexOf("ads", StringComparison.OrdinalIgnoreCase) >= 0 ? 100000 : 1048576;
                Assert.True(fs.FileExists(name));
                Assert.True(fs.GetFileInfo(name).Exists);
                Assert.Equal(length, fs.GetFileLength(name));
                Assert.Equal(length, fs.GetFileInfo(name).Length);
                using var data = fs.OpenFile(name, FileMode.Open, FileAccess.Read);
                Assert.Equal(length, data.Length);
            }
            Assert.False(fs.FileExists(path + ":missing"));
            Assert.False(fs.GetFileInfo(path + ":missing").Exists);
            Assert.Throws<FileNotFoundException>(() => fs.GetFileLength(path + ":missing"));
        }
    }

    [FixtureFact("w2025-dedup")]
    public void DirectMountUsesValidBackupAndBorrowsSource()
    {
        using var image = DatasetImage.Open(ReFsDataset.ReFs.Image("w2025-dedup")!);
        DiscUtils.ReFs.Formats.Register();
        using var source = image.OpenVolume("ReFS");
        byte[] backup = new byte[4096];
        source.Position = 0;
        Assert.Equal(backup.Length, source.Read(backup, 0, backup.Length));
        Array.Resize(ref backup, BitConverter.ToInt32(backup, 0x20));
        using var device = new SectorZeroReadError(source, backup);
        foreach (var open in new Func<Stream, ReFsFileSystem>[] { s => new ReFsFileSystem(s),
                     s => new ReFsFileSystem(s, (FileSystemParameters?)null), s => new ReFsFileSystem(s, new ReFsFileSystemOptions()) })
        {
            using var fs = open(device);
            Assert.Equal(new Version(3, 14), fs.FormatVersion);
            fs.Dispose();
            Assert.Throws<ObjectDisposedException>(() => fs.OpenFile("d/small.bin", FileMode.Open, FileAccess.Read));
            foreach (var stream in new[] { "", "ads", ":snapshot" })
                Assert.Throws<ObjectDisposedException>(() => fs.OpenStream("d/withads.bin", stream));
            Assert.True(source.CanRead);
        }
    }

    private sealed class SectorZeroReadError(Stream source, byte[] backup) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => source.Length;
        public override long Position { get => source.Position; set => source.Position = value; }
        public override long Seek(long offset, SeekOrigin origin) => source.Seek(offset, origin);
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Position == 0) throw new IOException("Sector zero unavailable");
            if (Position != Length - backup.Length || count != backup.Length) return source.Read(buffer, offset, count);
            Array.Copy(backup, 0, buffer, offset, count);
            Position += count;
            return count;
        }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
