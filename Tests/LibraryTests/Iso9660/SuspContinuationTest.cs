using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using DiscUtils.Iso9660;

namespace LibraryTests.Iso9660;

/// <summary>
/// Tests of the continuation areas of system use fields (SUSP section 5.1, "CE"), on images whose root directory is
/// rewritten to have Rock Ridge fields, since <see cref="CDBuilder"/> does not write any.
/// </summary>
public class SuspContinuationTest
{
    private const int SectorSize = 2048;

    [Fact]
    public void ReadsChainOfContinuationAreas()
    {
        var image = CreateImage(
            rootContinuation: area => [.. RockRidge()],
            fileContinuation: (first, second) => [.. AlternateName("long ", continues: true), .. Continuation(second, 64)],
            secondFileContinuation: first => AlternateName("name.txt", continues: false));

        using var reader = new CDReader(new MemoryStream(image), joliet: false);

        Assert.Equal(Iso9660Variant.RockRidge, reader.ActiveVariant);
        Assert.Equal(image.Length / SectorSize, reader.TotalSectors);
        Assert.Equal(["B.TXT", "long name.txt"], reader.GetFiles("").Select(Path.GetFileName).OrderBy(name => name, StringComparer.Ordinal));
    }

    [Fact]
    public void RootContinuationAreaThatContinuesInItselfIsInvalid()
    {
        var image = CreateImage(
            rootContinuation: area => [.. RockRidge(), .. Continuation(area, SectorSize)],
            fileContinuation: (first, second) => [],
            secondFileContinuation: first => []);

        AssertInvalid(image);
    }

    [Fact]
    public void FileContinuationAreaThatContinuesInItselfIsInvalid()
    {
        var image = CreateImage(
            rootContinuation: area => [.. RockRidge()],
            fileContinuation: (first, second) => Continuation(first, 28),
            secondFileContinuation: first => []);

        AssertInvalid(image);
    }

    [Fact]
    public void ContinuationAreasThatContinueInEachOtherAreInvalid()
    {
        var image = CreateImage(
            rootContinuation: area => [.. RockRidge()],
            fileContinuation: (first, second) => Continuation(second, 28),
            secondFileContinuation: first => Continuation(first, 28));

        AssertInvalid(image);
    }

    /// <summary>Asserts that listing the root fails with invalid data, instead of not ending.</summary>
    private static void AssertInvalid(byte[] image)
    {
        using var stream = new BudgetedStream(image);

        Assert.Throws<InvalidDataException>(() =>
        {
            using var reader = new CDReader(stream, joliet: false);
            return reader.GetFiles("").ToArray();
        });
    }

    /// <summary>
    /// Creates an image with two files. The system use fields of the root directory and of the first file continue in areas
    /// that start at a sector of their own. The delegates get the sectors of the areas and give their fields.
    /// </summary>
    private static byte[] CreateImage(Func<int, byte[]> rootContinuation, Func<int, int, byte[]> fileContinuation, Func<int, byte[]> secondFileContinuation)
    {
        var builder = new CDBuilder { UseJoliet = false };
        builder.AddFile("A.TXT", [1]);
        builder.AddFile("B.TXT", [2]);

        using var built = new MemoryStream();
        builder.Build(built);

        var rootArea = (int)((built.Length + SectorSize - 1) / SectorSize);
        var firstArea = rootArea + 1;
        var secondArea = rootArea + 2;

        var image = new byte[(rootArea + 3) * SectorSize];
        built.ToArray().CopyTo(image, 0);

        // The Volume Space Size of the primary volume descriptor includes the areas
        BothEndian(rootArea + 3).CopyTo(image, 0x8000 + 80);

        rootContinuation(rootArea).CopyTo(image, rootArea * SectorSize);
        fileContinuation(firstArea, secondArea).CopyTo(image, firstArea * SectorSize);
        secondFileContinuation(firstArea).CopyTo(image, secondArea * SectorSize);

        // The record of the root directory in the primary volume descriptor has the sector of its records
        var root = image.AsSpan((int)BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(0x8000 + 156 + 2)) * SectorSize, SectorSize);
        var records = root.ToArray();
        root.Clear();

        var to = 0;
        var index = 0;
        for (var from = 0; records[from] != 0; from += records[from], index++)
        {
            byte[] fields = index switch
            {
                0 => [(byte)'S', (byte)'P', 7, 1, 0xBE, 0xEF, 0, .. Continuation(rootArea, SectorSize), 0],
                2 => Continuation(firstArea, 64),
                _ => [],
            };

            records.AsSpan(from, records[from]).CopyTo(root[to..]);
            fields.CopyTo(root[(to + records[from])..]);
            root[to] = (byte)(records[from] + fields.Length);
            to += root[to];
        }

        Assert.Equal(4, index);

        return image;
    }

    private static byte[] RockRidge()
        => [(byte)'E', (byte)'R', 18, 1, 10, 0, 0, 1, .. Encoding.ASCII.GetBytes("RRIP_1991A")];

    private static byte[] AlternateName(string name, bool continues)
        => [(byte)'N', (byte)'M', (byte)(5 + name.Length), 1, (byte)(continues ? 1 : 0), .. Encoding.ASCII.GetBytes(name)];

    /// <summary>Creates a field for a continuation area at the start of a sector.</summary>
    private static byte[] Continuation(int sector, int length)
        => [(byte)'C', (byte)'E', 28, 1, .. BothEndian(sector), .. BothEndian(0), .. BothEndian(length)];

    private static byte[] BothEndian(int value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(4), value);
        return bytes;
    }

    /// <summary>
    /// Image that throws <see cref="BudgetExceededException"/> after far more seeks and reads than listing its root takes,
    /// so that a loop in the reader ends.
    /// </summary>
    private sealed class BudgetedStream(byte[] image) : MemoryStream(image, writable: false)
    {
        private const int Budget = 10_000;

        private int _operations;

        public override long Position
        {
            get => base.Position;
            set
            {
                Spend();
                base.Position = value;
            }
        }

        public override long Seek(long offset, SeekOrigin loc)
        {
            Spend();
            return base.Seek(offset, loc);
        }

        // On .NET, Read(Span<byte>) of a derived class forwards to this overload
        public override int Read(byte[] buffer, int offset, int count)
        {
            Spend();
            return base.Read(buffer, offset, count);
        }

        public override int ReadByte()
        {
            Spend();
            return base.ReadByte();
        }

        private void Spend()
        {
            if (++_operations > Budget)
            {
                throw new BudgetExceededException();
            }
        }
    }

    private sealed class BudgetExceededException() : Exception("The image was sought and read more often than its budget allows");
}
