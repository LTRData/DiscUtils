using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using DiscUtils;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

/// <summary>
/// States that Windows reports as corruption, or that lose a name, and the operations that used to produce them.
/// </summary>
public class OnDiskInvariantTest
{
    [Fact]
    public void FormattedUpCaseMatchesWindowsTableAndResidentInfo()
    {
        using var image = new SparseMemoryStream();
        NtfsTestVolume.Format(image).Dispose();
        using var reopened = new NtfsFileSystem(image);
        var table = reopened.ReadAllBytes("$UpCase");
        Assert.Equal(131072, table.Length);
        using var sha = SHA256.Create();
        Assert.Equal("41-C2-6B-C7-A1-2B-DA-EB-26-02-5C-93-11-86-97-C7-E3-EF-81-EE-04-8B-00-FE-5C-CE-2A-47-2E-0E-07-42",
            BitConverter.ToString(sha.ComputeHash(table)));

        // Complete resident value from independently Windows-formatted volumes.
        byte[] expected = [
            0x20, 0, 0, 0, 0, 0, 0, 0, 0x0C, 0x69, 0x1B, 0x6B, 0x77, 0x7E, 0xDC, 0xDA,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0
        ];
        Assert.Equal(expected, reopened.ReadAllBytes("$UpCase:$Info"));
        Assert.False(reopened.GetFile(10).GetAttribute(AttributeType.Data, "$Info").IsNonResident);
    }

    private static byte[] Pattern(int length)
    {
        var data = new byte[length];
        new Random(20261204).NextBytes(data);
        return data;
    }

    private static NonResidentAttributeRecord DataRecord(NtfsFileSystem fs, string path)
    {
        var file = fs.GetFile(fs.GetDirectoryEntry(path)!.Value.Reference);
        return (NonResidentAttributeRecord)file.GetAttribute(AttributeType.Data, null).PrimaryRecord;
    }

    private static NtfsFileAttributes StoredAttributes(NtfsFileSystem fs, string path)
        => fs.GetFile(fs.GetDirectoryEntry(path)!.Value.Reference).StandardInformation.FileAttributes;

    private static FileNameNamespace[] Namespaces(NtfsFileSystem fs, string path)
    {
        var file = fs.GetFile(fs.GetDirectoryEntry(path)!.Value.Reference);
        return [.. file.GetStreams(AttributeType.FileName, null)
            .Select(s => s.GetContent<FileNameRecord>().FileNameNamespace)
            .OrderBy(n => (int)n)];
    }

    [Theory]
    [InlineData(FileAttributes.SparseFile)]
    [InlineData(FileAttributes.Compressed)]
    public void MarkingExistingDataSparseOrCompressedKeepsSizesAndContent(FileAttributes flag)
    {
        using var image = new SparseMemoryStream();
        byte[] content;
        long cluster;
        using (var fs = NtfsTestVolume.Format(image))
        {
            cluster = fs.ClusterSize;

            // Twenty clusters and a few bytes: the last compression unit holds five stored clusters.
            content = Pattern(checked((int)((20 * cluster) + 100)));
            fs.WriteAllBytes("data", content);
            Assert.Equal(21 * cluster, DataRecord(fs, "data").AllocatedLength);

            fs.SetAttributes("data", fs.GetAttributes("data") | flag);
            Verify(fs);
        }

        using var reopened = new NtfsFileSystem(image);
        Verify(reopened);

        void Verify(NtfsFileSystem fs)
        {
            var record = DataRecord(fs, "data");

            // The mapping covers whole compression units, and the allocated length is the mapped size.
            Assert.Equal(32, record.LastVcn + 1);
            Assert.Equal(32 * cluster, record.AllocatedLength);
            Assert.Equal(content.Length, record.DataLength);
            Assert.True(fs.GetAttributes("data").HasFlag(flag));
            Assert.Equal(content, fs.ReadAllBytes("data"));

            // Sparse: the eleven added clusters are a hole. Compressed: the final unit is stored in full,
            // because a partly stored unit denotes compressed data.
            Assert.Equal((flag == FileAttributes.SparseFile ? 21 : 32) * cluster, record.CompressedDataSize);
        }
    }

    [Fact]
    public void CopyOfReparsePointDoesNotClaimAReparseAttribute()
    {
        using var image = new SparseMemoryStream();
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.WriteAllBytes("source", [1, 2, 3]);
            fs.SetReparsePoint("source", new ReparsePoint(1234, [7, 9]));
            fs.SetAttributes("source", fs.GetAttributes("source") | FileAttributes.Hidden);
            fs.CopyFile("source", "copy");
        }

