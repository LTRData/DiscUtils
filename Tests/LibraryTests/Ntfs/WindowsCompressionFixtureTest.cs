using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class WindowsCompressionFixtureTest
{
    // These SHA-256 values, sizes and ranges come from the independent Windows manifests.
    [NtfsDatasetTheory]
    [InlineData("w2016-kitchen", 49152)]
    [InlineData("w2019-kitchen", 49152)]
    [InlineData("w2025-kitchen", 49152)]
    [InlineData("w2025-kitchen-512", 46592)]
    [InlineData("w2025-kitchen-64k", 0)]
    [InlineData("w2025-kitchen-largefrs", 49152)]
    [InlineData("w2028pre-kitchen", 49152)]
    public async Task ReadWindowsCompressionWorkload(string fixture, int combinedStoredSize)
    {
        var path = Path.Combine(Environment.GetEnvironmentVariable("DISCUTILS_DATASET")!, "ntfs", fixture + ".vhdx");
        using var disk = new DiscUtils.Vhdx.Disk(path, FileAccess.Read);
        using var volume = disk.Partitions!.Partitions.Single(p =>
        {
            using var candidate = p.Open();
            return NtfsFileSystem.Detect(candidate);
        }).Open();
        using var fs = new NtfsFileSystem(volume, NtfsJournalMode.Ignore);

        foreach (var codec in new[] { "xpress4k", "xpress8k", "xpress16k", "lzx" })
        {
            string name = "wof/" + codec + ".txt";
            Assert.True(fs.FileExists(name + ":WofCompressedData"));
            await CheckContent(name, 400000, "B294428CFC6A71809DBBD4C7C06D93148624419A4448CB5D5D64E9A4C4F5264B");
        }
        if (combinedStoredSize != 0)
        {
            const string name = "compressed/dir/sparse-compressed.bin";
            var file = fs.GetFile(fs.GetDirectoryEntry(name)!.Value.Reference);
            var data = file.GetAttribute(AttributeType.Data, null);
            Assert.Equal(AttributeFlags.Compressed | AttributeFlags.Sparse, data.Flags);
            Assert.Equal(combinedStoredSize, data.CompressedDataSize);
            using var stream = fs.OpenFile(name, FileMode.Open, FileAccess.Read);
            Assert.Equal(new[] { new StreamExtent(0, 131072), new StreamExtent(262144, 237856) }, stream.Extents);
            await CheckContent(name, 500000, "5B14C462466E453BC154EFDE82A08E31FE623C89427C0147E60AC827B9B25A36");
        }

        async Task CheckContent(string name, int length, string digest)
        {
            foreach (bool asyncIo in new[] { false, true })
            {
                using var source = fs.OpenFile(name, FileMode.Open, FileAccess.Read);
                using var bytes = new MemoryStream();
                if (asyncIo) await source.CopyToAsync(bytes);
                else source.CopyTo(bytes);
                Assert.Equal(length, bytes.Length);
                bytes.Position = 0;
                using var sha = SHA256.Create();
                Assert.Equal(digest, BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", ""));
            }
        }
    }
}
