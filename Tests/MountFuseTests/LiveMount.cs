using DiscUtils;
using DiscUtils.Fat;
using DiscUtils.MountFuse;
using FuseDotNet;
using System;
using System.IO;
using System.Runtime.Versioning;
using System.Text;

namespace MountFuseTests;

/// <summary>Foreground child for the opt-in live mount script. All data is disposable.</summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("freebsd")]
internal static class LiveMount
{
    public static int Main(string[] args)
    {
        if (args is not [var mode, var mount, var marker] || mode is not ("failure" or "rw" or "ro" or "identity"))
        {
            return 2;
        }

        if (mode == "identity")
        {
            using var provider = new RenameFileSystem();
            provider.Seed("/MARK.TXT", Encoding.ASCII.GetBytes(marker));
            provider.Seed("/a", 1, 2, 3, 4);
            provider.Seed("/b", 9, 9, 9);
            using var operations = new FuseDiscUtils(provider, FuseDiscUtilsOptions.LeaveFSOpen);
            operations.Mount(["DiscUtils", "-f", "-s", "-o", $"fsname={marker},attr_timeout=0,entry_timeout=0", mount]);
            return provider.GetFileLength("/a") == 3 && provider.GetFileLength("/c") == 2 ? 0 : 1;
        }

        using var image = new MemoryStream();
        using (var seed = FatFileSystem.FormatFloppy(image, FloppyDiskType.HighDensity, "LIVETEST   "))
        {
            using var file = seed.OpenFile("MARK.TXT", FileMode.Create, FileAccess.Write);
            file.Write(Encoding.ASCII.GetBytes(marker));
        }

        var bytes = image.ToArray();
        using var backing = new MemoryStream(bytes, writable: mode == "rw");
        using (var fs = new FatFileSystem(backing))
        using (var adapter = new FuseDiscUtils(fs, FuseDiscUtilsOptions.LeaveFSOpen))
        {
            var options = mode switch
            {
                "failure" => "invalid_discutils_mount_option",
                "ro" => $"ro,fsname={marker}",
                _ => $"fsname={marker}"
            };
            try
            {
                adapter.Mount(["DiscUtils", "-f", "-o", options, mount]);
            }
            catch (FuseMountException ex) when (mode == "failure" && ex.Result != FuseMainResult.Success)
            {
                Console.WriteLine(ex.Result);
                return 0;
            }
        }

        if (mode == "rw")
        {
            using var copy = new MemoryStream(bytes, writable: false);
            using var reopened = new FatFileSystem(copy);
            using var file = reopened.OpenFile("FINAL.TXT", FileMode.Open, FileAccess.Read);
            using var reader = new StreamReader(file);
            return reader.ReadToEnd() == "abcd" ? 0 : 1;
        }

        return mode == "ro" && bytes.AsSpan().SequenceEqual(image.ToArray()) ? 0 : 1;
    }
}
