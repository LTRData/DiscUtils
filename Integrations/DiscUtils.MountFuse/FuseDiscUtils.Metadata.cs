using FuseDotNet;
using FuseDotNet.Extensions;
using LTRData.Extensions.Native.Memory;
using System;
using System.Collections.Generic;
using System.IO;

namespace DiscUtils.MountFuse;

public partial class FuseDiscUtils
{
    private static readonly long EpochTicks = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

    private static TimeSpec ToTimeSpec(DateTime utc)
    {
        var seconds = Math.DivRem(utc.Ticks - EpochTicks, TimeSpan.TicksPerSecond, out var ticks);
        if (ticks < 0)
        {
            seconds--;
            ticks += TimeSpan.TicksPerSecond;
        }

        return new(seconds, (nint)(ticks * 100));
    }

    private static DateTime? ToUtc(TimeSpec value, DateTime now)
    {
        if (value.IsOmit)
        {
            return null;
        }

        if (value.IsPseudoNow)
        {
            return now;
        }

        if (value.tv_nsec is < 0 or >= 1000000000)
        {
            throw new ArgumentOutOfRangeException(nameof(value));
        }

        var ticks = checked(EpochTicks + value.tv_sec * TimeSpan.TicksPerSecond + value.tv_nsec / 100);
        if (ticks < 0 || ticks > DateTime.MaxValue.Ticks)
        {
            throw new OverflowException();
        }

        return new(ticks, DateTimeKind.Utc);
    }

    PosixResult IFuseOperations.UTime(ReadOnlyNativeMemory<byte> fileNamePtr, TimeSpec atime, TimeSpec mtime)
        => Run(() => SetTimes(Decode(fileNamePtr), atime, mtime));

    /// <inheritdoc/>
    public PosixResult UTime(ReadOnlyNativeMemory<byte> fileNamePtr, TimeSpec atime, TimeSpec mtime, ref FuseFileInfo fileInfo)
        => WithHandle(ref fileInfo, handle => SetTimes(handle.Path, atime, mtime));

    private PosixResult SetTimes(string path, TimeSpec atime, TimeSpec mtime)
    {
        if (!Exists(path))
        {
            return PosixResult.ENOENT;
        }

        if (!FileSystem.CanWrite && (!atime.IsOmit || !mtime.IsOmit))
        {
            return PosixResult.EROFS;
        }

        var now = DateTime.UtcNow;
        var access = ToUtc(atime, now);
        var write = ToUtc(mtime, now);
        if (access.HasValue)
        {
            FileSystem.SetLastAccessTimeUtc(path, access.Value);
        }

        if (write.HasValue)
        {
            FileSystem.SetLastWriteTimeUtc(path, write.Value);
        }

        return PosixResult.Success;
    }

    /// <inheritdoc/>
    public PosixResult Truncate(ReadOnlyNativeMemory<byte> fileNamePtr, long size)
        => Run(() =>
        {
            if (!FileSystem.CanWrite || size < 0)
            {
                return FileSystem.CanWrite ? PosixResult.EINVAL : PosixResult.EROFS;
            }

            var path = Decode(fileNamePtr);
            if (!FileSystem.FileExists(path))
            {
                return FileSystem.DirectoryExists(path) ? PosixResult.EISDIR : PosixResult.ENOENT;
            }

            if (FindData(path) is { Stream: { } open } handle)
            {
                return handle.Granted.HasFlag(FileAccess.Write) && open.CanWrite ? Resize(open, size) : PosixResult.EBUSY;
            }

            if (ConflictsWithAlias(path))
            {
                return PosixResult.EBUSY;
            }

            using var stream = FileSystem.OpenFile(path, FileMode.Open, FileAccess.Write);
            return Resize(stream, size);
        });

