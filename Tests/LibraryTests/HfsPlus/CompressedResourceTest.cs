using System;
using System.IO;
using System.Security.Cryptography;
using DiscUtils;
using DiscUtils.Dmg;
using DiscUtils.HfsPlus;
using DiscUtils.Setup;
using DiscUtils.Streams;

namespace LibraryTests.HfsPlus;

public class CompressedResourceTest
{
    [CompressedResourceFact]
    public void ReadThreeMembersThroughFileSystem()
    {
        SetupHelper.RegisterAssembly(typeof(HfsPlusFileSystem).Assembly);
        using var image = System.IO.File.OpenRead(AppleDeveloperDiskImageFactAttribute.DeveloperImage!);
        using var disk = new Disk(image, Ownership.None);
        var volume = Assert.Single(VolumeManager.GetPhysicalVolumes(disk));
        var format = Assert.Single(FileSystemManager.DetectFileSystems(volume));
        using var fs = Assert.IsType<HfsPlusFileSystem>(format.Open(volume));
        using var file = fs.OpenFile(@"Applications\gputrace", FileMode.Open, FileAccess.Read);

        // Independent reference from 7-Zip 26.00 extracting DeveloperDiskImage/Applications/gputrace.
        // The last member ends before its advertised 64 KiB boundary.
        using var sha = SHA256.Create();
        var digest = sha.ComputeHash(file);
        Assert.Equal(171712, file.Position);
        Assert.Equal(-1, file.ReadByte());
        Assert.Equal("682A90C1043090B68185971315E4535079B2D02707F8C9A82F0039EC90DC14D4", Hex(digest));
    }

    private static string Hex(byte[] digest) => BitConverter.ToString(digest).Replace("-", "");

    // Xcode installations can supply different versions of DeveloperDiskImage.dmg.
    private sealed class CompressedResourceFactAttribute : AppleDeveloperDiskImageFactAttribute
    {
        public override string? Skip
        {
            get
            {
                if (DeveloperImage is not { } path)
                {
                    return base.Skip;
                }

                using var image = System.IO.File.OpenRead(path);
                using var sha = SHA256.Create();
                return Hex(sha.ComputeHash(image)) == "C74E90CE0F425AC5079D6E367F6E796E1C5718F48F34B100E9C47339BAE3711A"
                    ? null
                    : "Requires the DeveloperDiskImage.dmg version with the reference gputrace resource";
            }
            set => throw new NotSupportedException();
        }
    }
}
