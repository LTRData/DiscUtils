//
// Copyright (c) 2026, DiscUtils contributors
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
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DiscUtils.Registry;
using DiscUtils.Streams;

namespace LibraryTests.Registry;

/// <summary>
/// The free-space tree must not change any allocation decision: before each allocation, a fresh instance (empty bin
/// cache and tree, free-cell lists parsed from the stream) is opened on a copy of the same bytes, and the long-lived
/// instance must choose exactly the cell the fresh one chooses. Cell sizes: capacity c takes RoundUp(c + 4, 8) bytes.
/// </summary>
public class RegistryHiveFreeSpaceTreeTest
{
    [Theory]
    [InlineData(0, false)]       // aliases the preceding bin's cache entry
    [InlineData(8, false)]       // overlaps the preceding bin
    [InlineData(4096, true)]     // sorted, but the last header points past its physical location
    public void AmbiguousBinIdentityAllowsInspectionAndRefusesWrites(int displacement, bool ordered)
    {
        var bytes = RegistryWorkload.BuildHive(seed: 5, operations: 1200);
        var offsets = RegistryWorkload.BinOffsets(bytes);
        var declared = (ordered ? offsets[^1] : offsets[^2]) + displacement;
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(RegistryHive.BinStart + offsets[^1] + 4), declared);
        var original = (byte[])bytes.Clone();
        using var backing = new MemoryStream(bytes);
        using var stream = new FaultInjectingStream(backing) { FailingWrite = 1 };
        using (var hive = new RegistryHive(stream))
        {
            Assert.Equal(ordered, hive.BinsOrdered);
            Assert.NotNull(hive.Root.Name);
            Assert.Throws<RegistryCorruptException>(() => hive.AllocateRawCell(8));
            Assert.Throws<RegistryCorruptException>(() => hive.Root.CreateSubKey("new child"));
            Assert.False(stream.WriteFailed);
            Assert.Empty(hive.FindCacheInconsistencies());
        }

