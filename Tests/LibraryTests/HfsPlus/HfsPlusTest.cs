//
// Copyright (c) 2019, Quamotion bvba
//
// Permission is hereby granted, free of charge, to any person obtaining a
// copy of this software and associated documentation files (the "Software"),
// to deal in the Software without restriction, including without limitation
// the rights to use, copy, modify, merge, publish, distribute, sublicense,
// and/or sell copies of the Software, and to permit persons to whom the
// Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.
//

using DiscUtils;
using DiscUtils.Dmg;
using DiscUtils.HfsPlus;
using DiscUtils.Setup;
using DiscUtils.Streams;
using System;
using System.IO;

#pragma warning disable IDE0079 // Remove unnecessary suppression
#pragma warning disable xUnit1042 // The member referenced by the MemberData attribute returns untyped data rows

namespace LibraryTests.HfsPlus;

public class HfsPlusTest
{
    static HfsPlusTest()
    {
        SetupHelper.RegisterAssembly(typeof(HfsPlusFileSystem).Assembly);
    }

    private const string SystemVersionPath = @"System\Library\CoreServices\SystemVersion.plist";

    [AppleDeveloperDiskImageFact]
    public void ReadFilesystemTest()
    {
        var path = AppleDeveloperDiskImageFactAttribute.DeveloperImage!;

        using Stream developerDiskImageStream = System.IO.File.OpenRead(path);
        using var disk = new Disk(developerDiskImageStream, Ownership.None);
        // Find the first (and supposedly, only, HFS partition)
        var volumes = VolumeManager.GetPhysicalVolumes(disk);
        foreach (var volume in volumes)
        {
            var fileSystems = FileSystemManager.DetectFileSystems(volume);

            var fileSystem = Assert.Single(fileSystems);
            Assert.Equal("HFS+", fileSystem.Name);

            using var hfs = (HfsPlusFileSystem)fileSystem.Open(volume);
            Assert.True(hfs.FileExists(SystemVersionPath));

            // Spaces are valid catalog key characters, including an entire path component.
            Assert.False(hfs.FileExists(@"System\Library\CoreServices\ "));

            using var systemVersionStream = hfs.OpenFile(SystemVersionPath, FileMode.Open, FileAccess.Read);
            using var copyStream = new MemoryStream();
            Assert.NotEqual(0, systemVersionStream.Length);
            systemVersionStream.CopyTo(copyStream);
            Assert.Equal(systemVersionStream.Length, copyStream.Length);

            copyStream.Seek(0, SeekOrigin.Begin);
            Plist.Parse(copyStream);

            foreach (var name in hfs.GetFileSystemEntries(""))
            {
                var entry = hfs.GetFileSystemInfo(name);

                Assert.NotNull(entry);

                if (entry.IsDirectory)
                {
                    Assert.Throws<IOException>(() => hfs.GetFileLength(entry.FullName));
                }
                else
                {
                    _ = hfs.GetFileLength(entry.FullName);
                }
            }
        }
    }
}
