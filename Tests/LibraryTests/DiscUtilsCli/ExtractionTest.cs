#if NET48 || NET10_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using DiscUtilsCli;
using Spectre.Console;
using static LibraryTests.ReFs.ReFsFixtureTest;

namespace LibraryTests.Cli;

public class ExtractionTest
{
    private sealed class ExtractionFactAttribute : FactAttribute
    {
        public ExtractionFactAttribute(string? image = null)
        {
            Skip = image is null ? null : LibraryTests.ReFs.ReFsDataset.ReFs.SkipReason(image);
            if (Skip is not null) return;
            try { ExtractionDirectory.Run(Path.GetTempPath(), _ => { }); }
            catch (PlatformNotSupportedException ex) { Skip = ex.Message; }
        }
    }

    [Fact]
    public void UnsupportedPlatformRefusesBeforeCallingWriter()
    {
        using var temp = new Destination();
        bool entered = false;
        try { ExtractionDirectory.Run(temp.Path, _ => entered = true); }
        catch (PlatformNotSupportedException)
        {
            Assert.False(entered);
            Assert.Empty(Directory.GetFileSystemEntries(temp.Path));
            return;
        }
        Assert.True(entered);
    }

    private sealed class Destination : IDisposable
    {
        internal readonly string Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "discutils-" + Guid.NewGuid().ToString("N"));
        public Destination() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, true);
    }

    [ExtractionFact]
    public void PublicationPreservesCompletedFilesOnFailureAndCancellation()
    {
        using var temp = new Destination();
        var date = new DateTime(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc);
        string path = Path.Combine(temp.Path, "out");
        ExtractionDirectory.Run(temp.Path, root =>
        {
            root.WriteFile("out", false, date, date, s => s.WriteByte(42), default);
            Assert.Throws<IOException>(() => root.WriteFile("out", false, date, date, s => s.WriteByte(9), default));
            Assert.Throws<EndOfStreamException>(() => root.WriteFile("out", true, date, date, s =>
            {
                s.WriteByte(9);
                throw new EndOfStreamException();
            }, default));
            using var cancel = new CancellationTokenSource();
            Assert.Throws<OperationCanceledException>(() => root.WriteFile("out", true, date, date, s =>
            {
                s.WriteByte(9);
                cancel.Cancel();
            }, cancel.Token));
            Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(path));
            root.WriteFile("out", true, date, date, s => s.WriteByte(43), default);
            Assert.Throws<IOException>(() => root.OpenChild(".."));
            Assert.Throws<IOException>(() => root.OpenChild("child/sibling"));
        });
        Assert.Equal(new[] { path }, Directory.GetFileSystemEntries(temp.Path));
        Assert.Equal(new byte[] { 43 }, File.ReadAllBytes(path));
        Assert.Equal(date, File.GetLastWriteTimeUtc(path));
    }

#if NET10_0_OR_GREATER
    [ExtractionFact]
    public void LinkedDirectoryIsRefusedAndFinalLinkDoesNotRedirectPublication()
    {
        using var destination = new Destination();
        using var other = new Destination();
        Directory.CreateDirectory(Path.Combine(other.Path, "Case"));
        bool distinctCase = !Directory.Exists(Path.Combine(other.Path, "case"));
        string link = Path.Combine(destination.Path, "sub");
        string outside = Path.Combine(other.Path, "original");
        File.WriteAllText(outside, "complete");
        try { Directory.CreateSymbolicLink(link, other.Path); }
        catch (UnauthorizedAccessException) when (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) { return; }
        try
        {
            Assert.Throws<IOException>(() => ExtractionDirectory.Run(link, _ => Assert.Fail("followed directory link")));
            ExtractionDirectory.Run(destination.Path, root => Assert.Throws<IOException>(() => root.OpenChild("sub")));
            File.CreateSymbolicLink(Path.Combine(destination.Path, "file"), outside);
            ExtractionDirectory.Run(destination.Path, root =>
            {
                root.WriteFile("file", true, DateTime.UtcNow, DateTime.UtcNow, s => s.WriteByte(4), default);
                using var first = root.OpenChild("Case");
                using var second = root.OpenChild("case");
            });
            Assert.Equal("complete", File.ReadAllText(outside));
            Assert.Equal(new byte[] { 4 }, File.ReadAllBytes(Path.Combine(destination.Path, "file")));
            Assert.Equal(distinctCase ? 2 : 1, Directory.GetDirectories(destination.Path).Count(s => Path.GetFileName(s).Equals("case", StringComparison.OrdinalIgnoreCase)));
        }
        finally { Directory.Delete(link); }
    }
#endif

    [ExtractionFact("w2025-dedup")]
    public void OrdinaryAndNamedExtractionUseThePublishedBytes()
    {
        using var temp = new Destination();
        using var fs = OpenVolume("w2025-dedup", out var image);
        using (image)
        using (var messages = new StringWriter())
        {
            const string path = "d/withads.bin";
            var root = Path.Combine(temp.Path, "new");
            var normal = Extraction.Run(fs, path, root, false, messages, null, default);
            Assert.True(normal.Failures == 0, messages.ToString());
            var console = AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(messages) });
            var ads = Extraction.RunStream(fs, path, "ads", 100000, fs.GetLastWriteTimeUtc(path), root, false, console, default);
            Assert.True(ads.Failures == 0, messages.ToString());
            foreach (var name in new[] { "withads.bin", "withads.bin_ads" })
            {
                using var file = File.OpenRead(Path.Combine(root, name));
                using var expected = fs.OpenStream(path, name.EndsWith("_ads", StringComparison.Ordinal) ? "ads" : "");
                Assert.Equal(LibraryTests.Dataset.DatasetManifest.Sha256Hex(expected), LibraryTests.Dataset.DatasetManifest.Sha256Hex(file));
            }
        }
    }

    private sealed class Owner(bool fail) : IDisposable
    {
        internal int Calls;
        public void Dispose()
        {
            Calls++;
            if (fail) throw new IOException("close failed");
        }
    }

    [Fact]
    public void DisposalAttemptsAllIndependentOwners()
    {
        var fs = new Owner(true);
        var volume = new Owner(true);
        var disks = new Owner(false);
        var error = Assert.Throws<AggregateException>(() => OpenedImage.DisposeAll([fs, volume, disks]));
        Assert.Equal(2, error.InnerExceptions.Count);
        Assert.Equal(new[] { 1, 1, 1 }, new[] { fs.Calls, volume.Calls, disks.Calls });
    }
}
#endif
