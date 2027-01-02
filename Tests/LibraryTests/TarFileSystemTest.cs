using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
#if NETCOREAPP
using System.Threading;
using System.Threading.Tasks;
#endif
using DiscUtils.VirtualFileSystem;

namespace LibraryTests;

public class TarFileSystemTest
{
    // Independently created with GNU tar 1.35 and gzip -n. All TAR fixtures use
    // --format=ustar --mtime=@1700000000 --owner=0 --group=0 --numeric-owner
    // --mode=u+rwX,go+rX,go-w --sort=name -b 1.
    // Plain: explicit members .gitignore gitignore .config config ordinary.txt.
    // Prefixed: the same directory archived with the member ".", including "./".
    // The UTF-8/ASCII contents are asserted below, including their final newline.
    private const string PlainArchive =
        "H4sIAAAAAAAAA+2XWwrCMBBF++0quoKapHmsp9iHAUkhjaC7N5ZGISItYkYhc35S8jMDw7mTVoN2ejCj7YpkEI/kfD498UkI5QXlgnGlCJ/" +
        "vlVKsKEm6lp6cJ9dYXxKi1h9y1G3bmbLXp273614QeAD03+C/fPHfX6H/AIy21aaxV0yAPKkOo+n1sE9Z4664EuK9//478r+u/f4XKZsKZ" +
        "O5/mP/UOafNMFXu4r5dYzX/WTR/ShWrMf8hWN5/Yfy4ATIDIP4/yX8mOOY/BADxvyH/WZz/kivMfwge73/cAFkS5p9E/IX1/38a+U9qi" +
        "f6DEOaP2iMIguTFDZllzFAAHAAA";

    private const string PrefixedArchive =
        "H4sIAAAAAAAAA+2WWQrCMBRF8+0quoIMNcN6ih0MSAptBN29sViFiLSKeQp55ydtf17g5qSXMpIcHjBKTWsgXqdnIVUpjeFy+q6FlKRQ" +
        "6bdGyHH01RBGQsz6Qyiju961tkt4Dt7P30htMH8IHvmPjffWdSP1J//dGdeAdRD6Zf5llL8oueakAMkk8/z3tq4bV8zhb369HwSW4H9n" +
        "ve1cPzSpZiz6L2Tkf7gBDPoPwc3/1h4adD9DKEte/z7qf0Jg/4Pgnn+6+rei/5VP/Y9LvP8h6Ifaumo4YwPME8qS178V/U/H/Y+rLfo" +
        "Pwd1/bIBZQtl8AhL8+G8s+y9i/8ML+g/BnD6qjyAIkhcXl/GB0AAeAAA=";

    // linked.txt was created with ln .gitignore linked.txt, then the two members
    // were archived with either no prefix or two leading "./" components.
    private const string PlainHardLinkArchive =
        "H4sIAAAAAAAAA9NLzyzJTM/LL0ploBkwAAIzExMwDQTotIGBoQmDoYmpkYm5uYEJWNzc3NyIQcGAdk5CgNLiksQioJX0sGsQgozMlJT" +
        "UPIW0zJxUroF2yyigP8jJzMtOTdErqSihnR0E8z+QjZL/DQ3NzY0ZFAz16FA4jfD8PwpGwSgYuQAALoPVvgAKAAA=";

    private const string PrefixedHardLinkArchive =
        "H4sIAAAAAAAAA+3UMQ7DIAwFUOaeghMYg0w4TyRoYjWiUkqlHL9ut3TpBKkU3mLE4r98gwEDExee8n1NqgoUA9Fniu+JaElZ8o5CQHr/" +
        "W3QDKY114uw9H2VcJUqLXX9o5hhT1lde0uXoLF170n6zcL6lCGUrdXb87L+89/133gelLTQ4Tifvf9d15/UCPH6apwAKAAA=";

    // GNU tar archive of "." with ordinary.txt containing "sample\n". GNU tar
    // writes "./" for the root; its name was changed to "." by replacing the
    // slash in the first header with NUL and recomputing the ustar checksum.
    private const string BareRootArchive =
        "H4sIAAAAAAAAA9NjoD0wAAJzU1MwDQToNJhtaGJqZGJubmACFjczMDNlUDClg9sYSotLEouAVtLDrkEI9PTzi1Iy8xKLKvVKKkpoYwcogs1M" +
        "TPDEvzlq/BsamBobMijQJU5GePwXJ+YW5KRyDbQzRsEoGAWjYBTQGQAATZq+WQAKAAA=";