        Assert.Equal(original, bytes);
        using var reopened = new RegistryHive(new MemoryStream(bytes, writable: false));
        Assert.NotNull(reopened.Root.Name);
    }

    [Theory]
    [InlineData(Ownership.Dispose)]
    [InlineData(Ownership.None)]
    public void FailedStreamCleanupStillDisposesHive(Ownership ownership)
    {
        var bytes = RegistryWorkload.BuildHive(seed: 7, operations: 50);
        using var backing = new MemoryStream(bytes);
        var failure = new IOException("injected cleanup failure");
        var stream = new FaultInjectingStream(backing) { CleanupFailure = failure };
        var hive = new RegistryHive(stream, ownership);
        hive.AllocateRawCell(8); // populate the bin cache and the free-space tree
        Assert.Same(failure, Assert.Throws<IOException>(hive.Dispose));
        Assert.Throws<ObjectDisposedException>(() => hive.Root);
        Assert.Throws<ObjectDisposedException>(() => hive.AllocateRawCell(8));
        hive.Dispose();
        Assert.Equal(ownership == Ownership.Dispose, stream.DisposeAttempted);
    }

    [Fact]
    public void UnrepresentableBinEndFailsBeforeWriting()
    {
        var (backing, original) = NewHive();
        original.Dispose();
        var bytes = backing.ToArray();
        var stream = new FaultInjectingStream(backing) { FailingWrite = 1 };
        using var hive = new RegistryHive(stream);
        const int largestAlignedBin = int.MaxValue & ~4095;
        Assert.Throws<OverflowException>(() => hive.AllocateRawCell(largestAlignedBin - BinHeader.HeaderSize - 4));
        Assert.False(stream.WriteFailed);
        Assert.Equal(bytes, backing.ToArray());
        Assert.Empty(hive.FindCacheInconsistencies());
        stream.FailingWrite = 0;
        Allocate(backing, hive, 8);
    }

    [Fact]
    public void ExactFitReusesFreedCell()
    {
        var (stream, hive) = NewHive();
        using (hive)
        {
            var a = Allocate(stream, hive, 40);
            var b = Allocate(stream, hive, 40);
            Allocate(stream, hive, 40);

            Free(hive, b);

            Assert.Equal(b, Allocate(stream, hive, 40));
            Assert.True(a < b);
        }
    }

    [Fact]
    public void SplitUsesFrontOfFreedCellAndKeepsRemainderFree()
    {
        var (stream, hive) = NewHive();
        using (hive)
        {
            var a = Allocate(stream, hive, 120); // 128 bytes
            Allocate(stream, hive, 40);

            Free(hive, a);

            Assert.Equal(a, Allocate(stream, hive, 40)); // 48 bytes from the front, 80 remain free
            Assert.Equal(a + 48, Allocate(stream, hive, 64)); // 72 bytes fit in the 80-byte remainder
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CoalescedFreeCellsAreReusedAsOne(bool freeInReverseOrder)
    {
        var (stream, hive) = NewHive();
        using (hive)
        {
            var a = Allocate(stream, hive, 40);
            var b = Allocate(stream, hive, 40);
            Allocate(stream, hive, 40);

            Free(hive, freeInReverseOrder ? b : a);
            Free(hive, freeInReverseOrder ? a : b);

            Assert.Equal(a, Allocate(stream, hive, 88)); // 96 bytes: only fits in the merged cell
        }
    }

    [Fact]
    public void GrowingHiveKeepsFirstFitAcrossManyBins()
    {
        var (stream, hive) = NewHive();
        using (hive)
        {
            // Each cell needs most of a 4 KiB bin, so almost every allocation appends a bin; more than 32 bins make
            // the tree grow (rebuild) several times.
            var cells = new List<int>();
            for (var i = 0; i < 40; i++)
            {
                cells.Add(Allocate(stream, hive, 3000));
            }

            Assert.True(hive.Bins.Count > 33, $"Only {hive.Bins.Count} bins");

            // Free cells in a late and an early bin: first fit must take the early one.
            Free(hive, cells[30]);
            Free(hive, cells[5]);
            Assert.Equal(cells[5], Allocate(stream, hive, 3000));
            Assert.Equal(cells[30], Allocate(stream, hive, 3000));

            // Small allocations go to whichever earliest bin still has a small free cell.
            for (var i = 0; i < 50; i++)
            {
                Allocate(stream, hive, 100);
            }
        }
    }

    [Fact]
    public void RelocatedCellsLeaveFreeSpaceThatIsReusedInOrder()
    {
        var (stream, hive) = NewHive();
        using (hive)
        {
            var key = hive.Root.CreateSubKey("relocation");
            for (var i = 0; i < 30; i++)
            {
                key.SetValue($"v{i}", new byte[100], RegistryValueType.Binary);
            }

            // Growing the values relocates their data cells into other bins and frees the old ones.
            for (var i = 0; i < 30; i += 3)
            {
                key.SetValue($"v{i}", new byte[3500], RegistryValueType.Binary);
            }

            Assert.Empty(hive.FindCacheInconsistencies());
            for (var i = 0; i < 20; i++)
            {
                Allocate(stream, hive, 96);
            }
        }
    }

    [Fact]
    public void FailedAllocationLeavesTreeConsistent()
    {
        var bytes = RegistryWorkload.BuildHive(seed: 9, operations: 500);

        for (var failingWrite = 1; failingWrite <= 6; failingWrite++)
        {
            var underlying = new MemoryStream();
            underlying.Write(bytes, 0, bytes.Length);
            var stream = new FaultInjectingStream(underlying) { FailingWrite = failingWrite };

            using var hive = new RegistryHive(stream);
            for (var i = 0; i < 8; i++)
            {
                try
                {
                    hive.AllocateRawCell(500 + (i * 700));
                }
                catch (Exception ex) when (ex is IOException or RegistryCorruptException)
                {
                    // The injected failure, or a bin it left corrupt (allocation isn't atomic).
                }
            }

            Assert.True(stream.WriteFailed);
            Assert.Empty(hive.FindCacheInconsistencies());

            // The next decisions still match a fresh instance. A failed write can leave the hive corrupt (allocation
            // isn't atomic), in which case both must fail the same way.
            for (var i = 0; i < 5; i++)
            {
                var expected = Outcome(() =>
                {
                    using var fresh = FreshInstance(underlying);
                    return fresh.AllocateRawCell(300);
                });
                Assert.Equal(expected, Outcome(() => hive.AllocateRawCell(300)));
                Assert.Empty(hive.FindCacheInconsistencies());
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailureInBinWithKnownFreeSpaceResetsItsLeaf(bool partialWrite)
    {
        var bytes = RegistryWorkload.BuildHive(seed: 9, operations: 500);

        for (var failingWrite = 1; failingWrite <= 8; failingWrite++)
        {
            var underlying = new MemoryStream();
            underlying.Write(bytes, 0, bytes.Length);
            var stream = new FaultInjectingStream(underlying) { WritePartially = partialWrite };

            using var hive = new RegistryHive(stream);

            // Warm up: these allocations make the tree's leaves for the bins they touch known.
            var cells = new List<int>();
            for (var i = 0; i < 20; i++)
            {
                cells.Add(hive.AllocateRawCell(200));
            }

            // Fail a write while freeing and allocating in those bins. The bin is evicted; its leaf must not keep a
            // free-space figure the stream may no longer match (e.g. a free that partly happened).
            stream.FailWriteAfter(failingWrite);
            foreach (var cell in cells.Take(6))
            {
                Attempt(() => hive.FreeCell(cell));
            }

            for (var i = 0; i < 4; i++)
            {
                Attempt(() => hive.AllocateRawCell(150));
            }

            Assert.True(stream.WriteFailed);
            Assert.Empty(hive.FindCacheInconsistencies());

            for (var i = 0; i < 5; i++)
            {
                var expected = Outcome(() =>
                {
                    using var fresh = FreshInstance(underlying);
                    return fresh.AllocateRawCell(180);
                });
                Assert.Equal(expected, Outcome(() => hive.AllocateRawCell(180)));
                Assert.Empty(hive.FindCacheInconsistencies());
            }
        }

        static void Attempt(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex) when (ex is IOException or RegistryCorruptException or ArgumentException)
            {
                // The injected failure, or what it left behind (operations aren't atomic).
            }
        }
    }

    private static (MemoryStream Stream, RegistryHive Hive) NewHive()
    {
        var stream = new MemoryStream();
        return (stream, RegistryHive.Create(stream));
    }

    private static int Allocate(MemoryStream stream, RegistryHive hive, int capacity)
    {
        int expected;
        using (var fresh = FreshInstance(stream))
        {
            // Independent linear first-fit oracle, using the same within-bin allocation rule as #103.
            var size = MathUtilities.RoundUp(capacity + 4, 8);
            var last = fresh.Bins[^1];
            expected = last.FileOffset + last.BinSize + BinHeader.HeaderSize;
            foreach (var header in fresh.Bins)
            {
                fresh.FileStream.Position = RegistryHive.BinStart + (long)header.FileOffset;
                var index = new Bin(fresh, fresh.FileStream).AllocateCell(size);
                if (index >= 0)
                {
                    expected = index;
                    break;
                }
            }
        }

        var actual = hive.AllocateRawCell(capacity);
        Assert.Equal(expected, actual);
        Assert.Empty(hive.FindCacheInconsistencies());
        return actual;
    }

    /// <summary>A new instance on an (expandable) copy of the stream's current bytes.</summary>
    private static RegistryHive FreshInstance(MemoryStream stream)
    {
        var copy = new MemoryStream();
        stream.WriteTo(copy);
        return new RegistryHive(copy);
    }

    private static string Outcome(Func<int> allocate)
    {
        try
        {
            return allocate().ToString("X");
        }
        catch (Exception ex)
        {
            return $"<{ex.GetType().Name}>";
        }
    }

    private static void Free(RegistryHive hive, int cell)
    {
        hive.FreeCell(cell);
        Assert.Empty(hive.FindCacheInconsistencies());
    }
}
