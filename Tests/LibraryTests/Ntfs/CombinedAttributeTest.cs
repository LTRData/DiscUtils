using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class CombinedAttributeTest
{
    [Fact]
    public async Task MutationsPreserveUnitsAndAccountingAcrossRemount()
    {
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        using var stream = fs.OpenFile("sample", FileMode.CreateNew, FileAccess.ReadWrite,
            new NewFileOptions(true, false, null));
        int cluster = (int)fs.ClusterSize;
        int unit = 16 * cluster;
        var expected = new byte[3 * unit + 137];
        stream.SetLength(expected.Length);
        stream.Flush();
        var owner = fs.GetFile(fs.GetDirectoryEntry("sample")!.Value.Reference);
        var attribute = owner.GetAttribute(AttributeType.Data, null);
        attribute.Flags |= AttributeFlags.Sparse;
        owner.MarkMftRecordDirty();
        owner.UpdateRecordInMft();
        long used = fs.UsedSpace;

        async Task Check(int stored, int initialized)
        {
            await stream.FlushAsync();
            using var copy = NtfsTestVolume.RemountReadOnly(image);
            var file = copy.GetFile(copy.GetDirectoryEntry("sample")!.Value.Reference);
            var data = file.GetAttribute(AttributeType.Data, null);
            Assert.Equal(AttributeFlags.Compressed | AttributeFlags.Sparse, data.Flags);
            Assert.Equal(expected.Length, data.Length);
            Assert.Equal(initialized, data.PrimaryRecord.InitializedDataLength);
            Assert.Equal(stored * cluster, data.CompressedDataSize);
            Assert.Equal(stored, copy.GetAllocatedClustersCount("sample"));
            Assert.Equal(used + stored * cluster, copy.UsedSpace);
            var mapped = data.GetClusters().SelectMany(r =>
                Enumerable.Range(0, checked((int)r.Count)).Select(i => r.Offset + i)).ToArray();
            Assert.Equal(stored, mapped.Distinct().Count());
            Assert.All(mapped, lcn => Assert.True(copy.IsClusterInUse(lcn)));
            Assert.Equal(expected, copy.ReadAllBytes("sample"));
            using var read = copy.OpenFile("sample", FileMode.Open, FileAccess.Read);
            var actual = new byte[expected.Length];
            await read.ReadExactlyAsync(actual.AsMemory());
            Assert.Equal(expected, actual);
        }

        var raw = new byte[unit];
        new Random(215).NextBytes(raw);
        raw.CopyTo(expected, unit);
        stream.Position = unit;
        stream.Write(raw, 0, unit);
        expected.AsSpan(2 * unit).Fill(42);
        await stream.WriteAsync(expected.AsMemory(2 * unit));
        await Check(18, expected.Length);

        stream.Position = 2 * unit + 5;
        stream.WriteByte(9);
        expected[2 * unit + 5] = 9;
        stream.Position = unit + 3;
        stream.Clear(7);
        Array.Clear(expected, unit + 3, 7);
        await Check(18, expected.Length);

        stream.Position = unit;
        await stream.ClearAsync(unit, default);
        Array.Clear(expected, unit, unit);
        await Check(2, expected.Length);
        int retained = 2 * unit + 17;
        stream.SetLength(retained);
        Array.Resize(ref expected, retained);
        await Check(1, retained);
        stream.SetLength(4 * unit);
        Array.Resize(ref expected, 4 * unit);
        await Check(1, retained);
    }
}