    private static MemoryStream OpenArchive(string compressed)
    {
        using var buffer = new MemoryStream(Convert.FromBase64String(compressed), writable: false);
        using var gzip = new GZipStream(buffer, CompressionMode.Decompress);

        using var result = new MemoryStream();
        gzip.CopyTo(result);
        return new MemoryStream(result.ToArray(), writable: false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreservesLeadingDotsInFileAndDirectoryNames(bool prefixed)
    {
        using var archive = OpenArchive(prefixed ? PrefixedArchive : PlainArchive);
        using var fs = new TarFileSystem(archive, "test", ownsStream: false);
        AssertNamesAndContents(fs, prefixed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResolvesHardLinkTargetsWithLeadingDots(bool prefixed)
    {
        using var archive = OpenArchive(prefixed ? PrefixedHardLinkArchive : PlainHardLinkArchive);
        using var fs = new TarFileSystem(archive, "test", ownsStream: false);
        AssertHardLink(fs);
    }

    [Fact]
    public void BareDotDirectoryEntryAppliesMetadataToRoot()
    {
        using var archive = OpenArchive(BareRootArchive);
        using var fs = new TarFileSystem(archive, "test", ownsStream: false);
        AssertBareRoot(fs);
    }

#if NETCOREAPP
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AsyncPreservesLeadingDotsInFileAndDirectoryNames(bool prefixed)
    {
        using var archive = OpenArchive(prefixed ? PrefixedArchive : PlainArchive);
        using var fs = await TarFileSystem.GetTarFileSystemAsync(archive, "test", ownsStream: false, cancellationToken: CancellationToken.None);
        AssertNamesAndContents(fs, prefixed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AsyncResolvesHardLinkTargetsWithLeadingDots(bool prefixed)
    {
        using var archive = OpenArchive(prefixed ? PrefixedHardLinkArchive : PlainHardLinkArchive);
        using var fs = await TarFileSystem.GetTarFileSystemAsync(archive, "test", ownsStream: false, cancellationToken: CancellationToken.None);
        AssertHardLink(fs);
    }

    [Fact]
    public async Task AsyncBareDotDirectoryEntryAppliesMetadataToRoot()
    {
        using var archive = OpenArchive(BareRootArchive);
        using var fs = await TarFileSystem.GetTarFileSystemAsync(archive, "test", ownsStream: false, cancellationToken: CancellationToken.None);
        AssertBareRoot(fs);
    }
#endif

    private static void AssertNamesAndContents(TarFileSystem fs, bool prefixed)
    {
        Assert.Equal([".config", ".gitignore", "config", "gitignore", "ordinary.txt"],
            fs.GetFileSystemEntries("").OrderBy(path => path, StringComparer.Ordinal));
        Assert.True(fs.DirectoryExists(".config"));
        Assert.True(fs.DirectoryExists("config"));
        Assert.Equal([Path.Combine(".config", "settings.txt")], fs.GetFileSystemEntries(".config"));
        Assert.Equal([Path.Combine("config", "settings.txt")], fs.GetFileSystemEntries("config"));

        Assert.Equal("hidden file\n", ReadText(fs, ".gitignore"));
        Assert.Equal("ordinary file\n", ReadText(fs, "gitignore"));
        Assert.Equal("hidden settings\n", ReadText(fs, ".config/settings.txt"));
        Assert.Equal("ordinary settings\n", ReadText(fs, "config/settings.txt"));
        Assert.Equal("ordinary\n", ReadText(fs, "ordinary.txt"));

        if (prefixed)
        {
            AssertRootTime(fs);
        }
    }

    private static void AssertHardLink(TarFileSystem fs)
    {
        Assert.Equal([".gitignore", "linked.txt"],
            fs.GetFileSystemEntries("").OrderBy(path => path, StringComparer.Ordinal));
        Assert.Equal("hidden file\n", ReadText(fs, ".gitignore"));
        Assert.Equal("hidden file\n", ReadText(fs, "linked.txt"));
        Assert.Equal(fs.GetFileId(".gitignore"), fs.GetFileId("linked.txt"));
    }

    private static void AssertBareRoot(TarFileSystem fs)
    {
        Assert.Equal(["ordinary.txt"], fs.GetFileSystemEntries(""));
        Assert.Equal("sample\n", ReadText(fs, "ordinary.txt"));
        AssertRootTime(fs);
    }

    private static void AssertRootTime(TarFileSystem fs) =>
        Assert.Equal(new DateTime(2023, 11, 14, 22, 13, 20, DateTimeKind.Utc), fs.GetLastWriteTimeUtc(""));

    private static string ReadText(TarFileSystem fs, string path)
    {
        Assert.True(fs.FileExists(path));
        using var reader = new StreamReader(fs.OpenFile(path, FileMode.Open, FileAccess.Read), Encoding.ASCII);
        // A hard link shares the member stream; read from the beginning in each lookup.
        reader.BaseStream.Position = 0;
        return reader.ReadToEnd();
    }
}
