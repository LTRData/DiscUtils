using DiscUtils;
using DiscUtils.Fat;
using DiscUtils.MountFuse;
using DiscUtils.Ntfs;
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
        if (args is ["cli-seed", var imagePath, var imageMarker])
        {
            using var seedImage = File.Create(imagePath);
            using var fs = FatFileSystem.FormatFloppy(seedImage, FloppyDiskType.HighDensity, null);
            fs.WriteAllBytes("MARK.TXT", Encoding.ASCII.GetBytes(imageMarker));
            return 0;
        }

        if (args is ["cli-verify", var resultPath])
        {
            using var resultImage = File.OpenRead(resultPath);
            using var fs = new FatFileSystem(resultImage);
            return fs.ReadAllBytes("DATA.TXT").AsSpan().SequenceEqual("abcd"u8) ? 0 : 1;
        }

        if (args is ["missing-layout", "create" or "truncate"])
        {
            using var callbacks = new CallbackTests();
            callbacks.CheckMissingNativeLayout(args[1] == "create");
            return 0;
        }

        if (args is not [var mode, var mount, var marker] || mode is not ("failure" or "rw" or "ro" or "identity" or "ntfs" or "ntfs-ro"))
        {
            return 2;
        }

        if (mode is "ntfs" or "ntfs-ro")
        {
            return MountNtfs(mount, marker, readOnly: mode == "ntfs-ro");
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
            return reader.ReadToEnd() == "abcdXY" ? 0 : 1;
        }

        return mode == "ro" && bytes.AsSpan().SequenceEqual(image.ToArray()) ? 0 : 1;
    }

    private static int MountNtfs(string mount, string marker, bool readOnly)
    {
        using var image = new MemoryStream();
        var geometry = Geometry.FromCapacity(16L * 1024 * 1024);
        using (var seed = NtfsFileSystem.Format(image, "", geometry, 0, geometry.TotalSectorsLong))
        {
            seed.WriteAllBytes("MARK.TXT", Encoding.ASCII.GetBytes(marker));
            seed.CreateDirectory("DATA");
            seed.WriteAllBytes("DATA/BASE.TXT", "base"u8);
            seed.WriteAllBytes("DATA/BASE.TXT:extra", "stream"u8);
            // The adapter exposes existing hard links but does not implement link(2).
            seed.CreateHardLink("DATA/BASE.TXT", "DATA/ALIAS.TXT");
            seed.CreateHardLink("DATA/BASE.TXT", "DATA/DROP.TXT");
        }

        var bytes = image.ToArray();
        using (var backing = new MemoryStream(bytes, writable: !readOnly))
        using (var fs = new NtfsFileSystem(backing))
        using (var adapter = new FuseDiscUtils(fs, FuseDiscUtilsOptions.LeaveFSOpen))
        {
            // Force fresh lookups through each name. Compare NTFS file IDs on reopen.
            var options = $"fsname={marker},attr_timeout=0,entry_timeout=0";
            adapter.Mount(["DiscUtils", "-f", "-o", readOnly ? $"ro,{options}" : options, mount]);
        }

        if (readOnly)
        {
            return bytes.AsSpan().SequenceEqual(image.ToArray()) ? 0 : 1;
        }

        using var copy = new MemoryStream(bytes, writable: false);
        using var reopened = new NtfsFileSystem(copy);
        if (reopened.FileExists("DATA/DROP.TXT") ||
            reopened.GetFileId("DATA/BASE.TXT") != reopened.GetFileId("DATA/ALIAS.TXT") ||
            reopened.GetHardLinkCount("DATA/BASE.TXT") != 2)
        {
            throw new InvalidDataException("Unexpected NTFS hard links after unmount");
        }

        foreach (var path in new[] { "DATA/BASE.TXT", "DATA/ALIAS.TXT" })
        {
            if (!reopened.ReadAllBytes(path).AsSpan().SequenceEqual("BaseXY"u8) ||
                !reopened.ReadAllBytes($"{path}:extra").AsSpan().SequenceEqual("stX"u8) ||
                reopened.FileExists($"{path}:temp"))
            {
                throw new InvalidDataException($"Unexpected NTFS stream contents for {path} after unmount");
            }
        }

        return 0;
    }
}
