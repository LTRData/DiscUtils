using System;
using System.IO;
using System.Linq;
using System.Text;
using DiscUtils;
using DiscUtils.Complete;
using DiscUtils.VirtualFileSystem;
using LTRData.Cabinet;

namespace LibraryTests;

/// <summary>
/// Tests detection of Microsoft Cabinet archives and the read-only view of their contents.
/// </summary>
public class CabFileSystemTest
{
    private const string RootFileContents = "HELLO WORLD!\r\n";
    private const string SubdirFileContents = "SUBDIR FILE\r\n";

    private static readonly string SubdirFilePath = Path.Combine("subdir", "subdir_file.txt");

    /// <summary>
    /// A 147 byte cabinet with one MSZIP folder containing "test.txt" (14 bytes, 2026-12-19 01:41:24)
    /// and "subdir\subdir_file.txt" (13 bytes, 2026-12-19 01:41:44). Both have the archive attribute.
    /// There is no separate entry for the directory.
    /// </summary>
    private static readonly byte[] CabData = Convert.FromBase64String(
        "TVNDRgAAAACTAAAAAAAAACwAAAAAAAAAAwEBAAIAAAAAAAAAbAAAAAEAAQAOAAAAAAAAAAAAk10sDSAAdGVzdC50eHQADQAAAA4A" +
        "AAAAAJNdNg0gAHN1YmRpclxzdWJkaXJfZmlsZS50eHQA2OhB1x8AGwBDS/Nw9fHxVwj3D/JxUeTlCg51cvEMUnDz9HHl5QIA");

    /// <summary>Opens a new read-only copy of the test cabinet.</summary>
    private static MemoryStream OpenCab() => new(CabData, writable: false);

    private static CabFileSystem OpenFileSystem() => new(OpenCab(), "test", ownsStream: true);

