// SPDX-License-Identifier: MIT
#if NETCOREAPP

using System;
using System.IO;
using DiscUtils.Iso9660;
using DiscUtils.Udf;
using LibraryTests.Helpers;
using LibraryTests.Lvm;
using LibraryTests.SquashFs;

namespace LibraryTests.Utilities;

/// <summary>Exercise the actual entry points, including registration, diagnostics and process exit codes.</summary>
public sealed class DiskUtilityTest : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("discutils-inspect-");

    /// <inheritdoc/>
    public void Dispose() => _directory.Delete(recursive: true);

    [Fact]
    public void UnsupportedSpaceDoesNotHideFilesOrSubsequentVolumes()
    {
        var isoPath = Path.Combine(_directory.FullName, "first.iso");
        var iso = new CDBuilder { VolumeIdentifier = "FIRST" };
        iso.AddFile("FIRST.TXT", [1]);
        iso.Build(isoPath);

        var udfPath = Path.Combine(_directory.FullName, "second.iso");
        var udf = new UdfBuilder { VolumeIdentifier = "SECOND" };
        udf.AddFile("second.txt", [2]);
        udf.Build(udfPath);

        // The optical images need 2048-byte sectors. Let each extension select its own disk type.
        var squashPath = Save("third.img", SquashFixtures.Open("huge-sparse.sqsh"));
        var extPath = Save("last.img", Helpers.Helpers.LoadTestDataFileFromGZipFile("Ext", "data.ext4.dat.gz"));

        var output = Run("DiskDump", 0, "-sf", isoPath, udfPath, squashPath, extPath).StandardOutput;
        Assert.Contains($"Size: {new FileInfo(isoPath).Length} bytes", output);
        Assert.Contains("FIRST.TXT", output);
        Assert.Contains("second.txt", output);
        Assert.Contains("huge.bin", output);
        Assert.Contains("blah.txt", output);
        var lines = output.Split('\n');
        Assert.Equal(2, Array.FindAll(lines, line => line.Contains("Size: <unsupported>")).Length);
        Assert.Single(lines, line => line.Contains("Available Space:"));
        Assert.Single(lines, line => line.Contains("Used Space:"));
    }

    [Theory]
    [InlineData("DiskDump")]
    [InlineData("VolInfo")]
    public void DiskTypeHelpAndValidationUseRegisteredIdentifiers(string tool)
    {
        var help = Run(tool, 0, "-help").StandardOutput;
        Assert.Contains("RAW", help);
        Assert.Contains("Optical", help);
        Assert.DoesNotContain("file extension", help);

        var image = Path.Combine(_directory.FullName, "disc.iso");
        new CDBuilder().Build(image);
        Assert.Contains("Healthy", Run(tool, 0, image).StandardOutput);
        Assert.Contains("Healthy", Run(tool, 0, "-disktype", "oPtIcAl", image).StandardOutput);
    }

    [Theory]
    [InlineData("DiskDump")]
    [InlineData("VolInfo")]
    public void RejectsIsoExtensionAsDiskType(string tool)
    {
        var image = Path.Combine(_directory.FullName, "disc.iso");
        new CDBuilder().Build(image);
        var invalid = Run(tool, 1, "-dt", "iso", image);
        Assert.Contains("Unknown disk type 'iso'", invalid.StandardError);
        Assert.Contains("Optical", invalid.StandardError);
        Assert.DoesNotContain("Healthy", invalid.StandardOutput);
    }

    [Theory]
    [InlineData("DiskDump")]
    [InlineData("VolInfo")]
    public void UnrecognizedImageDoesNotHideFollowingDiskOrReturnSuccess(string tool)
    {
        var unknown = Path.Combine(_directory.FullName, "disk.unknown");
        File.WriteAllBytes(unknown, new byte[4096]);
        var iso = Path.Combine(_directory.FullName, "disc.iso");
        new CDBuilder().Build(iso);

        var result = Run(tool, 1, unknown, iso);
        Assert.Contains("disk.unknown", result.StandardError);
        Assert.Contains("Healthy", result.StandardOutput);
    }

    [Fact]
    public void DiskBytesUsesTheForcedTypeAndSkipsFailedInputs()
    {
        var raw = Path.Combine(_directory.FullName, "disk.raw");
        var bytes = new byte[65536];
        "MARKER"u8.CopyTo(bytes);
        File.WriteAllBytes(raw, bytes);
        var missing = Path.Combine(_directory.FullName, "missing.raw");
        var result = Run("DiskDump", 1, "-dt", "RaW", "-db", missing, raw);
        Assert.Contains("missing.raw", result.StandardError);
        Assert.Contains("DISK CONTENTS", result.StandardOutput);
        Assert.Contains("MARKER", result.StandardOutput);
    }

    [Fact]
    public void VolInfoDistinguishesFailedAndCompleteMirrors()
    {
        var first = Path.Combine(_directory.FullName, "first.raw");
        var second = Path.Combine(_directory.FullName, "second.raw");
        File.WriteAllBytes(first, LvmMappingTests.Raid1Member(0));
        File.WriteAllBytes(second, LvmMappingTests.Raid1Member(1));

        var incomplete = Run("VolInfo", 1, "-dt", "raw", first).StandardOutput;
        Assert.Contains("Status: Failed", incomplete);
        Assert.Contains("Linux LVM data (Missing", incomplete);

        var complete = Run("VolInfo", 0, "-disktype", "RaW", second, first).StandardOutput;
        Assert.Contains("Status: Healthy", complete);
        Assert.Contains("Type: Linux LVM data", complete);
    }

    private string Save(string name, Stream image)
    {
        var path = Path.Combine(_directory.FullName, name);
        using (image)
        using (var file = File.Create(path))
        {
            image.CopyTo(file);
        }

        return path;
    }

    private static ChildProcessResult Run(string tool, int expectedExitCode, params string[] args)
    {
        var path = Path.Combine(AppContext.BaseDirectory, tool + ".dll");
        var result = ChildProcessRunner.RunAssembly(path, args, ChildProcessRunner.ScenarioTimeout);
        Assert.True(result.ExitCode == expectedExitCode, result.Describe());
        if (expectedExitCode == 0)
        {
            Assert.Empty(result.StandardError);
        }

        return result;
    }
}

#endif
