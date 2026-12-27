//
// Copyright (c) 2017 Bianco Veigel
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
using System.IO;
using DiscUtils.Streams;
using DiscUtils.Vhdx;

namespace LibraryTests.Vhdx;

public class LogReplayTest
{
    [Fact]
    public void ReplayLog()
    {
        using var vhdx = Helpers.Helpers.LoadTestDataFileFromGZipFile("Vhdx", "vhdx-log-replay.vhdx.gz");
        using var diskImage = new DiskImageFile(vhdx, Ownership.Dispose);
        using var disk = new Disk([diskImage], Ownership.Dispose);
        Assert.True(disk.IsPartitioned);
        Assert.Equal(2, disk.Partitions.Count);
    }

    [Fact]
    public void ReplayLogWritableClearsLogGuid()
    {
        using var vhdx = Helpers.Helpers.LoadTestDataFileFromGZipFile("Vhdx", "vhdx-log-replay.vhdx.gz");

        var preGuid1 = ReadHeaderLogGuid(vhdx, 64 * Sizes.OneKiB);
        var preGuid2 = ReadHeaderLogGuid(vhdx, 128 * Sizes.OneKiB);
        Assert.True(preGuid1 != Guid.Empty || preGuid2 != Guid.Empty);

        using (var diskImage = new DiskImageFile(vhdx, Ownership.None))
        {
            Assert.Equal(Guid.Empty, diskImage.Information.FirstHeader.LogGuid);
            Assert.Equal(Guid.Empty, diskImage.Information.SecondHeader.LogGuid);
        }

        Assert.Equal(Guid.Empty, ReadHeaderLogGuid(vhdx, 64 * Sizes.OneKiB));
        Assert.Equal(Guid.Empty, ReadHeaderLogGuid(vhdx, 128 * Sizes.OneKiB));

        using (var diskImage = new DiskImageFile(vhdx, Ownership.None))
        using (var disk = new Disk([diskImage], Ownership.None))
        {
            Assert.True(disk.IsPartitioned);
            Assert.Equal(2, disk.Partitions.Count);
        }
    }

    [Fact]
    public void ReplayLogReadOnlyDoesNotModifyStream()
    {
        byte[] rawBytes;
        using (var vhdx = Helpers.Helpers.LoadTestDataFileFromGZipFile("Vhdx", "vhdx-log-replay.vhdx.gz"))
        using (var tmp = new MemoryStream())
        {
            vhdx.CopyTo(tmp);
            rawBytes = tmp.ToArray();
        }

        var originalBytes = (byte[])rawBytes.Clone();

        using (var readOnlyStream = new MemoryStream(rawBytes, writable: false))
        using (var diskImage = new DiskImageFile(readOnlyStream, Ownership.None))
        using (var disk = new Disk([diskImage], Ownership.None))
        {
            Assert.True(disk.IsPartitioned);
            Assert.Equal(2, disk.Partitions.Count);
        }

        Assert.Equal(originalBytes, rawBytes);
    }

    [Fact]
    public void RegionTableFallbackToSecondCopy()
    {
        using var ms = new MemoryStream();
        using (var disk = Disk.InitializeDynamic(ms, Ownership.None, 8 * Sizes.OneMiB))
        {
            var sector = new byte[512];
            sector.AsSpan().Fill(0x3C);
            disk.Content.Position = 0;
            disk.Content.Write(sector, 0, sector.Length);
            disk.Content.Flush();
        }

        // Corrupt RegionTable 1 checksum at 192 KiB + 4; open should fall back to RegionTable 2 at 256 KiB.
        ms.Position = 192 * Sizes.OneKiB + 4;
        ms.WriteByte(0xFF);
        ms.WriteByte(0xFF);

        using (var disk = new Disk(ms, Ownership.None))
        {
            disk.Content.Position = 0;
            var readBack = disk.Content.ReadExactly(512);
            Assert.All(readBack, b => Assert.Equal(0x3C, b));
        }

        // Corrupt RegionTable 2 checksum at 256 KiB + 4 as well; open must now fail.
        ms.Position = 256 * Sizes.OneKiB + 4;
        ms.WriteByte(0xFF);
        ms.WriteByte(0xFF);

        Assert.Throws<IOException>(() => new DiskImageFile(ms, Ownership.None));
    }

    private static Guid ReadHeaderLogGuid(Stream stream, long headerOffset)
    {
        stream.Position = headerOffset + 48;
        return new Guid(stream.ReadExactly(16));
    }
}
