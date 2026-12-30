using DiscUtils;
using DiscUtils.Fat;
using DiscUtils.Iso9660;
using DiscUtils.MountFuse;
using DiscUtils.Ntfs;
using DiscUtils.VirtualFileSystem;
using FuseDotNet;
using LTRData.Extensions.Native.Memory;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MountFuseTests;

[SupportedOSPlatform("linux")]
[SupportedOSPlatform("freebsd")]
public sealed class CallbackTests : IDisposable
{
    private readonly List<GCHandle> pins = [];

    private NativeMemory<byte> Name(string path) => Buffer(Encoding.UTF8.GetBytes(path));

    private NativeMemory<byte> Buffer(byte[] bytes)
    {
        var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        pins.Add(pin);
        return new(pin.AddrOfPinnedObject(), bytes.Length);
    }

    private static FuseFileInfo Info(PosixOpenFlags flags)
    {
        FuseFileInfo info = default;
        Unsafe.AsRef(in info.flags) = flags;
        return info;
    }

    public void Dispose()
    {
        foreach (var pin in pins)
        {
            pin.Free();
        }
    }

    [Fact]
    public void RetainedDescriptorFollowsRenameAndIgnoresReusedName()
    {
        using var fs = new RenameFileSystem();
        fs.Seed("/a", 1, 2, 3, 4);
        using var adapter = new FuseDiscUtils(fs, FuseDiscUtilsOptions.LeaveFSOpen);
        IFuseOperations api = adapter;
        var info = Info(PosixOpenFlags.ReadWrite);
        var original = Name("/a");
        Assert.Equal(PosixResult.Success, api.Open(original, ref info));
        Assert.Equal(PosixResult.Success, adapter.Rename(original, Name("/c")));
        fs.Seed("/a", 8, 8, 8);
        Assert.Equal(PosixResult.Success, api.GetAttr(original, out var current));
        Assert.Equal(3, current.st_size);
        foreach (var supplied in new[] { original, Name("/c"), default })
        {
            Assert.Equal(PosixResult.Success, api.GetAttr(supplied, out var retained, ref info));
            Assert.Equal(4, retained.st_size);
        }

        Assert.Equal(PosixResult.Success, api.Truncate(original, 2, ref info));
        Assert.Equal(PosixResult.Success, api.Write(original, Buffer([7]), 1, out var written, ref info));
        Assert.Equal(1, written);
        var buffer = new byte[4];
        Assert.Equal(PosixResult.Success, api.Read(default, Buffer(buffer), 0, out var read, ref info));
        Assert.Equal(2, read);
        Assert.Equal(new byte[] { 1, 7, 0, 0 }, buffer);
        Assert.Equal(PosixResult.Success, api.Release(default, ref info));
        Assert.Null(info.Context);
        Assert.Equal(PosixResult.EBADF, api.Release(default, ref info));
        Assert.Equal(2, fs.GetFileLength("/c"));
        using var other = fs.OpenFile("/a", FileMode.Open, FileAccess.Read);
        other.ReadExactly(buffer.AsSpan(0, 3));
        Assert.Equal(new byte[] { 8, 8, 8 }, buffer[..3]);
    }