    private static string ReadText(DiscFileSystem fs, string path)
    {
        // The reader disposes the file stream.
        using var reader = new StreamReader(fs.OpenFile(path, FileMode.Open, FileAccess.Read), Encoding.ASCII);
        return reader.ReadToEnd();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(147)]
    public void DetectFindsCabinetRegardlessOfStreamPosition(int position)
    {
        // Other detectors have normally moved the position before this one is called.
        using var stream = OpenCab();
        stream.Position = position;

        Assert.True(CabFileSystem.Detect(stream));
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 0x4D, 0x53, 0x43 })] // Truncated "MSCF"
    [InlineData(new byte[] { 0, 0, 0, 0, 0, 0, 0, 0 })]
    [InlineData(new byte[] { 0, 0x4D, 0x53, 0x43, 0x46, 0, 0, 0 })] // "MSCF" at the wrong offset
    [InlineData(new byte[] { 0x50, 0x4B, 0x03, 0x04, 0, 0, 0, 0 })] // ZIP
    [InlineData(new byte[] { 0x49, 0x53, 0x63, 0x28, 0, 0, 0, 0 })] // InstallShield cabinet
    public void DetectRejectsOtherData(byte[] data)
    {
        using var stream = new MemoryStream(data, writable: false);

        Assert.False(CabFileSystem.Detect(stream));
    }

    [Fact]
    public void FileSystemManagerDetectsAndOpensCabinet()
    {
        SetupHelper.SetupComplete();

        using var stream = OpenCab();

        var detected = Assert.Single(FileSystemManager.DetectFileSystems(stream));
        Assert.Equal("CAB", detected.Name);

        using (var fs = detected.Open(stream))
        {
            Assert.IsType<CabFileSystem>(fs);
            Assert.Equal("CAB", fs.VolumeLabel);
            Assert.Equal(RootFileContents, ReadText(fs, "test.txt"));
            Assert.Equal(SubdirFileContents, ReadText(fs, @"subdir\subdir_file.txt"));
        }

        Assert.False(stream.CanRead);
    }

    [Fact]
    public void ListsFilesAndImplicitDirectories()
    {
        using var fs = OpenFileSystem();

        Assert.Equal(["subdir"], fs.GetDirectories("", "*", SearchOption.AllDirectories));
        Assert.Equal(["test.txt"], fs.GetFiles("", "*", SearchOption.TopDirectoryOnly));
        Assert.Equal(["test.txt", SubdirFilePath], fs.GetFiles("", "*", SearchOption.AllDirectories).OrderByDescending(path => path, StringComparer.Ordinal));
        Assert.Equal([SubdirFilePath], fs.GetFiles("subdir"));
        Assert.Equal([SubdirFilePath], fs.GetFiles("", "subdir_*.txt", SearchOption.AllDirectories));

        Assert.True(fs.DirectoryExists("subdir"));
        Assert.False(fs.FileExists("subdir"));
        Assert.True(fs.FileExists("test.txt"));
        Assert.False(fs.DirectoryExists("test.txt"));
    }

    [Theory]
    [InlineData(@"subdir\subdir_file.txt")]
    [InlineData("subdir/subdir_file.txt")]
    [InlineData(@"\SUBDIR\Subdir_File.TXT")]
    public void ResolvesPathVariants(string path)
    {
        using var fs = OpenFileSystem();

        Assert.True(fs.FileExists(path));
        Assert.Equal(SubdirFileContents, ReadText(fs, path));
    }

    [Fact]
    public void ReadsFilesInAnyOrderAndRepeatedly()
    {
        using var fs = OpenFileSystem();

        // Both files share one compressed folder, where the subdirectory file is stored last.
        Assert.Equal(SubdirFileContents, ReadText(fs, SubdirFilePath));
        Assert.Equal(RootFileContents, ReadText(fs, "test.txt"));
        Assert.Equal(SubdirFileContents, ReadText(fs, SubdirFilePath));
    }

    [Fact]
    public void OpenFilesAreIndependentAndSeekable()
    {
        using var fs = OpenFileSystem();
        using var first = fs.OpenFile("test.txt", FileMode.Open, FileAccess.Read);
        using var second = fs.OpenFile("test.txt", FileMode.Open, FileAccess.Read);

        Assert.True(first.CanSeek);
        Assert.Equal(RootFileContents.Length, first.Length);

        first.Position = 6;
        Assert.Equal('W', first.ReadByte());
        Assert.Equal('H', second.ReadByte());

        first.Position = 0;
        Assert.Equal('H', first.ReadByte());

        first.Position = first.Length;
        Assert.Equal(-1, first.ReadByte());
    }

    /// <summary>
    /// Files that are at least as long as the chunk size use a sparse buffer instead of a single array.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    public void ReadsSameContentsForAnyBufferChunkSize(int chunkSize)
    {
        using var fs = OpenFileSystem();
        fs.FileDatabufferChunkSize = chunkSize;

        Assert.Equal(RootFileContents, ReadText(fs, "test.txt"));
        Assert.Equal(SubdirFileContents, ReadText(fs, SubdirFilePath));

        using var file = fs.OpenFile("test.txt", FileMode.Open, FileAccess.Read);
        Assert.Equal(RootFileContents.Length, file.Length);
        Assert.False(file.CanWrite);
    }

    [Fact]
    public void ReportsSizesAttributesAndLabel()
    {
        using var fs = OpenFileSystem();

        Assert.Equal("test", fs.VolumeLabel);
        Assert.Equal(14, fs.GetFileLength("test.txt"));
        Assert.Equal(13, fs.GetFileLength(SubdirFilePath));
        Assert.Equal(FileAttributes.Archive, fs.GetAttributes("test.txt"));
        Assert.Equal(FileAttributes.Archive, fs.GetAttributes(SubdirFilePath));
        Assert.True(fs.GetAttributes("subdir").HasFlag(FileAttributes.Directory));

        // Each file is rounded up to a 4096 byte allocation unit.
        Assert.Equal(2 * 4096, fs.UsedSpace);
    }

    /// <summary>
    /// Cabinets store local time without a time zone, so the local time must match the stored one.
    /// </summary>
    [Fact]
    public void ReportsStoredTimestampsAsLocalTime()
    {
        using var fs = OpenFileSystem();

        AssertTimes("test.txt", new DateTime(2026, 12, 19, 1, 41, 24, DateTimeKind.Local));
        AssertTimes(SubdirFilePath, new DateTime(2026, 12, 19, 1, 41, 44, DateTimeKind.Local));

        void AssertTimes(string path, DateTime expected)
        {
            var info = fs.GetFileInfo(path);

            Assert.Equal(expected, info.LastWriteTime);
            Assert.Equal(expected.ToUniversalTime(), info.LastWriteTimeUtc);

            // The kind is checked separately since DateTime comparisons ignore it. This also detects
            // missing conversion on computers where local time is UTC.
            Assert.Equal(DateTimeKind.Utc, fs.GetLastWriteTimeUtc(path).Kind);
            Assert.Equal(DateTimeKind.Utc, fs.GetCreationTimeUtc(path).Kind);
            Assert.Equal(DateTimeKind.Utc, fs.GetLastAccessTimeUtc(path).Kind);
        }
    }

    [Fact]
    public void MissingFileIsReported()
    {
        using var fs = OpenFileSystem();

        Assert.False(fs.Exists("missing.txt"));
        Assert.Throws<FileNotFoundException>(() => fs.OpenFile("missing.txt", FileMode.Open, FileAccess.Read));
        Assert.Throws<FileNotFoundException>(() => fs.OpenFile("subdir", FileMode.Open, FileAccess.Read));
    }

    [Fact]
    public void FileSystemIsReadOnly()
    {
        using var fs = OpenFileSystem();

        Assert.False(fs.CanWrite);
        Assert.Throws<IOException>(() => fs.CreateDirectory("new"));
        Assert.Throws<IOException>(() => fs.DeleteFile("test.txt"));
        Assert.Throws<IOException>(() => fs.DeleteDirectory("subdir", recursive: true));

        using (var file = fs.OpenFile("test.txt", FileMode.Open, FileAccess.Read))
        {
            Assert.False(file.CanWrite);
        }

        Assert.Equal(RootFileContents, ReadText(fs, "test.txt"));
        Assert.Equal(SubdirFileContents, ReadText(fs, SubdirFilePath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DisposeClosesSourceStreamOnlyWhenOwned(bool ownsStream)
    {
        using var stream = OpenCab();

        using (var fs = new CabFileSystem(stream, "test", ownsStream))
        {
            Assert.Equal(RootFileContents, ReadText(fs, "test.txt"));
            Assert.True(stream.CanRead);
        }

        Assert.Equal(!ownsStream, stream.CanRead);
    }

    [Fact]
    public void OpensFromBeginningOfStreamRegardlessOfPosition()
    {
        using var stream = OpenCab();
        stream.Position = stream.Length;

        using var fs = new CabFileSystem(stream, "test", ownsStream: false);

        Assert.Equal(RootFileContents, ReadText(fs, "test.txt"));
    }

    [Fact]
    public void FileStreamConstructorUsesFileNameAsLabel()
    {
        var path = Path.GetTempFileName();

        try
        {
            File.WriteAllBytes(path, CabData);

            using (var fs = new CabFileSystem(File.OpenRead(path), ownsStream: true))
            {
                Assert.Equal(Path.GetFileName(path), fs.VolumeLabel);
                Assert.Equal(SubdirFileContents, ReadText(fs, SubdirFilePath));
            }

            Assert.Equal(CabData, File.ReadAllBytes(path));
        }
        finally
        {
            // This also fails on Windows if the file system did not close the file.
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(4)] // Signature only
    [InlineData(43)] // Within the folder record
    [InlineData(80)] // Within the file records
    public void RejectsCabinetWithTruncatedHeaders(int length)
    {
        using var stream = new MemoryStream(CabData, 0, length, writable: false);

        Assert.True(CabFileSystem.Detect(stream));
        Assert.Throws<CabinetFormatException>(() => new CabFileSystem(stream, "test", ownsStream: true));
    }

    [Theory]
    [InlineData(108)] // All headers but no data
    [InlineData(146)] // Last byte of the compressed data is missing
    public void TruncatedFileDataIsNotReturned(int length)
    {
        using var fs = new CabFileSystem(new MemoryStream(CabData, 0, length, writable: false), "test", ownsStream: true);

        Assert.Equal(14, fs.GetFileLength("test.txt"));
        AssertOpenFails(fs, "test.txt");
        AssertOpenFails(fs, SubdirFilePath);
    }

    [Fact]
    public void CorruptFileDataIsNotReturned()
    {
        var data = (byte[])CabData.Clone();
        data[data.Length - 10] ^= 0xFF; // Within the compressed data, which has a checksum

        using var fs = new CabFileSystem(new MemoryStream(data, writable: false), "test", ownsStream: true);

        Assert.Equal(14, fs.GetFileLength("test.txt"));
        AssertOpenFails(fs, "test.txt");
        AssertOpenFails(fs, SubdirFilePath);
    }

    private static void AssertOpenFails(CabFileSystem fs, string path) =>
        Assert.Throws<CabinetFormatException>(() => fs.OpenFile(path, FileMode.Open, FileAccess.Read));
}