        using var reopened = new NtfsFileSystem(image);
        var copy = reopened.GetFile(reopened.GetDirectoryEntry("copy")!.Value.Reference);
        Assert.Null(copy.GetStream(AttributeType.ReparsePoint, null));
        Assert.False(StoredAttributes(reopened, "copy").HasFlag(NtfsFileAttributes.ReparsePoint));
        Assert.False(reopened.GetAttributes("copy").HasFlag(FileAttributes.ReparsePoint));
        Assert.True(reopened.GetAttributes("copy").HasFlag(FileAttributes.Hidden));
        Assert.Equal([1, 2, 3], reopened.ReadAllBytes("copy"));
        Assert.True(StoredAttributes(reopened, "source").HasFlag(NtfsFileAttributes.ReparsePoint));
    }

    [Fact]
    public void StandardInformationCannotSetOrClearStructuralAttributes()
    {
        using var image = new SparseMemoryStream();
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.WriteAllBytes("link", [1]);
            fs.WriteAllBytes("plain", [2]);
            fs.SetReparsePoint("link", new ReparsePoint(1234, [7, 9]));

            var info = fs.GetFileStandardInformation("link");
            info.FileAttributes = FileAttributes.ReadOnly;
            fs.SetFileStandardInformation("link", info);

            info = fs.GetFileStandardInformation("plain");
            info.FileAttributes = FileAttributes.Hidden | FileAttributes.ReparsePoint | FileAttributes.SparseFile |
                FileAttributes.Compressed | FileAttributes.Encrypted;
            fs.SetFileStandardInformation("plain", info);
        }

        using var reopened = new NtfsFileSystem(image);
        Assert.Equal(NtfsFileAttributes.ReadOnly | NtfsFileAttributes.ReparsePoint, StoredAttributes(reopened, "link"));
        Assert.NotNull(reopened.GetReparsePoint("link"));
        Assert.Equal(NtfsFileAttributes.Hidden, StoredAttributes(reopened, "plain"));
    }

    [Fact]
    public void AttributesSetThroughAStaleHardLinkKeepTheReparseBit()
    {
        using var image = new SparseMemoryStream();
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.WriteAllBytes("first", [1]);
            fs.CreateHardLink("first", "second");
            fs.SetReparsePoint("first", new ReparsePoint(1234, [7, 9]));

            // Only the name used to set the reparse point has current duplicated information.
            var stale = fs.GetDirectoryEntry("second")!.Value.Details.FileAttributes;
            Assert.False(stale.HasFlag(FileAttributes.ReparsePoint));
            fs.SetAttributes("second", stale | FileAttributes.Hidden);
        }

        using var reopened = new NtfsFileSystem(image);
        var stored = StoredAttributes(reopened, "first");
        Assert.True(stored.HasFlag(NtfsFileAttributes.ReparsePoint));
        Assert.True(stored.HasFlag(NtfsFileAttributes.Hidden));
        Assert.NotNull(reopened.GetReparsePoint("first"));
    }

    [Fact]
    public void ShortNameCannotTakeAnotherFilesName()
    {
        using var image = new SparseMemoryStream();
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.NtfsOptions.ShortNameCreation = ShortFileNameOption.Enabled;
            fs.WriteAllBytes("a long file name.txt", [1]);
            fs.WriteAllBytes("OTHER.TXT", [2]);
            var shortName = fs.GetShortName("a long file name.txt");
            Assert.False(string.IsNullOrEmpty(shortName));

            Assert.Throws<IOException>(() => fs.SetShortName("a long file name.txt", "OTHER.TXT"));
            Assert.Equal(shortName, fs.GetShortName("a long file name.txt"));
        }

        using var reopened = new NtfsFileSystem(image);
        Assert.Equal([2], reopened.ReadAllBytes("OTHER.TXT"));
        Assert.Equal([1], reopened.ReadAllBytes("a long file name.txt"));
        Assert.Equal(1, reopened.GetHardLinkCount("OTHER.TXT"));
        Assert.Equal(
            [FileNameNamespace.Win32, FileNameNamespace.Dos],
            Namespaces(reopened, "a long file name.txt"));
    }

    [Fact]
    public void ShortNameSetThroughTheDosNameKeepsOnePair()
    {
        using var image = new SparseMemoryStream();
        string oldShortName;
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.NtfsOptions.ShortNameCreation = ShortFileNameOption.Enabled;
            fs.WriteAllBytes("a long file name.txt", [1]);
            oldShortName = fs.GetShortName("a long file name.txt");
            fs.SetShortName(oldShortName, "NEW.TXT");
        }

        using var reopened = new NtfsFileSystem(image);
        Assert.Equal(
            [FileNameNamespace.Win32, FileNameNamespace.Dos],
            Namespaces(reopened, "a long file name.txt"));
        Assert.Equal("NEW.TXT", reopened.GetShortName("a long file name.txt"));
        Assert.False(reopened.FileExists(oldShortName));
        Assert.Equal([1], reopened.ReadAllBytes("NEW.TXT"));
        Assert.Equal(new[] { "a long file name.txt" }, reopened.GetFiles("").Select(Path.GetFileName).ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClosingAStreamDoesNotRestoreTheNameItWasOpenedBy(bool replaced)
    {
        using var image = new SparseMemoryStream();
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.WriteAllBytes("old", [1]);
            using (var stream = fs.OpenFile("old", FileMode.Open, FileAccess.ReadWrite))
            {
                fs.MoveFile("old", "new");
                if (replaced)
                {
                    // Another file takes the name; the open stream must not redirect it.
                    fs.WriteAllBytes("old", [9, 9]);
                }

                stream.Position = 1;
                stream.WriteByte(2);
            }

            Verify(fs);
        }

        using var reopened = new NtfsFileSystem(image);
        Verify(reopened);

        void Verify(NtfsFileSystem fs)
        {
            Assert.Equal([1, 2], fs.ReadAllBytes("new"));
            Assert.Equal(1, fs.GetHardLinkCount("new"));
            if (replaced)
            {
                Assert.Equal([9, 9], fs.ReadAllBytes("old"));
                Assert.NotEqual(fs.GetFileId("new"), fs.GetFileId("old"));
            }
            else
            {
                Assert.False(fs.FileExists("old"));
            }

            Assert.Equal(replaced ? 2 : 1, fs.GetFiles("").Count());
        }
    }

    [Fact]
    public void ClosingRenamedHardLinkPreservesItsCurrentSpelling()
    {
        using var image = new SparseMemoryStream();
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.NtfsOptions.ShortNameCreation = ShortFileNameOption.Disabled;
            fs.WriteAllBytes("original", [1]);
            fs.CreateHardLink("original", "alias");
            using var stream = fs.OpenFile("original", FileMode.Open, FileAccess.ReadWrite);
            fs.MoveFile("original", "staging");
            fs.MoveFile("staging", "ORIGINAL");
            stream.WriteByte(2);
        }

        using var reopened = new NtfsFileSystem(image);
        Assert.Contains("ORIGINAL", reopened.GetFiles("").Select(Path.GetFileName));
        var entry = reopened.GetMasterFileTable()[reopened.GetFileId("alias") & 0xFFFFFFFFFFFFL];
        Assert.Contains(entry.EnumerateAttributes(AttributeType.FileName).Cast<DiscUtils.Ntfs.Internals.FileNameAttribute>(),
            name => name.FileName == "ORIGINAL");
        Assert.Equal([2], reopened.ReadAllBytes("alias"));
    }

    [Fact]
    public void ReassigningCombinedDosNamePreservesSingleEntry()
    {
        using var image = new SparseMemoryStream();
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.NtfsOptions.ShortNameCreation = ShortFileNameOption.Enabled;
            fs.WriteAllBytes("SMALL.TXT", [1]);
            fs.SetShortName("SMALL.TXT", "SMALL.TXT");
        }

        using var reopened = new NtfsFileSystem(image);
        Assert.Equal([FileNameNamespace.Win32AndDos], Namespaces(reopened, "SMALL.TXT"));
        Assert.Equal([1], reopened.ReadAllBytes("SMALL.TXT"));
    }

    [Fact]
    public void EmptyExtentEndsBeforeItStarts()
    {
        var first = new NonResidentAttributeRecord(AttributeType.Data, null, 0, AttributeFlags.None, 0, []);
        Assert.Equal(-1, first.LastVcn);

        var later = new NonResidentAttributeRecord(AttributeType.Data, null, 0, AttributeFlags.None, 16, []);
        Assert.Equal(15, later.LastVcn);

        var mapped = new NonResidentAttributeRecord(AttributeType.Data, null, 0, AttributeFlags.None, 16,
            [new(100, 3, false), new(0, 5, true)]);
        Assert.Equal(23, mapped.LastVcn);
    }

    [Fact]
    public void EmptyDataMadeNonResidentByRecordOverflowHasNoLastCluster()
    {
        using var image = new SparseMemoryStream();
        using (var fs = NtfsTestVolume.Format(image))
        {
            fs.WriteAllBytes("empty", []);

            // Each long name takes about a quarter of a 1 KiB file record.
            for (var i = 0; i < 12; i++)
            {
                fs.CreateHardLink("empty", new string((char)('a' + i), 120));
            }

            Verify(fs);
        }

        using var reopened = new NtfsFileSystem(image);
        Verify(reopened);

        static void Verify(NtfsFileSystem fs)
        {
            var file = fs.GetFile(fs.GetDirectoryEntry("empty")!.Value.Reference);
            var data = file.GetAttribute(AttributeType.Data, null);
            Assert.True(data.IsNonResident, "The overflow is expected to move the empty data out of the record");
            var record = (NonResidentAttributeRecord)data.PrimaryRecord;
            Assert.Empty(record.DataRuns);
            Assert.Equal(0, record.StartVcn);
            Assert.Equal(-1, record.LastVcn);
            Assert.Equal(0, record.AllocatedLength);
            Assert.Equal(13, fs.GetHardLinkCount("empty"));
        }
    }
}
