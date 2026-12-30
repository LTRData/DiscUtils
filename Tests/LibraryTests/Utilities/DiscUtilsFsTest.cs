// SPDX-License-Identifier: MIT
#if !NET46

using System;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.Fat;
using DiscUtils.Iso9660;
using DiscUtils.Partitions;
using DiscUtils.Streams;
using DiscUtils.Wim;
using FuseDotNet;
using Xunit;
using MountProgram = DiscUtilsFs.Program;

namespace LibraryTests.Utilities;

[Collection("DiscUtilsFs console")]
public class DiscUtilsFsTest
{
    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(37)]
    public void FuseMountReturnsExactStatus(int status)
    {
        var stdout = Console.Out;
        var stderr = Console.Error;
        using var output = new StringWriter();
        using var error = new StringWriter();
        try
        {
            Console.SetOut(output);
            Console.SetError(error);
            var result = MountProgram.RunFuseMount(() =>
            {
                if (status != 0)
                {
                    throw new FuseMountException((FuseMainResult)status);
                }
            }, null);

            Assert.Equal(status, result);
            if (status == 0)
            {
                Assert.Contains("Dismounted.", output.ToString());
                Assert.Empty(error.ToString());
            }
            else
            {
                Assert.DoesNotContain("Dismounted.", output.ToString());
                Assert.Contains(status.ToString(), error.ToString());
            }
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
        }
    }

    [Fact]
    public void ForwardsFuseArgumentsAndFiltersApplicationOptions()
    {
        string[] args = ["--vhd=disk image.vhd", "--part:1", "-w", "-n", "-m", "--noexec",
            "-d", "-f", "-V", "-o", "ro,fsname=Test", "/mount point"];
        var parsed = MountProgram.ParseArguments(args);
        Assert.Equal("disk image.vhd", parsed["--vhd"]);
        Assert.Equal("1", parsed["--part"]);
        Assert.Null(parsed["-o"]);
        Assert.Equal(new[] { "DiscUtilsFs", "-d", "-f", "-V", "-o", "ro,fsname=Test", "/mount point" },
            MountProgram.GetFuseArguments(args));
    }

    [Theory]
    [InlineData("--tmp")]
    [InlineData("--discard")]
    [InlineData("--fs=file image.img")]
    [InlineData("--wim=file.wim")]
    [InlineData("--index=1")]
    public void FiltersRemainingApplicationOptions(string option)
        => Assert.Equal(new[] { "DiscUtilsFs", "-f", "mount" },
            MountProgram.GetFuseArguments([option, "-f", "mount"]));

    [Fact]
    public void DuplicateOptionKeysRemainInvalid()
        => Assert.Throws<ArgumentException>(() => MountProgram.ParseArguments(["-o", "ro", "-o", "debug"]));

    [Theory]
    [InlineData("--vhd=image.vhd", "Missing value for argument: --part")]
    [InlineData("--wim=image.wim", "Missing value for argument: --index")]
    [InlineData("--tmp", "Missing mount point")]
    public void InvalidArgumentsFailBeforeNativeMount(string option, string message)
    {
        var previous = Console.Error;
        using var error = new StringWriter();
        try
        {
            Console.SetError(error);
            Assert.NotEqual(0, MountProgram.Main(option));
            Assert.Contains(message, error.ToString());
        }
        finally
        {
            Console.SetError(previous);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RawFilesystemAndWholeDiskRespectBackingAccess(bool writable)
    {
        DiscUtils.Complete.SetupHelper.SetupComplete();
        using var seed = new MemoryStream();
        using (var fs = FatFileSystem.FormatFloppy(seed, FloppyDiskType.HighDensity, null))
        {
            fs.WriteAllBytes("DATA.TXT", [1, 2, 3]);
        }

        var original = seed.ToArray();
        var copy = seed.ToArray();
        using var image = new MemoryStream(copy, writable);
        using (var fs = Assert.IsType<FatFileSystem>(MountProgram.DetectFileSystem("data.img", image)))
        {
            Assert.Equal(writable, fs.CanWrite);
            Assert.Equal(new byte[] { 1, 2, 3 }, fs.ReadAllBytes("DATA.TXT"));
            if (writable)
            {
                fs.WriteAllBytes("DATA.TXT", [4, 5]);
            }
            else
            {
                Assert.ThrowsAny<IOException>(() => fs.WriteAllBytes("DATA.TXT", [4, 5]));
            }
        }

        using var diskBacking = new MemoryStream(copy, writable: false);
        using var disk = new DiscUtils.Raw.Disk(diskBacking, Ownership.None);
        using var reopened = Assert.IsType<FatFileSystem>(MountProgram.SelectDiskFileSystem(disk, 0));
        Assert.False(reopened.CanWrite);
        Assert.Equal(writable ? new byte[] { 4, 5 } : new byte[] { 1, 2, 3 }, reopened.ReadAllBytes("DATA.TXT"));
        if (!writable)
        {
            Assert.Equal(original, copy);
        }
    }

    [Fact]
    public void SelectsLogicalVolumeByOneBasedIndex()
    {
        DiscUtils.Complete.SetupHelper.SetupComplete();
        using var disk = DiscUtils.Vhd.Disk.InitializeDynamic(new MemoryStream(), Ownership.Dispose, 32 * 1024 * 1024);
        var partitions = BiosPartitionTable.Initialize(disk);
        partitions.Create(12 * 1024 * 1024, WellKnownPartitionType.WindowsFat, false);
        partitions.Create(12 * 1024 * 1024, WellKnownPartitionType.WindowsFat, false);

        using (var first = FatFileSystem.FormatPartition(disk, 0, null))
        {
            first.WriteAllBytes("ID.TXT", [1]);
        }
        using (var second = FatFileSystem.FormatPartition(disk, 1, null))
        {
            second.WriteAllBytes("ID.TXT", [2]);
        }

        for (var index = 1; index <= 2; index++)
        {
            using var selected = Assert.IsType<FatFileSystem>(MountProgram.SelectDiskFileSystem(disk, index));
            Assert.Equal(new byte[] { (byte)index }, selected.ReadAllBytes("ID.TXT"));
        }
        Assert.Throws<DriveNotFoundException>(() => MountProgram.SelectDiskFileSystem(disk, 3));
        Assert.Throws<DriveNotFoundException>(() => MountProgram.SelectDiskFileSystem(disk, -1));
    }

    [Fact]
    public void DetectsIsoByExtension()
    {
        var builder = new CDBuilder { UseJoliet = true };
        builder.AddFile("DATA.TXT", new byte[] { 1, 2 });
        using var image = builder.Build();
        using var fs = Assert.IsType<CDReader>(MountProgram.DetectFileSystem("image.ISO", image));
        Assert.False(fs.CanWrite);
        Assert.Equal(new byte[] { 1, 2 }, fs.ReadAllBytes("DATA.TXT"));
    }

    [Fact]
    public void SelectsOneBasedWimIndex()
    {
        using var image = File.OpenRead(Path.Combine("..", "..", "LibraryTests", "Wim", "Data", "TestData.wim"));
        var wim = new WimFile(image);
        using var fs = MountProgram.SelectWimFileSystem(wim, 1);
        Assert.Equal(3, fs.GetFiles(fs.Root.FullName, "*.*", SearchOption.AllDirectories).Count());
        Assert.Throws<ArgumentException>(() => MountProgram.SelectWimFileSystem(wim, 0));
        Assert.Throws<ArgumentException>(() => MountProgram.SelectWimFileSystem(wim, wim.ImageCount + 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TemporaryAndDiscardModesHaveDifferentPersistence(bool discard)
    {
        using var fs = discard ? MountProgram.InitializeDiscardFs() : MountProgram.InitializeTmpFs();
        Assert.True(fs.CanWrite);
        using (var file = fs.OpenFile("DATA.TXT", FileMode.Create, FileAccess.Write))
        {
            file.WriteByte(42);
        }
        using var reopened = fs.OpenFile("DATA.TXT", FileMode.Open, FileAccess.Read);
        reopened.Position = 0;
        Assert.Equal(discard ? -1 : 42, reopened.ReadByte());
    }
}

// Console redirection must not race with other tests that use process-wide streams.
[CollectionDefinition("DiscUtilsFs console", DisableParallelization = true)]
public class DiscUtilsFsConsoleCollection;

#endif
