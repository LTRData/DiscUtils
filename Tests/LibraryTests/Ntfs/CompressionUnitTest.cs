using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class CompressionUnitTest
{
    private static void CreateCompressed(NtfsFileSystem fs, int length)
    {
        using var stream = fs.OpenFile("file", FileMode.CreateNew, FileAccess.ReadWrite,
            new NewFileOptions(true, false, null));
        stream.SetLength(length);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(0, 4)]
    [InlineData(1, 4)]
    [InlineData(2, 4)]
    public async Task WritesCurrentUnit(int overload, int units)
    {
        using var image = new SparseMemoryStream();
        byte[] expected;
        using (var fs = NtfsTestVolume.Format(image))
        {
            int unit = (int)fs.ClusterSize * 16;
            expected = Enumerable.Repeat((byte)41, unit * units).ToArray();
            if (units == 4)
            {
                var noise = new byte[unit];
                new Random(313).NextBytes(noise);
                noise.CopyTo(expected, unit);
                Array.Clear(expected, 2 * unit, unit);
                for (int i = 3 * unit; i < expected.Length; i++)
                    expected[i] = 92;
            }

            var source = new byte[expected.Length + 7];
            expected.CopyTo(source, 7);
            CreateCompressed(fs, expected.Length);
            using var stream = NtfsTestVolume.OpenData(fs, "file", out var buffer);
            switch (overload)
            {
                case 0: buffer.Write(0, source, 7, expected.Length); break;
                case 1: buffer.Write(0, source.AsSpan(7)); break;
                case 2: await buffer.WriteAsync(0, source.AsMemory(7), default); break;
            }
        }

        using var reopened = new NtfsFileSystem(image);
        Assert.Equal(expected, reopened.ReadAllBytes("file"));
        Assert.Equal(units == 1 ? 1 : 18, reopened.GetAllocatedClustersCount("file"));
    }
}