    [Theory]
    [InlineData(":", FuseRenameFlags.None, false)]
    [InlineData(":", FuseRenameFlags.None, true)]
    [InlineData(":", FuseRenameFlags.Exchange, false)]
    [InlineData(":", FuseRenameFlags.Exchange, true)]
    [InlineData("\\", FuseRenameFlags.Exchange, false)]
    public void RenameLeavesLiteralSiblingsBoundToTheirOwnData(string separator, FuseRenameFlags flags, bool openTarget)
    {
        using var fs = new RenameFileSystem();
        fs.Seed("/a", 5);
        fs.Seed("/c", 6);
        var retained = (openTarget ? "/c" : "/a") + separator + "part";
        var other = (openTarget ? "/a" : "/c") + separator + "part";
        fs.Seed(retained, 1, 2, 3, 4);
        fs.Seed(other, 7, 8, 9);
        using IFuseOperations api = new FuseDiscUtils(fs, FuseDiscUtilsOptions.LeaveFSOpen);
        var info = Info(PosixOpenFlags.ReadWrite);
        Assert.Equal(PosixResult.Success, api.Open(Name(retained), ref info));
        Assert.Equal(PosixResult.Success, api.Rename(Name("/a"), Name("/c"), flags));
        Assert.Equal(PosixResult.Success, api.Truncate(Name(other), 1));
        var fresh = Info(PosixOpenFlags.ReadWrite);
        Assert.Equal(PosixResult.Success, api.Open(Name(other), ref fresh));
        var bytes = new byte[4];
        Assert.Equal(PosixResult.Success, api.Read(default, Buffer(bytes), 0, out var read, ref fresh));
        Assert.Equal(1, read);
        Assert.Equal(7, bytes[0]);
        Assert.Equal(PosixResult.Success, api.Release(default, ref fresh));
        Assert.Equal(PosixResult.Success, api.UTime(default, default, new(123, 0), ref info));
        Assert.Equal(DateTime.UnixEpoch.AddSeconds(123), fs.GetFileSystemInfo(retained).LastWriteTimeUtc);
        Assert.Equal(PosixResult.Success, api.Release(default, ref info));

        using var original = fs.OpenFile(retained, FileMode.Open, FileAccess.Read);
        Assert.Equal(4, original.Length);
        original.ReadExactly(bytes);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, bytes);
        using var shortened = fs.OpenFile(other, FileMode.Open, FileAccess.Read);
        Assert.Equal(1, shortened.Length);
        Assert.Equal(7, shortened.ReadByte());
    }

    [Fact]
    public void ExchangePublishesBothSubtreesTogether()
    {
        using var fs = new RenameFileSystem();
        fs.CreateDirectory("/a");
        fs.CreateDirectory("/b");
        fs.Seed("/a/file", 1);
        fs.Seed("/b/file", 2, 2);
        using IFuseOperations api = new FuseDiscUtils(fs, FuseDiscUtilsOptions.LeaveFSOpen);
        var a = Info(PosixOpenFlags.ReadWrite);
        var b = Info(PosixOpenFlags.ReadWrite);
        Assert.Equal(PosixResult.Success, api.Open(Name("/a/file"), ref a));
        Assert.Equal(PosixResult.Success, api.Open(Name("/b/file"), ref b));
        var before = fs.Snapshot("/a/file", "/b/file");
        Assert.Equal(PosixResult.Success, api.Rename(Name("/a"), Name("/b"), FuseRenameFlags.Exchange));
        Assert.Equal((before.Item2, before.Item1), fs.Snapshot("/a/file", "/b/file"));
        Assert.Equal(RenameOptions.Exchange, fs.LastOptions);
        var omit = new TimeSpec(0, OperatingSystem.IsLinux() ? (1 << 30) - 2 : -2);
        Assert.Equal(PosixResult.Success, api.UTime(default, omit, new(100, 500), ref a));
        Assert.Equal(PosixResult.Success, api.UTime(default, omit, new(200, 600), ref b));
        Assert.Equal(PosixResult.Success, api.GetAttr(Name("/a/file"), out var first));
        Assert.Equal(PosixResult.Success, api.GetAttr(Name("/b/file"), out var second));
        Assert.Equal(new TimeSpec(200, 600), first.st_mtim);
        Assert.Equal(new TimeSpec(100, 500), second.st_mtim);
        Assert.Equal(PosixResult.Success, api.Release(default, ref a));
        Assert.Equal(PosixResult.Success, api.Release(default, ref b));
    }

    [Theory]
    [InlineData(RenameResult.NotFound, 2)]
    [InlineData(RenameResult.DestinationExists, 17)]
    [InlineData(RenameResult.NotDirectory, 20)]
    [InlineData(RenameResult.IsDirectory, 21)]
    [InlineData(RenameResult.InvalidArgument, 22)]
    [InlineData(RenameResult.Unsupported, 22)]
    [InlineData(RenameResult.Busy, 16)]
    [InlineData(RenameResult.ReadOnly, 30)]
    [InlineData(RenameResult.AccessDenied, 13)]
    [InlineData(RenameResult.CrossDevice, 18)]
    [InlineData(RenameResult.NoSpace, 28)]
    public void ProviderRefusalPreservesBothEntries(RenameResult refusal, int errno)
    {
        using var fs = new RenameFileSystem { Refusal = refusal };
        fs.Seed("/a", 1);
        fs.Seed("/b", 2);
        var before = fs.Snapshot("/a", "/b");
        using IFuseOperations api = new FuseDiscUtils(fs, FuseDiscUtilsOptions.LeaveFSOpen);
        Assert.Equal((PosixResult)errno, api.Rename(Name("/a"), Name("/b"), FuseRenameFlags.NoReplace));
        Assert.Equal(RenameOptions.NoReplace, fs.LastOptions);
        Assert.Equal(1, fs.Calls);
        Assert.Equal(0, fs.LegacyCalls);
        Assert.Equal(before, fs.Snapshot("/a", "/b"));
        fs.Refusal = null;
        Assert.Equal(PosixResult.Success, api.Rename(Name("/a"), Name("/b"), FuseRenameFlags.Exchange));
    }

    [Fact]
    public void FlagsAndAliasNoOp()
    {
        using var fs = new RenameFileSystem();
        fs.Seed("/a", 9);
        fs.Alias("/a", "/b");
        using var adapter = new FuseDiscUtils(fs, FuseDiscUtilsOptions.LeaveFSOpen);
        IFuseOperations api = adapter;
        var a = Name("/a");
        var b = Name("/b");
        Assert.Equal(PosixResult.EINVAL, api.Rename(a, b, FuseRenameFlags.Exchange | FuseRenameFlags.NoReplace));
        Assert.Equal(PosixResult.EINVAL, api.Rename(a, b, (FuseRenameFlags)128));
        Assert.Equal(0, fs.Calls);
        Assert.Equal(PosixResult.EEXIST, api.Rename(a, b, FuseRenameFlags.NoReplace));
        Assert.Equal(PosixResult.Success, adapter.Rename(a, b));
        Assert.True(fs.FileExists("/a") && fs.FileExists("/b"));
        fs.Refusal = RenameResult.Unsupported;
        Assert.Equal(PosixResult.ENOTSUP, adapter.Rename(a, b));
        fs.Refusal = RenameResult.NameTooLong;
        Assert.Equal(PosixResult.ENAMETOOLONG, adapter.Rename(a, b));
        fs.Refusal = RenameResult.DirectoryNotEmpty;
        Assert.Equal(OperatingSystem.IsLinux() ? LinuxResult.ENOTEMPTY : FreeBSDResult.ENOTEMPTY, adapter.Rename(a, b));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(999)]
    [InlineData(-1)]
    [InlineData(-2)]
    public void AmbiguousRenameRequiresInspectionButAllowsRelease(int fault)
    {
        using var fs = new RenameFileSystem
        {
            FailBefore = fault == -1,
            FailAfter = fault == -2,
            Refusal = fault >= 0 ? (RenameResult)fault : null
        };
        fs.Seed("/a", 1);
        using var adapter = new FuseDiscUtils(fs, FuseDiscUtilsOptions.LeaveFSOpen);
        FuseFileInfo info = default;
        Assert.Equal(PosixResult.Success, adapter.Open(Name("/a"), ref info));
        Assert.Equal(PosixResult.EIO, adapter.Rename(Name("/a"), Name("/b")));
        Assert.Equal(PosixResult.EIO, adapter.GetAttr(Name("/a"), out _, ref info));
        Assert.Equal(PosixResult.Success, adapter.Release(default, ref info));
        Assert.Equal(fault == -2, fs.FileExists("/b"));
        Assert.Equal(1, fs.Calls);
        Assert.Equal(0, fs.LegacyCalls);
    }

    [Fact]
    public async Task ExactlyOneNoReplaceWins()
    {
        using var fs = new RenameFileSystem();
        fs.Seed("/a", 1);
        fs.Seed("/b", 2);
        using var start = new Barrier(2);
        Task<RenameResult> Move(string path) => Task.Run(() =>
        {
            Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(10)));
            return fs.Rename(path, "/target", RenameOptions.NoReplace);
        });

        var results = await Task.WhenAll(Move("/a"), Move("/b")).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Contains(RenameResult.Success, results);
        Assert.Contains(RenameResult.DestinationExists, results);
        using var winner = fs.OpenFile("/target", FileMode.Open, FileAccess.Read);
        Assert.Equal(results[0] == RenameResult.Success ? 1 : 2, winner.ReadByte());
    }

    [Fact]
    public void OrdinaryReplacementPreservesDisplacedStreamAndAdapterGuardsVictim()
    {
        using var fs = new RenameFileSystem();
        fs.Seed("/a", 1);
        fs.Seed("/b", 2);
        using var adapter = new FuseDiscUtils(fs, FuseDiscUtilsOptions.LeaveFSOpen);
        FuseFileInfo info = default;
        Assert.Equal(PosixResult.Success, adapter.Open(Name("/b"), ref info));
        Assert.Equal(PosixResult.EBUSY, adapter.Rename(Name("/a"), Name("/b")));
        Assert.Equal(0, fs.Calls);
        Assert.Equal(PosixResult.Success, adapter.Release(default, ref info));
        using var old = fs.OpenFile("/b", FileMode.Open, FileAccess.Read);
        Assert.Equal(RenameResult.Success, fs.Rename("/a", "/b", RenameOptions.None));
        Assert.Equal(2, old.ReadByte());
        using var current = fs.OpenFile("/b", FileMode.Open, FileAccess.Read);
        Assert.Equal(1, current.ReadByte());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WritableImageRoundTrip(bool ntfs)
    {
        using var image = new MemoryStream();
        var geometry = Geometry.FromCapacity(16L * 1024 * 1024);
        using (DiscFileSystem fs = ntfs
            ? NtfsFileSystem.Format(image, "", geometry, 0, geometry.TotalSectorsLong)
            : FatFileSystem.FormatFloppy(image, FloppyDiskType.HighDensity, "FUSETEST   "))
        using (var adapter = new FuseDiscUtils(fs, FuseDiscUtilsOptions.LeaveFSOpen))
        {
            IFuseOperations api = adapter;
            var a = Name("/A.TXT");
            var b = Name("/B.TXT");
            var handle = Info(PosixOpenFlags.ReadWrite);
            Assert.Equal(PosixResult.ENOENT, api.Truncate(a, 2));
            Assert.Equal(PosixResult.Success, api.Create(a, 0, ref handle));
            Assert.Equal(PosixResult.Success, api.Write(a, Buffer([1, 2, 3]), 0, out _, ref handle));
            Assert.Equal(PosixResult.EBUSY, adapter.Rename(a, b));
            Assert.Equal(PosixResult.EBUSY, api.Unlink(a));
            Assert.Equal(PosixResult.EINVAL, api.Rename(a, b, FuseRenameFlags.Exchange));
            Assert.Equal(PosixResult.Success, api.Truncate(default, 2, ref handle));
            var append = Info(PosixOpenFlags.Write | PosixOpenFlags.Append);
            Assert.Equal(PosixResult.Success, api.Open(a, ref append));
            Assert.Equal(PosixResult.Success, api.Write(a, Buffer([4]), 0, out _, ref append));
            Assert.Equal(PosixResult.Success, api.Release(a, ref append));
            Assert.Equal(PosixResult.Success, api.Flush(a, ref handle));
            Assert.Equal(PosixResult.Success, api.Flush(a, ref handle));
            Assert.Equal(PosixResult.Success, api.Release(a, ref handle));
            Assert.Equal(PosixResult.Success, adapter.Rename(a, b));
            FuseFileInfo directory = default;
            Assert.Equal(PosixResult.Success, api.OpenDir(Name("/"), ref directory));
            Assert.Equal(PosixResult.Success, api.ReadDir(default, out var entries, ref directory, 0, FuseReadDirFlags.ReaddirPlus));
            Assert.Equal(PosixResult.Success, api.ReleaseDir(default, ref directory));
            Assert.Single(entries, item => item.Name == ".");
            Assert.Single(entries, item => item.Name == "..");
            Assert.Contains(entries, item => item.Name == "B.TXT");
            Assert.Equal(PosixResult.Success, api.Create(a, 0, ref handle));
            Assert.Equal(PosixResult.Success, api.Release(a, ref handle));
            Assert.Equal(PosixResult.Success, api.Unlink(a));
        }

        using var copy = new MemoryStream(image.ToArray(), writable: false);
        using DiscFileSystem reopened = ntfs ? new NtfsFileSystem(copy) : new FatFileSystem(copy);
        Assert.False(reopened.FileExists("A.TXT"));
        Assert.Equal(3, reopened.GetFileLength("B.TXT"));
        using var content = reopened.OpenFile("B.TXT", FileMode.Open, FileAccess.Read);
        var bytes = new byte[3];
        content.ReadExactly(bytes);
        Assert.Equal(new byte[] { 1, 2, 4 }, bytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WriteOnlyCreateAndAppendPreserveAccessAndContents(bool ntfs)
    {
        using var image = new MemoryStream();
        var geometry = Geometry.FromCapacity(16L * 1024 * 1024);
        using DiscFileSystem fs = ntfs
            ? NtfsFileSystem.Format(image, "", geometry, 0, geometry.TotalSectorsLong)
            : FatFileSystem.FormatFloppy(image, FloppyDiskType.HighDensity, "FUSETEST   ");
        using IFuseOperations api = new FuseDiscUtils(fs, FuseDiscUtilsOptions.LeaveFSOpen);
        var name = Name("/DATA.TXT");
        var create = Info(PosixOpenFlags.Write);
        Assert.Equal(PosixResult.Success, api.Create(name, 0, ref create));
        Assert.Equal(PosixResult.Success, api.Write(default, Buffer([1, 2, 3]), 0, out var written, ref create));
        Assert.Equal(3, written);
        Assert.Equal(PosixResult.EBADF, api.Read(default, Buffer([0]), 0, out _, ref create));
        Assert.Equal(PosixResult.Success, api.Release(default, ref create));

        var append = Info(PosixOpenFlags.Write | PosixOpenFlags.Append);
        Assert.Equal(PosixResult.Success, api.Open(name, ref append));
        Assert.Equal(PosixResult.EBADF, api.Read(default, Buffer([0]), 0, out _, ref append));
        Assert.Equal(PosixResult.Success, api.Write(default, Buffer([4]), 0, out written, ref append));
        Assert.Equal(1, written);
        Assert.Equal(PosixResult.Success, api.Release(default, ref append));
        Assert.Equal([1, 2, 3, 4], fs.ReadAllBytes("DATA.TXT"));
    }

    // Run each operation in a fresh process. FuseDotNet caches layout initialization failures.
    internal void CheckMissingNativeLayout(bool create)
    {
        var attempted = false;
        NativeLibrary.SetDllImportResolver(typeof(FuseFileInfo).Assembly, (name, _, _) =>
        {
            if (name.Contains("fuse", StringComparison.OrdinalIgnoreCase))
            {
                attempted = true;
                throw new DllNotFoundException(name);
            }

            return IntPtr.Zero;
        });

        using var image = new MemoryStream();
        using var fs = FatFileSystem.FormatFloppy(image, FloppyDiskType.HighDensity, "FUSETEST   ");
        using IFuseOperations api = new FuseDiscUtils(fs, FuseDiscUtilsOptions.LeaveFSOpen);
        var path = Name("/DATA.TXT");
        var flags = create ? PosixOpenFlags.Write : PosixOpenFlags.Write | PosixOpenFlags.Truncate;
        var connection = new FuseConnInfo();
        FuseConfig config = default;
        foreach (var negotiated in new[] { false, true })
        {
            if (!create)
            {
                fs.WriteAllBytes("DATA.TXT", [1, 2, 3]);
            }

            if (negotiated)
            {
                Unsafe.AsRef(in connection.proto_major) = 7;
            }

            api.Init(ref connection, ref config);
            var info = Info(flags);
            var result = create ? api.Create(path, 0, ref info) : api.Open(path, ref info);
            if (negotiated && OperatingSystem.IsFreeBSD())
            {
                Assert.True(attempted);
                Assert.Equal(PosixResult.EIO, result);
                Assert.Null(info.Context);
                if (create)
                {
                    Assert.False(fs.FileExists("DATA.TXT"));
                }
                else
                {
                    Assert.Equal([1, 2, 3], fs.ReadAllBytes("DATA.TXT"));
                }
            }
            else
            {
                Assert.False(attempted);
                Assert.Equal(PosixResult.Success, result);
                Assert.Equal(PosixResult.Success, api.Release(path, ref info));
                Assert.Empty(fs.ReadAllBytes("DATA.TXT"));
                fs.DeleteFile("DATA.TXT");
            }
        }
    }

    private sealed class FaultingImage : MemoryStream
    {
        public bool FailNextWrite { get; set; }

        private void CheckWrite()
        {
            if (FailNextWrite)
            {
                FailNextWrite = false;
                throw new IOException("Injected backing write failure");
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            CheckWrite();
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            CheckWrite();
            base.Write(buffer);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SyncReportsProviderFaultUntilLastSharedHandleCloses(bool ntfs)
    {
        using var image = new FaultingImage();
        var geometry = Geometry.FromCapacity(16L * 1024 * 1024);
        var expected = Enumerable.Repeat((byte)42, 600).ToArray();
        using (DiscFileSystem seed = ntfs
            ? NtfsFileSystem.Format(image, "", geometry, 0, geometry.TotalSectorsLong)
            : FatFileSystem.FormatFloppy(image, FloppyDiskType.HighDensity, "FUSETEST   "))
        {
            seed.WriteAllBytes("A.TXT", expected);
            seed.WriteAllBytes("B.TXT", [3]);
        }

        using (DiscFileSystem fs = ntfs ? new NtfsFileSystem(image) : new FatFileSystem(image))
        using (IFuseOperations api = new FuseDiscUtils(fs, FuseDiscUtilsOptions.LeaveFSOpen))
        {
            var name = Name("/A.TXT");
            var writer = Info(PosixOpenFlags.ReadWrite);
            FuseFileInfo reader = default;
            Assert.Equal(PosixResult.Success, api.Open(name, ref writer));
            Assert.Equal(PosixResult.Success, api.Open(name, ref reader));
            AssertSync(api, ref writer, PosixResult.Success);
            AssertSync(api, ref reader, PosixResult.Success);

            // FAT retires the resized file. NTFS also retires unrelated handles on a structural fault.
            image.FailNextWrite = true;
            Assert.Equal(PosixResult.EIO, ntfs
                ? api.Unlink(Name("/B.TXT"))
                : api.Truncate(default, 0, ref writer));
            Assert.False(image.FailNextWrite);
            Assert.False(fs.CanWrite);
            var afterFailure = image.ToArray();
            AssertSync(api, ref writer, PosixResult.EIO);
            Assert.Equal(PosixResult.Success, api.Release(default, ref writer));
            AssertSync(api, ref writer, PosixResult.EBADF);
            AssertSync(api, ref reader, PosixResult.EIO);
            Assert.Equal(PosixResult.Success, api.Release(default, ref reader));
            AssertSync(api, ref reader, PosixResult.EBADF);
            Assert.Equal(afterFailure, image.ToArray());
        }

        using var copy = new MemoryStream(image.ToArray(), writable: false);
        using DiscFileSystem reopened = ntfs ? new NtfsFileSystem(copy) : new FatFileSystem(copy);
        Assert.Equal(expected, reopened.ReadAllBytes("A.TXT"));
        Assert.Equal([3], reopened.ReadAllBytes("B.TXT"));
    }

    private static void AssertSync(IFuseOperations api, ref FuseFileInfo info, PosixResult expected)
    {
        Assert.Equal(expected, api.Flush(default, ref info));
        Assert.Equal(expected, api.FSync(default, false, ref info));
        Assert.Equal(expected, api.FSync(default, true, ref info));
        Assert.Equal(expected, api.Flush(default, ref info));
    }

    [Fact]
    public void ImmutableIsoRejectsMutations()
    {
        var builder = new CDBuilder();
        builder.AddFile("FILE.TXT", new byte[] { 1, 2, 3 });
        using var image = new MemoryStream();
        builder.Build(image);
        var before = image.ToArray();
        image.Position = 0;
        using (var fs = new CDReader(image, true, true))
        using (IFuseOperations api = new FuseDiscUtils(fs, FuseDiscUtilsOptions.LeaveFSOpen))
        {
            var name = Name("/FILE.TXT");
            var info = Info(PosixOpenFlags.Write);
            Assert.Equal(PosixResult.EROFS, api.Open(name, ref info));
            Assert.Null(info.Context);
            Assert.Equal(PosixResult.EROFS, api.Create(name, 0, ref info));
            Assert.Equal(PosixResult.EROFS, api.Rename(name, Name("/other"), FuseRenameFlags.None));
            Assert.Equal(PosixResult.EROFS, api.Unlink(name));
            Assert.Equal(PosixResult.EROFS, api.Truncate(name, 0));
            info = default;
            Assert.Equal(PosixResult.Success, api.Open(name, ref info));
            Assert.Equal(PosixResult.EROFS, api.Truncate(default, 0, ref info));
            AssertSync(api, ref info, PosixResult.Success);
            Assert.Equal(PosixResult.EROFS, api.UTime(default, default, default, ref info));
            Assert.Equal(PosixResult.Success, api.Release(default, ref info));
        }

        Assert.Equal(before, image.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MetadataAndHandleOverloads(bool sensitive)
    {
        using var fs = new VirtualFileSystem(new VirtualFileSystemOptions { CaseSensitive = sensitive });
        fs.AddFile("data", new byte[] { 1, 2, 3 });
        using var adapter = new FuseDiscUtils(fs, FuseDiscUtilsOptions.BlockExecute | FuseDiscUtilsOptions.LeaveFSOpen);
        IFuseOperations api = adapter;
        Assert.Equal(sensitive, adapter.CaseSensitive);
        var name = Name("/data");
        Assert.Equal(sensitive ? PosixResult.ENOENT : PosixResult.Success, api.GetAttr(Name("/DATA"), out _));
        Assert.Equal(PosixResult.EPERM, api.Access(name, PosixAccessMode.Execute));
        Assert.Equal(PosixResult.Success, api.Access(Name("/"), PosixAccessMode.Execute));
        var info = Info(PosixOpenFlags.ReadWrite);
        Assert.Equal(PosixResult.EBADF, api.GetAttr(name, out _, ref info));
        Assert.Equal(PosixResult.ENOENT, api.GetAttr(default, out _));
        Assert.Equal(PosixResult.Success, api.Open(name, ref info));
        Assert.Equal(PosixResult.ENOTSUP, api.ChMod(name, 0));
        Assert.Equal(PosixResult.ENOTSUP, api.ChMod(default, 0, ref info));
        Assert.Equal(PosixResult.ENOTSUP, api.ChOwn(name, 0, 0));
        Assert.Equal(PosixResult.ENOTSUP, api.ChOwn(default, 0, 0, ref info));
        Assert.Equal(PosixResult.ENOTSUP, api.FAllocate(default, 0, 0, 100, ref info));
        var omit = new TimeSpec(long.MaxValue, OperatingSystem.IsLinux() ? (1 << 30) - 2 : -2);
        var now = new TimeSpec(long.MinValue, OperatingSystem.IsLinux() ? (1 << 30) - 1 : -1);
        Assert.Equal(PosixResult.Success, api.UTime(name, now, now));
        Assert.Equal(fs.GetLastAccessTimeUtc("data"), fs.GetLastWriteTimeUtc("data"));
        var access = fs.GetLastAccessTimeUtc("data");
        Assert.Equal(PosixResult.EINVAL, api.UTime(name, default, new(1, 1000000000)));
        Assert.Equal(PosixResult.Success, api.UTime(default, omit, new(-1, 999999999), ref info));
        Assert.Equal(access, fs.GetLastAccessTimeUtc("data"));
        Assert.Equal(PosixResult.Success, api.GetAttr(default, out var stat, ref info));
        Assert.Equal(new TimeSpec(-1, 999999900), stat.st_mtim);
        Assert.Equal(3, stat.st_size);
        Assert.Equal(PosixResult.Success, api.Release(default, ref info));
    }

    [Fact]
    public void InitAndFailedOpens()
    {
        using var fs = new VirtualFileSystem(new VirtualFileSystemOptions());
        fs.AddFile("data", new byte[] { 1 });
        Assert.Throws<NotImplementedException>(() => new FuseDiscUtils(fs, FuseDiscUtilsOptions.AccessCheck));
        using IFuseOperations api = new FuseDiscUtils(fs, FuseDiscUtilsOptions.LeaveFSOpen);
        var connection = new FuseConnInfo { want = FuseCapabilities.WritebackCache | (FuseCapabilities)1 };
        FuseConfig config = default;
        api.Init(ref connection, ref config);
        Assert.Equal((FuseCapabilities)1, connection.want);
        var info = Info(PosixOpenFlags.CreateNew | PosixOpenFlags.Truncate | PosixOpenFlags.Write);
        Assert.Equal(PosixResult.EEXIST, api.Create(Name("/data"), 0, ref info));
        Assert.Null(info.Context);
        info = Info(PosixOpenFlags.Truncate);
        Assert.Equal(PosixResult.EINVAL, api.Open(Name("/data"), ref info));
        Assert.Equal(1, fs.GetFileLength("data"));
        info = Info(PosixOpenFlags.Write | PosixOpenFlags.Append);
        Assert.Equal(PosixResult.ENOENT, api.Open(Name("/missing"), ref info));
        info = Info(3);
        Assert.Equal(PosixResult.EINVAL, api.Open(Name("/data"), ref info));
        Assert.Null(info.Context);
    }

    [Fact]
    public void NamedStreamMetadataAndListingUseTheOwningFile()
    {
        using var image = new MemoryStream();
        var geometry = Geometry.FromCapacity(16L * 1024 * 1024);
        using var fs = NtfsFileSystem.Format(image, "", geometry, 0, geometry.TotalSectorsLong);
        using (var data = fs.OpenFile("Owner", FileMode.Create, FileAccess.Write))
        {
            data.WriteByte(1);
        }

        using (var stream = fs.OpenFile("Owner:extra", FileMode.Create, FileAccess.Write))
        {
            stream.Write([1, 2, 3]);
        }

        using IFuseOperations api = new FuseDiscUtils(fs, FuseDiscUtilsOptions.LeaveFSOpen);
        FuseFileInfo directory = default;
        Assert.Equal(PosixResult.Success, api.OpenDir(Name("/"), ref directory));
        Assert.Equal(PosixResult.Success, api.ReadDir(default, out var entries, ref directory, 0, FuseReadDirFlags.ReaddirPlus));
        Assert.Equal(PosixResult.Success, api.ReleaseDir(default, ref directory));
        Assert.Contains(entries, e => e.Name == "Owner:extra" && e.Stat.st_size == 3);
        FuseFileInfo info = default;
        Assert.Equal(PosixResult.Success, api.Open(Name("/Owner:extra"), ref info));
        Assert.Equal(PosixResult.Success, api.GetAttr(default, out var stat, ref info));
        Assert.Equal(3, stat.st_size);
        Assert.Equal(PosixResult.EBUSY, api.Unlink(Name("/Owner")));
        Assert.Equal(PosixResult.EBUSY, api.Rename(Name("/Owner"), Name("/Moved"), FuseRenameFlags.None));
        Assert.Equal(PosixResult.Success, api.Release(default, ref info));
        Assert.Equal(1, fs.GetFileLength("Owner"));
    }

    [Fact]
    public async Task AppendAndPositionedReadsAreSerialized()
    {
        using var fs = new VirtualFileSystem(new VirtualFileSystemOptions());
        fs.AddFile("data", (_, _) => new MemoryStream());
        using IFuseOperations api = new FuseDiscUtils(fs, FuseDiscUtilsOptions.LeaveFSOpen);
        var name = Name("/data");
        var writers = new FuseFileInfo[4];
        var buffers = new NativeMemory<byte>[writers.Length];
        for (var i = 0; i < writers.Length; i++)
        {
            writers[i] = Info(PosixOpenFlags.ReadWrite | PosixOpenFlags.Append);
            buffers[i] = Buffer(Enumerable.Repeat((byte)i, 8).ToArray());
            Assert.Equal(PosixResult.Success, api.Open(name, ref writers[i]));
        }

        var tasks = Enumerable.Range(0, writers.Length).Select(i => Task.Run(() =>
        {
            for (var n = 0; n < 100; n++)
            {
                Assert.Equal(PosixResult.Success, api.Write(default, buffers[i], 0, out var count, ref writers[i]));
                Assert.Equal(8, count);
            }
        }));
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(15));
        var contents = new byte[3200];
        Assert.Equal(PosixResult.Success, api.Read(default, Buffer(contents), 0, out var read, ref writers[0]));
        Assert.Equal(contents.Length, read);
        foreach (var record in contents.Chunk(8))
        {
            Assert.All(record, value => Assert.Equal(record[0], value));
        }

        for (var i = 0; i < writers.Length; i++)
        {
            Assert.Equal(800, contents.Count(value => value == i));
            Assert.Equal(PosixResult.Success, api.Release(default, ref writers[i]));
        }
    }

    [Fact]
    public void ForeignAndRetiredContextsCannotReachTheStream()
    {
        using var fs = new VirtualFileSystem(new VirtualFileSystemOptions());
        using var data = new MemoryStream();
        fs.AddFile("data", (_, _) => data);
        using var first = new FuseDiscUtils(fs, FuseDiscUtilsOptions.LeaveFSOpen);
        using var second = new FuseDiscUtils(fs, FuseDiscUtilsOptions.LeaveFSOpen);
        FuseFileInfo info = default;
        Assert.Equal(PosixResult.Success, first.Open(Name("/data"), ref info));
        Assert.Equal(PosixResult.EBADF, second.Release(default, ref info));
        Assert.NotNull(info.Context);
        first.Dispose();
        Assert.False(data.CanRead);
        Assert.Equal(PosixResult.EBADF, first.Release(default, ref info));
        Assert.Null(info.Context);
        Assert.True(fs.FileExists("data"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void WofDependenciesAreProtectedBeforeDispatch(bool directPayload, bool removePayload)
    {
        using var image = new MemoryStream();
        var geometry = Geometry.FromCapacity(16L * 1024 * 1024);
        using var fs = NtfsFileSystem.Format(image, "", geometry, 0, geometry.TotalSectorsLong);
        using (fs.OpenFile("file", FileMode.Create))
        {
        }

        fs.SetAttributes("file", fs.GetAttributes("file") | FileAttributes.SparseFile);
        using (var stream = fs.OpenFile("file", FileMode.Open))
        {
            stream.SetLength(4096);
        }

        // One literal XPRESS4K block, WOF v1 and file provider v1.
        var block = new byte[4096];
        block[0] = 42;
        using (var payload = fs.OpenFile("file:WofCompressedData", FileMode.Create))
        {
            payload.Write(block);
        }

        var metadata = new byte[16];
        metadata[0] = 1;
        metadata[4] = 2;
        metadata[8] = 1;
        fs.SetReparsePoint("file", new ReparsePoint(unchecked((int)0x80000017), metadata));
        using IFuseOperations api = new FuseDiscUtils(fs, FuseDiscUtilsOptions.LeaveFSOpen);
        var file = Name("/file");
        var data = Name("/file:WofCompressedData");
        FuseFileInfo reader = default;
        Assert.Equal(PosixResult.Success, api.Open(directPayload ? data : file, ref reader));
        var before = image.ToArray();
        var writer = Info(PosixOpenFlags.Write);
        Assert.Equal(PosixResult.EBUSY, removePayload ? api.Unlink(data) : api.Open(file, ref writer));
        Assert.Null(writer.Context);
        Assert.Equal(before, image.ToArray());
        var actual = new byte[block.Length];
        Assert.Equal(PosixResult.Success, api.Read(default, Buffer(actual), 0, out var read, ref reader));
        Assert.Equal(actual.Length, read);
        Assert.Equal(block, actual);
        Assert.Equal(PosixResult.Success, api.Release(default, ref reader));
    }

    [Fact]
    public void InvalidRequestsAndLifetimeErrors()
    {
        using var fs = new RenameFileSystem();
        fs.Seed("/file", 1);
        fs.CreateDirectory("/dir");
        fs.CreateDirectory("/other");
        fs.Seed("/dir/data", 1);
        Assert.Equal(RenameResult.NotDirectory, fs.Rename("/dir", "/file", RenameOptions.None));
        Assert.Equal(RenameResult.IsDirectory, fs.Rename("/file", "/dir", RenameOptions.None));
        Assert.Equal(RenameResult.DirectoryNotEmpty, fs.Rename("/other", "/dir", RenameOptions.None));
        Assert.Equal(RenameResult.InvalidArgument, fs.Rename("/dir", "/dir/sub", RenameOptions.None));
        Assert.Equal(RenameResult.NotFound, fs.Rename("/file", "/missing", RenameOptions.Exchange));
        Assert.Equal(RenameResult.NotFound, fs.Rename("/file", "/missing/f", RenameOptions.None));
        Assert.Equal(RenameResult.NotDirectory, fs.Rename("/other", "/file/f", RenameOptions.None));
        Assert.Throws<ArgumentNullException>(() => fs.Rename(null!, "/file", RenameOptions.None));
        fs.Dispose();
        Assert.Throws<ObjectDisposedException>(() => fs.Rename("/file", "/other", RenameOptions.None));
    }

    private sealed class FailingStream : MemoryStream
    {
        public int CloseCount { get; private set; }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                CloseCount++;
                throw new IOException("Close failed");
            }
        }
    }

    [Fact]
    public void ReleaseFailureClearsContextAndAllowsReopen()
    {
        using var fs = new VirtualFileSystem(new VirtualFileSystemOptions());
        var first = new FailingStream();
        fs.AddFile("data", (_, _) => first.CloseCount == 0 ? first : new MemoryStream());
        using var adapter = new FuseDiscUtils(fs, FuseDiscUtilsOptions.LeaveFSOpen);
        FuseFileInfo info = default;
        Assert.Equal(PosixResult.Success, adapter.Open(Name("/data"), ref info));
        Assert.Equal(PosixResult.EIO, adapter.Release(default, ref info));
        Assert.Null(info.Context);
        Assert.Equal(1, first.CloseCount);
        Assert.Equal(PosixResult.Success, adapter.Open(Name("/data"), ref info));
        Assert.Equal(PosixResult.Success, adapter.Release(default, ref info));
    }

    [Fact]
    public void ReadOnlyGrantCannotBeUpgradedByAnOverpermissiveStream()
    {
        using var fs = new VirtualFileSystem(new VirtualFileSystemOptions());
        fs.AddFile("data", (_, _) => new MemoryStream(new byte[] { 1, 2 }, writable: true));
        using IFuseOperations api = new FuseDiscUtils(fs, FuseDiscUtilsOptions.LeaveFSOpen);
        var name = Name("/data");
        FuseFileInfo reader = default;
        var writer = Info(PosixOpenFlags.Write | PosixOpenFlags.Truncate);
        Assert.Equal(PosixResult.Success, api.Open(name, ref reader));
        Assert.Equal(PosixResult.EBUSY, api.Open(name, ref writer));
        Assert.Null(writer.Context);
        Assert.Equal(PosixResult.EBUSY, api.Truncate(name, 0));
        Assert.Equal(PosixResult.EBADF, api.Truncate(name, 0, ref reader));
        Assert.Equal(PosixResult.EBADF, api.Write(name, Buffer([3]), 0, out var written, ref reader));
        Assert.Equal(0, written);
        Assert.Equal(PosixResult.Success, api.GetAttr(default, out var stat, ref reader));
        Assert.Equal(2, stat.st_size);
        Assert.Equal(PosixResult.Success, api.Release(default, ref reader));
        Assert.Equal(PosixResult.Success, api.Open(name, ref writer));
        Assert.Equal(PosixResult.Success, api.GetAttr(default, out stat, ref writer));
        Assert.Equal(0, stat.st_size);
        Assert.Equal(PosixResult.Success, api.Release(default, ref writer));
    }

    [Theory]
    [InlineData(FatType.Fat16, 65536)]
    [InlineData(FatType.Fat32, 1048576)]
    public void PartitionRenameWaitsForRelease(FatType variant, int sectors)
    {
        var path = Path.GetTempFileName();
        try
        {
            using (var backing = File.OpenWrite(path))
            {
                backing.SetLength(512L * sectors);
            }

            using (var backing = File.Open(path, FileMode.Open, FileAccess.ReadWrite))
            using (var fs = FatFileSystem.FormatPartition(backing, null, Geometry.FromCapacity(backing.Length), 0, sectors, 0))
            using (var adapter = new FuseDiscUtils(fs, FuseDiscUtilsOptions.LeaveFSOpen))
            {
                Assert.Equal(variant, fs.FatVariant);
                var a = Name("/A.TXT");
                var b = Name("/B.TXT");
                var info = Info(PosixOpenFlags.ReadWrite);
                Assert.Equal(PosixResult.Success, adapter.Create(a, 0, ref info));
                Assert.Equal(PosixResult.Success, adapter.Write(a, Buffer([5, 6]), 0, out _, ref info));
                Assert.Equal(PosixResult.EBUSY, adapter.Rename(a, b));
                Assert.Equal(PosixResult.Success, adapter.Release(default, ref info));
                Assert.Equal(PosixResult.Success, adapter.Rename(a, b));
            }

            using var copy = File.OpenRead(path);
            using var reopened = new FatFileSystem(copy);
            Assert.False(reopened.Exists("A.TXT"));
            using var data = reopened.OpenFile("B.TXT", FileMode.Open, FileAccess.Read);
            Assert.Equal(5, data.ReadByte());
            Assert.Equal(6, data.ReadByte());
            Assert.Equal(-1, data.ReadByte());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AlternateHardLinkCannotBypassOpenGuard()
    {
        using var image = new MemoryStream();
        var geometry = Geometry.FromCapacity(16L * 1024 * 1024);
        using var fs = NtfsFileSystem.Format(image, "", geometry, 0, geometry.TotalSectorsLong);
        using (var data = fs.OpenFile("original", FileMode.Create, FileAccess.Write))
        {
            data.WriteByte(6);
        }

        fs.CreateHardLink("original", "alias");
        using var adapter = new FuseDiscUtils(fs, FuseDiscUtilsOptions.LeaveFSOpen);
        var alias = Name("/alias");
        FuseFileInfo handle = default;
        Assert.Equal(PosixResult.Success, adapter.Open(Name("/original"), ref handle));
        Assert.Equal(PosixResult.EBUSY, adapter.Unlink(alias));
        Assert.Equal(PosixResult.EBUSY, adapter.Truncate(alias, 0));
        Assert.Equal(PosixResult.EBUSY, adapter.Rename(alias, Name("/third")));
        Assert.Equal(PosixResult.Success, ((IFuseOperations)adapter).GetAttr(alias, out var stat));
        Assert.True(stat.st_nlink >= 2);
        Assert.Equal(PosixResult.Success, adapter.Release(default, ref handle));
        Assert.Equal(PosixResult.Success, adapter.Unlink(alias));
        Assert.Equal(1, fs.GetFileLength("original"));
    }
}
