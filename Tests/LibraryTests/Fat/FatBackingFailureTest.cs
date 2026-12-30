//
// Copyright (c) 2026, LTR Data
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
using System.Linq;
using DiscUtils;
using DiscUtils.Fat;
using DiscUtils.Streams;
using LibraryTests.Registry;
using Xunit.Abstractions;

namespace LibraryTests.Fat;

public sealed class FatBackingFailureTest(ITestOutputHelper output)
{
    private const int MaxWrites = 128;

    public static TheoryData<FatType, string, bool> RenameCases
    {
        get
        {
            var cases = new TheoryData<FatType, string, bool>();
            foreach (var variant in new[] { FatType.Fat12, FatType.Fat16, FatType.Fat32 })
            {
                foreach (var operation in new[] { "rename", "cross-directory rename", "long-name rename", "overwrite by rename" })
                {
                    cases.Add(variant, operation, false);
                    cases.Add(variant, operation, true);
                }
            }

            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(RenameCases))]
    public void FailedRenamePreservesUnrelatedFilesWithoutSharingAllocation(
        FatType variant, string operation, bool partialWrite)
        => VerifyFailures(variant, operation, partialWrite, isResize: false);

    [Theory]
    [InlineData("grow", false)]
    [InlineData("grow", true)]
    [InlineData("shrink", false)]
    [InlineData("shrink", true)]
    [InlineData("truncate to zero", false)]
    [InlineData("truncate to zero", true)]
    public void FailedResizePreservesUnrelatedFiles(string operation, bool partialWrite)
        => VerifyFailures(FatType.Fat12, operation, partialWrite, isResize: true);

    [Fact]
    public void FailedTruncateRejectsFurtherWritesAndPreservesOriginalFileOnReopen()
    {
        const string path = "A.TXT";
        var expected = Pattern(600, 17);
        using var image = new SparseMemoryStream();
        using (var seed = FormatImage(image, FatType.Fat12))
        {
            seed.WriteAllBytes(path, expected);
            seed.WriteAllBytes("B.TXT", [31, 32, 33]);
        }

        using (var backing = new FaultInjectingStream(image))
        using (var fs = new FatFileSystem(backing))
        using (var file = fs.OpenFile(path, FileMode.Open, FileAccess.ReadWrite))
        using (var second = fs.OpenFile(path, FileMode.Open, FileAccess.ReadWrite))
        {
            backing.FailWriteAfter(1);
            var failure = Assert.Throws<IOException>(() => file.SetLength(0));
            Assert.True(backing.WriteFailed);
            backing.DisableWriteFailures();

            var writesAtFailure = backing.WriteCount;
            Assert.False(file.CanWrite);
            Assert.False(second.CanWrite);
            Assert.Same(failure, Assert.Throws<IOException>(() => file.WriteByte(42)).InnerException);
            Assert.Same(failure, Assert.Throws<IOException>(() => second.WriteByte(43)).InnerException);
            Assert.Same(failure, Assert.Throws<IOException>(() => file.Flush()).InnerException);
            file.Dispose();
            second.Dispose();
            Assert.Equal(writesAtFailure, backing.WriteCount);
        }

        using (var reopened = new FatFileSystem(image))
        {
            Assert.Equal(expected, reopened.ReadAllBytes(path));
            Assert.Equal([31, 32, 33], reopened.ReadAllBytes("B.TXT"));
            using var file = reopened.OpenFile(path, FileMode.Open, FileAccess.ReadWrite);
            file.SetLength(0);
            file.WriteByte(44);
        }

        using var reopenedAgain = new FatFileSystem(image);
        Assert.Equal([44], reopenedAgain.ReadAllBytes(path));
        Assert.Equal([31, 32, 33], reopenedAgain.ReadAllBytes("B.TXT"));
    }