    PosixResult IFuseOperations.Truncate(ReadOnlyNativeMemory<byte> fileNamePtr, long size, ref FuseFileInfo fileInfo)
        => WithHandle(ref fileInfo, handle =>
        {
            if (!FileSystem.CanWrite)
            {
                return PosixResult.EROFS;
            }

            if (size < 0)
            {
                return PosixResult.EINVAL;
            }

            return handle.Stream is { CanWrite: true } stream && handle.Access.HasFlag(FileAccess.Write)
                ? Resize(stream, size) : PosixResult.EBADF;
        });

    private static PosixResult Resize(Stream stream, long size)
    {
        var position = stream.Position;
        stream.SetLength(size);
        stream.Position = position;
        return PosixResult.Success;
    }

    private PosixResult UnsupportedChange(string path)
    {
        if (!FileSystem.CanWrite)
        {
            return PosixResult.EROFS;
        }

        return Exists(path) ? PosixResult.ENOTSUP : PosixResult.ENOENT;
    }

    /// <inheritdoc/>
    public PosixResult ChMod(NativeMemory<byte> fileNamePtr, PosixFileMode mode)
        => Run(() => UnsupportedChange(Decode(fileNamePtr)));

    PosixResult IFuseOperations.ChMod(NativeMemory<byte> fileNamePtr, PosixFileMode mode, ref FuseFileInfo fileInfo)
        => WithHandle(ref fileInfo, handle => UnsupportedChange(handle.Path));

    /// <inheritdoc/>
    public PosixResult ChOwn(NativeMemory<byte> fileNamePtr, int uid, int gid)
        => Run(() => UnsupportedChange(Decode(fileNamePtr)));

    PosixResult IFuseOperations.ChOwn(NativeMemory<byte> fileNamePtr, int uid, int gid, ref FuseFileInfo fileInfo)
        => WithHandle(ref fileInfo, handle => UnsupportedChange(handle.Path));

    /// <inheritdoc/>
    public PosixResult FAllocate(NativeMemory<byte> fileNamePtr, FuseAllocateMode mode, long offset, long length, ref FuseFileInfo fileInfo)
        => WithHandle(ref fileInfo, handle =>
        {
            if (!FileSystem.CanWrite)
            {
                return PosixResult.EROFS;
            }

            if (!handle.Access.HasFlag(FileAccess.Write))
            {
                return PosixResult.EBADF;
            }

            return offset < 0 || length <= 0 || offset > long.MaxValue - length ? PosixResult.EINVAL : PosixResult.ENOTSUP;
        });

    PosixResult IFuseOperations.GetAttr(ReadOnlyNativeMemory<byte> fileNamePtr, out FuseFileStat stat)
    {
        FuseFileStat value = default;
        var result = Run(() => Attributes(Decode(fileNamePtr), out value));
        stat = result == PosixResult.Success ? value : default;
        return result;
    }

    /// <inheritdoc/>
    public PosixResult GetAttr(ReadOnlyNativeMemory<byte> fileNamePtr, out FuseFileStat stat, ref FuseFileInfo fileInfo)
    {
        FuseFileStat value = default;
        var result = WithHandle(ref fileInfo, handle => Attributes(handle.Path, out value));
        stat = result == PosixResult.Success ? value : default;
        return result;
    }

    /// <summary>Reads attributes by current filesystem path.</summary>
    public PosixResult GetAttr(string path, out FuseFileStat stat)
    {
        FuseFileStat value = default;
        var result = Run(() => Attributes(path, out value));
        stat = result == PosixResult.Success ? value : default;
        return result;
    }

