using DiscUtils.Vfs;
using LTRData.Cabinet;
using LTRData.Extensions.Buffers;
using System.Collections.Generic;

namespace DiscUtils.VirtualFileSystem;

[VfsFileSystemFactory]
internal class CabFileSystemFactory : VfsFileSystemFactory
{
    public override IEnumerable<FileSystemInfo> Detect(System.IO.Stream stream, VolumeInfo? volume)
    {
        if (CabFileSystem.Detect(stream))
        {
            return SingleValueEnumerable.Get(new VfsFileSystemInfo("CAB", "CAB", Open));
        }

        return [];
    }

    private CabFileSystem Open(System.IO.Stream stream, VolumeInfo? volumeInfo, FileSystemParameters? parameters)
    {
        return new CabFileSystem(stream, "CAB", ownsStream: true);
    }
}