    private void VerifyFailures(FatType variant, string operation, bool partialWrite, bool isResize)
    {
        const string target = "A.TXT";
        var destination = operation switch
        {
            "cross-directory rename" => "SUB/C.TXT",
            "long-name rename" => "A long destination name.txt",
            _ => "C.TXT"
        };
        byte[] source;
        var firstNeighbor = Pattern(1025, 23);
        var secondNeighbor = Pattern(1027, 41);
        using var seed = new SparseMemoryStream();
        using (var fs = FormatImage(seed, variant))
        {
            Assert.Equal(variant, fs.FatVariant);
            source = Pattern(checked((int)(3 * fs.ClusterSize + 1)), 17);
            fs.WriteAllBytes("BEFORE.BIN", firstNeighbor);
            fs.WriteAllBytes(target, source);
            fs.CreateDirectory("SUB");
            fs.WriteAllBytes("SUB/AFTER.BIN", secondNeighbor);
            if (operation == "overwrite by rename")
            {
                fs.WriteAllBytes(destination, Pattern(723, 89));
            }

            // Supply a reusable slot without placing the destination at the end marker.
            fs.WriteAllBytes("FREE.BIN", []);
            fs.WriteAllBytes("LAST.BIN", [31]);
            fs.DeleteFile("FREE.BIN");
            // Force rename to update the subdirectory timestamps on every trial.
            // A freshly created timestamp can compare equal within one FAT time unit.
            fs.SetLastWriteTime("SUB", new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Local));
        }

        using var baselineImage = SparseStream.ReadOnly(seed, Ownership.None);
        using var baseline = new FatFileSystem(baselineImage);
        var firstClusters = baseline.PathToClusters("BEFORE.BIN").ToArray();
        var secondClusters = baseline.PathToClusters("SUB/AFTER.BIN").ToArray();
        void VerifyNeighbors(FatFileSystem fs)
        {
            Assert.Equal(firstNeighbor, fs.ReadAllBytes("BEFORE.BIN"));
            Assert.Equal(secondNeighbor, fs.ReadAllBytes("SUB/AFTER.BIN"));
            Assert.Equal([31], fs.ReadAllBytes("LAST.BIN"));
            Assert.Equal(firstClusters, fs.PathToClusters("BEFORE.BIN").ToArray());
            Assert.Equal(secondClusters, fs.PathToClusters("SUB/AFTER.BIN").ToArray());
        }

        void VerifyDistinctAllocations(FatFileSystem fs, int write, int? secondWrite)
        {
            // Enumerate the reopened directories so a surviving short entry is checked
            // even if a partial write discarded its long name.
            var ranges = fs.GetFiles("").Concat(fs.GetFiles("SUB"))
                .SelectMany(path => fs.PathToClusters(path).Select(range => (Path: path, Range: range)))
                .OrderBy(item => item.Range.Offset);

            string? previousPath = null;
            long previousEnd = 0;
            foreach (var item in ranges)
            {
                Assert.True(item.Range.Offset >= previousEnd,
                    $"{variant}, {operation}, partial={partialWrite}, writes {write}/{secondWrite}: {previousPath} and {item.Path} share allocation.");
                previousPath = item.Path;
                previousEnd = item.Range.Offset + item.Range.Count;
            }
        }