    private PosixResult Attributes(string path, out FuseFileStat stat)
    {
        var info = FileSystem.GetFileSystemInfo(path);
        if (!info.Exists)
        {
            stat = default;
            return PosixResult.ENOENT;
        }

        var directory = info.Attributes.HasFlag(FileAttributes.Directory);
        var stream = FindData(path)?.Stream;
        stat = new()
        {
            st_size = directory ? 0 : stream?.Length ?? FileSystem.GetFileLength(path),
            st_nlink = 1,
            st_mode = info.Attributes.ToPosixFileMode(),
            st_birthtim = ToTimeSpec(info.CreationTimeUtc),
            st_atim = ToTimeSpec(info.LastAccessTimeUtc),
            st_mtim = ToTimeSpec(info.LastWriteTimeUtc),
            st_blksize = 512
        };

        if (PosixFileSystem && FileSystem is IUnixFileSystem unix)
        {
            var data = unix.GetUnixFileInfo(path);
            stat.st_ino = data.Inode;
            stat.st_nlink = data.LinkCount;
            stat.st_rdev = data.DeviceId;
            stat.st_gid = (uint)data.GroupId;
            stat.st_uid = (uint)data.UserId;
            stat.st_mode = GetPosixFileMode(data.Permissions, data.FileType);
        }
        else if (FileSystem is IWindowsFileSystem windows)
        {
            var identity = FileIdentityPath(path);
            var id = windows.GetFileId(identity);
            stat.st_ino = id & 0xffffffffffff;
            stat.st_nlink = windows.GetHardLinkCount(identity);
            stat.st_gen = id >> 48;
        }

        if (BlockExecute && !directory)
        {
            stat.st_mode &= ~(PosixFileMode.OwnerExecute | PosixFileMode.GroupExecute | PosixFileMode.OthersExecute);
        }

        if (stat.st_size > 0 && FileSystem is IClusterBasedFileSystem clusters)
        {
            var bytes = checked(clusters.GetAllocatedClustersCount(path) * clusters.ClusterSize);
            stat.st_blocks = checked(bytes + 511) / 512;
        }

        return PosixResult.Success;
    }

    /// <summary>Combines Unix permission and file type bits.</summary>
    public static PosixFileMode GetPosixFileMode(UnixFilePermissions permissions, UnixFileType fileType)
        => (PosixFileMode)((int)permissions | ((int)fileType << 12));

    /// <inheritdoc/>
    public PosixResult ReadDir(ReadOnlyNativeMemory<byte> fileNamePtr, out IEnumerable<FuseDirEntry> entries, ref FuseFileInfo fileInfo, long offset, FuseReadDirFlags flags)
    {
        var snapshot = new List<FuseDirEntry>();
        var result = WithHandle(ref fileInfo, handle =>
        {
            if (handle.Stream is not null)
            {
                return PosixResult.EBADF;
            }

            var path = handle.Path;
            var fill = flags.HasFlag(FuseReadDirFlags.ReaddirPlus) ? FuseFillDirFlags.FillDirPlus : 0;
            Add(".", path);
            Add("..", Parent(path));
            foreach (var child in FileSystem.GetFileSystemEntries(path))
            {
                var name = VirtualFileSystem.VirtualFileSystem.GetPathFileName(child);
                if (name is "." or ".." || !Add(name, child))
                {
                    continue;
                }

                if (FileSystem is IFileSystemWithAltStreams windows)
                {
                    foreach (var stream in windows.GetAlternateDataStreams(child))
                    {
                        Add($"{name}:{stream}", $"{child}:{stream}");
                    }
                }
            }

            return PosixResult.Success;

            bool Add(string name, string fullPath)
            {
                if (Attributes(fullPath, out var stat) != PosixResult.Success)
                {
                    return false;
                }

                snapshot.Add(new(name, 0, fill, stat));
                return true;
            }
        });
        entries = result == PosixResult.Success ? snapshot : [];
        return result;
    }

    /// <inheritdoc/>
    public PosixResult StatFs(ReadOnlyNativeMemory<byte> fileNamePtr, out FuseVfsStat statvfs)
    {
        var value = new FuseVfsStat { f_namemax = 260 };
        var result = Run(() =>
        {
            if (FileSystem is IClusterBasedFileSystem clusters)
            {
                value.f_bsize = (uint)clusters.ClusterSize;
                value.f_blocks = (ulong)clusters.TotalClusters;
                value.f_frsize = (uint)clusters.ClusterSize;
            }

            return PosixResult.Success;
        });
        statvfs = result == PosixResult.Success ? value : default;
        return result;
    }
}
