//
// Copyright (c) 2027, LTR Data
//
// Permission is hereby granted, free of charge, to any person obtaining a
// copy of this software and associated documentation files (the "Software"),
// to deal in the Software without restriction, including without limitation
// the rights to use, copy, modify, merge, publish, distribute, sublicense,
// and/or sell copies of the Software, and to permit persons to whom the
// Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.
//

using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.Fat;
using DiscUtils.Streams;

namespace LibraryTests.Fat;

public sealed class FatAllocationTableTest
{
    private const int SectorSize = 512;

    [Theory]
    [InlineData(0x00, false)]
    [InlineData(0x09, true)]
    [InlineData(0x80, false)]
    [InlineData(0x80, true)]
    [InlineData(0x81, false)]
    [InlineData(0x81, true)]
    public async Task Fat32ReadsAndFlushesOnlySelectedCopies(int flags, bool asynchronous)
    {
        using var image = new SparseMemoryStream();
        var (first, second) = FormatFat32(image, flags);
        var mirrored = (flags & 0x80) == 0;
        var active = mirrored ? 0 : flags & 0x0F;

        // Give the inactive table a distinct chain. A flush must preserve the entire inactive sector.
        var inactive = active == 0 ? second : first;
        image.Position = inactive + 3 * sizeof(uint);
        image.WriteByte(7);
        var original = ReadSector(image, inactive);

        using (var fs = new FatFileSystem(image))
        {
            Assert.Equal(0u, fs.Fat.GetNext(3));
            Assert.Equal(mirrored, fs.MirrorFat);
            Assert.Equal((byte)active, fs.ActiveFat);
            fs.Fat.SetEndOfChain(3);
            if (asynchronous)
            {
                await fs.Fat.FlushAsync(CancellationToken.None);
            }
            else
            {
                fs.Fat.Flush();
            }
        }

        var selected = ReadSector(image, active == 0 ? first : second);
        Assert.Equal(0x0FFFFFFFu, BinaryPrimitives.ReadUInt32LittleEndian(selected.AsSpan(12)));
        Assert.Equal(mirrored ? selected : original, ReadSector(image, inactive));
        using var reopened = new FatFileSystem(image);
        Assert.True(reopened.Fat.IsEndOfChain(reopened.Fat.GetNext(3)));
    }

    [Fact]
    public void Fat32FileReadFollowsTheSecondTableAfterReopen()
    {
        using var image = new SparseMemoryStream();
        var (first, _) = FormatFat32(image, 0x81);
        byte[] content;
        long start;
        using (var fs = new FatFileSystem(image))
        {
            content = new byte[fs.ClusterSize + 1];
            content[content.Length - 1] = 0x42;
            fs.WriteAllBytes("CHAIN.BIN", content);
            start = fs.PathToClusters("CHAIN.BIN").First().Offset;
        }

        // Make the same chain terminate early in copy zero.
        image.Position = first + start * sizeof(uint);
        image.Write([0xFF, 0xFF, 0xFF, 0x0F], 0, sizeof(uint));
        using DiscFileSystem reopened = new FatFileSystem(image);
        Assert.Equal(content, reopened.ReadAllBytes("CHAIN.BIN"));
    }

    [Theory]
    [InlineData(0x82)]
    [InlineData(0x88)]
    public void Fat32RejectsMissingActiveCopy(int flags)
    {
        using var image = new SparseMemoryStream();
        FormatFat32(image, flags);
        Assert.Throws<InvalidFileSystemException>(() => new FatFileSystem(image));
    }

    [Fact]
    public void FatCopiesCannotExtendBeyondDeclaredVolume()
    {
        using var image = new SparseMemoryStream();
        FormatFat32(image, 0x81);
        image.Position = 32;
        image.Write([32, 0, 0, 0], 0, sizeof(uint));
        Assert.Throws<InvalidFileSystemException>(() => new FatFileSystem(image));
    }

    private static (long First, long Second) FormatFat32(Stream image, int flags)
    {
        const int sectors = 1024 * 1024;
        image.SetLength(sectors * (long)SectorSize);
        using var fs = FatFileSystem.FormatPartition(image, null, new Geometry(1024, 255, 63), 0, sectors, 0);
        Assert.Equal(FatType.Fat32, fs.FatVariant);
        Assert.Equal(2, fs.FatCount);
        image.Position = 40;
        image.WriteByte((byte)flags);
        var first = fs.ReservedSectorCount * (long)SectorSize;
        return (first, first + fs.FatSize * SectorSize);
    }

    private static byte[] ReadSector(Stream image, long position)
    {
        image.Position = position;
        return image.ReadExactly(SectorSize);
    }

    [Theory]
    [InlineData(512, 341)]
    [InlineData(1024, 682)]
    [InlineData(1536, 1024)]
    [InlineData(4096, 2730)]
    public void Fat12CountsEveryCompleteEntry(int bytes, int expected)
    {
        var fat = new FatBuffer(FatType.Fat12, new byte[bytes], SectorSize);
        Assert.Equal(expected, fat.NumEntries);
        fat.SetEndOfChain((uint)expected - 1);
        Assert.True(fat.IsEndOfChain(fat.GetNext((uint)expected - 1)));
    }

    [Theory]
    [InlineData(338, false)]
    [InlineData(339, true)]
    public void Fat12FinalPackedEntryRequiresADataCluster(int dataClusters, bool available)
    {
        // Boot sector, two one-sector tables and one fixed root directory sector.
        var bytes = new byte[(4 + dataClusters) * SectorSize];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(11), SectorSize);
        bytes[13] = 1;
        bytes[14] = 1;
        bytes[16] = 2;
        bytes[17] = 16;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(19), (ushort)(4 + dataClusters));
        bytes[21] = 0xF8;
        bytes[22] = 1;
        bytes[510] = 0x55;
        bytes[511] = 0xAA;

        // Entries 2 through 339 are occupied. Entry 340 fits in the final two bytes.
        var fat = Enumerable.Repeat((byte)0xFF, SectorSize).ToArray();
        fat[0] = 0xF8;
        fat[510] = 0;
        fat[511] = 0xA0;
        fat.CopyTo(bytes, SectorSize);
        fat.CopyTo(bytes, 2 * SectorSize);
        using var image = new MemoryStream(bytes);
        using (var fs = new FatFileSystem(image))
        {
            Assert.Equal(available, fs.Fat.TryGetFreeCluster(out var cluster));
            if (!available)
            {
                return;
            }

            Assert.Equal(340u, cluster);
            fs.WriteAllBytes("LAST.BIN", [0x42]);
        }

        Assert.Equal(0x42, bytes[bytes.Length - SectorSize]);
        Assert.Equal(0xAF, bytes[2 * SectorSize - 1]);
        Assert.Equal(0xAF, bytes[3 * SectorSize - 1]);
        using var reopened = new FatFileSystem(image);
        Assert.Equal([0x42], reopened.ReadAllBytes("LAST.BIN"));
        Assert.False(reopened.Fat.TryGetFreeCluster(out _));
    }
}