        (bool Failed, int Writes, bool RecoveryFailed) RunTrial(int write, int? secondWrite = null)
        {
            using var image = new SparseMemoryStream();
            SparseStream.Pump(seed, image);
            using var backing = new FaultInjectingStream(image) { WritePartially = partialWrite };
            Exception? failure;
            int setupWrites;
            int operationWrites;
            using (var fs = new FatFileSystem(backing))
            using (var file = fs.OpenFile(target, FileMode.Open, FileAccess.ReadWrite))
            {
                setupWrites = backing.WriteCount;
                backing.FailWriteAfter(write, secondWrite);
                failure = Record.Exception(() =>
                {
                    switch (operation)
                    {
                        case "grow":
                            file.SetLength(4097);
                            break;
                        case "shrink":
                            file.SetLength(512);
                            break;
                        case "truncate to zero":
                            file.SetLength(0);
                            break;
                        default:
                            fs.MoveFile(target, destination, operation == "overwrite by rename");
                            break;
                    }
                });

                // Measure failures in the operation, then allow its ordinary cleanup.
                operationWrites = backing.WriteCount - setupWrites;
                backing.DisableWriteFailures();
                if (backing.WriteFailed)
                {
                    using var failureImage = SparseStream.ReadOnly(image, Ownership.None);
                    using var atFailure = new FatFileSystem(failureImage);
                    VerifyNeighbors(atFailure);
                    VerifyDistinctAllocations(atFailure, write, secondWrite);
                    Assert.False(file.CanWrite);
                    var originalError = Assert.IsType<IOException>(failure);
                    var retainedHandleError = Assert.Throws<IOException>(() => file.WriteByte(17));
                    Assert.Same(originalError, retainedHandleError.InnerException);
                    var namespaceError = Assert.Throws<IOException>(() => fs.DeleteFile("BEFORE.BIN"));
                    Assert.Same(originalError, namespaceError.InnerException);

                    // Closing a stale handle must not rewrite the old directory entry.
                    var writesBeforeClose = backing.WriteCount;
                    file.Dispose();
                    Assert.Equal(writesBeforeClose, backing.WriteCount);
                }
            }

            using var reopenedImage = SparseStream.ReadOnly(image, Ownership.None);
            using var reopened = new FatFileSystem(reopenedImage);
            VerifyNeighbors(reopened);
            VerifyDistinctAllocations(reopened, write, secondWrite);

            if (backing.WriteFailed)
            {
                var error = Assert.IsType<IOException>(failure);
                Assert.StartsWith("Injected failure of write ", error.Message);
                var sourceExists = reopened.FileExists(target);
                var destinationExists = reopened.FileExists(destination);
                Assert.Equal(secondWrite.HasValue ? 2 : 1, backing.FailedWrites);
                if (!isResize && !secondWrite.HasValue)
                {
                    var survivingName = sourceExists && reopened.GetFileLength(target) == source.Length
                        ? target
                        : destination;
                    Assert.Equal(source, reopened.ReadAllBytes(survivingName));
                }

                var recoveryError = error.Data["FatFileMoveRecoveryError"] as IOException;
                if (recoveryError is not null)
                {
                    Assert.NotNull(secondWrite);
                    Assert.Equal($"Injected failure of write {setupWrites + write}", error.Message);
                    Assert.Equal($"Injected failure of write {setupWrites + secondWrite.Value}", recoveryError.Message);
                }

                output.WriteLine($"{variant}, {operation}, partial={partialWrite}, writes {write}/{secondWrite}: source={sourceExists}, destination={destinationExists}, recovery failed={recoveryError is not null}.");
                return (true, operationWrites, recoveryError is not null);
            }

            Assert.Null(failure);
            Assert.Null(secondWrite);
            Assert.Equal(write - 1, operationWrites);
            if (isResize)
            {
                var length = operation == "grow" ? 4097 : operation == "shrink" ? 512 : 0;
                var expected = new byte[length];
                Array.Copy(source, expected, Math.Min(source.Length, length));
                Assert.Equal(expected, reopened.ReadAllBytes(target));
            }
            else
            {
                Assert.False(reopened.FileExists(target));
                Assert.Equal(source, reopened.ReadAllBytes(destination));
            }

            return (false, operationWrites, false);
        }

        var doubleFailures = 0;
        var recoveryFailures = 0;
        for (var write = 1; write <= MaxWrites; write++)
        {
            var attempt = RunTrial(write);
            if (!attempt.Failed)
            {
                Assert.True(attempt.Writes > 0, "The operation must exercise backing I/O.");
                if (!isResize)
                {
                    Assert.True(recoveryFailures > 0, "The second failure must reach rename recovery.");
                }

                output.WriteLine($"Covered {attempt.Writes} single failures and {doubleFailures} double failures ({recoveryFailures} in recovery).");
                return;
            }

            if (!isResize)
            {
                for (var secondWrite = write + 1; secondWrite <= attempt.Writes; secondWrite++)
                {
                    var secondAttempt = RunTrial(write, secondWrite);
                    Assert.True(secondAttempt.Failed);
                    doubleFailures++;
                    if (secondAttempt.RecoveryFailed)
                    {
                        recoveryFailures++;
                    }
                }
            }
        }

        Assert.Fail("The sweep did not reach a successful control within the write bound.");
    }

    private static FatFileSystem FormatImage(Stream image, FatType variant)
    {
        if (variant == FatType.Fat12)
        {
            return FatFileSystem.FormatFloppy(image, FloppyDiskType.HighDensity, null);
        }

        const int sectorSize = 512;
        var sectors = variant == FatType.Fat16 ? 65536 : 1048576;
        return FatFileSystem.FormatPartition(image, null, Geometry.FromCapacity((long)sectors * sectorSize),
            firstSector: 0, sectorCount: sectors, reservedSectors: 0);
    }

    private static byte[] Pattern(int length, int seed)
        => Enumerable.Range(0, length).Select(index => (byte)(seed + index % 197)).ToArray();
}
