using FuseDotNet;
using FuseDotNet.Extensions;
using LTRData.Extensions.Native.Memory;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DiscUtils.MountFuse;

public partial class FuseDiscUtils
{
    private static string Parent(string path)
        => Path.GetDirectoryName(path) is { Length: > 0 } parent ? parent : "/";

    private bool UsesWindowsPaths => FileSystem is IWindowsFileSystem && !PosixFileSystem;

    // Windows IDs and link counts describe the file. The stream name still
    // participates in every data operation and must never be stripped there.
    private string FileIdentityPath(string path)
    {
        if (UsesWindowsPaths)
        {
            var separator = path.IndexOf(':');
            if (separator >= 0)
            {
                return path[..separator];
            }
        }

        return path;
    }

    private bool ConflictsWithAlias(string path, bool exists = true)
    {
        foreach (var other in handles)
        {
            if (other.Stream is null)
            {
                continue;
            }

            var first = FileIdentityPath(other.Path);
            var second = FileIdentityPath(path);
            if (string.Equals(first, second, CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Equality is a reason for caution even when IDs are reusable (empty FAT files).
            if (FileSystem is IDosFileSystem dos && (exists || second != path && FileSystem.FileExists(second)))
            {
                var id = dos.GetFileId(first);
                if (id != -1 && id == dos.GetFileId(second))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool Within(string path, string entry, StringComparison comparison)
        => path.StartsWith(entry, comparison) &&
            (path.Length == entry.Length || path[entry.Length] == '/' ||
                UsesWindowsPaths && path[entry.Length] is ':' or '\\');

    private bool HasOpenEntry(string path)
        => handles.Any(handle => Within(handle.Path, path, StringComparison.OrdinalIgnoreCase));

    /// <summary>Requests an ordinary rename using the filesystem's available semantics.</summary>
    public PosixResult Rename(ReadOnlyNativeMemory<byte> from, ReadOnlyNativeMemory<byte> to)
        => RenameCore(from, to, FuseRenameFlags.None);

    PosixResult IFuseOperations.Rename(ReadOnlyNativeMemory<byte> from, ReadOnlyNativeMemory<byte> to, FuseRenameFlags flags)
        => RenameCore(from, to, flags);

    private PosixResult RenameCore(ReadOnlyNativeMemory<byte> from, ReadOnlyNativeMemory<byte> to, FuseRenameFlags flags)
        => Run(() =>
        {
            if (flags is not (FuseRenameFlags.None or FuseRenameFlags.NoReplace or FuseRenameFlags.Exchange))
            {
                return PosixResult.EINVAL;
            }

            if (!FileSystem.CanWrite)
            {
                return PosixResult.EROFS;
            }

            var source = Decode(from);
            var target = Decode(to);
            if (FileSystem is not IRenameFileSystem provider)
            {
                return flags == FuseRenameFlags.None ? LegacyMove(source, target) : PosixResult.EINVAL;
            }

            var options = flags switch
            {
                FuseRenameFlags.Exchange => RenameOptions.Exchange,
                FuseRenameFlags.NoReplace => RenameOptions.NoReplace,
                _ => RenameOptions.None
            };

            // Prepare both sides against the old namespace. Never derive the second
            // half of an exchange from a name that the first half already rewrote.
            var updates = new List<(Handle Handle, string Path)>();
            foreach (var handle in handles)
            {
                if (Within(handle.Path, source, StringComparison.Ordinal))
                {
                    updates.Add((handle, target + handle.Path[source.Length..]));
                }
                else if (Within(handle.Path, target, StringComparison.Ordinal))
                {
                    if (options == RenameOptions.Exchange)
                    {
                        updates.Add((handle, source + handle.Path[target.Length..]));
                    }
                    else if (options == RenameOptions.None)
                    {
                        return PosixResult.EBUSY;
                    }
                }
                else if (!CaseSensitive && (Within(handle.Path, source, StringComparison.OrdinalIgnoreCase) ||
                    Within(handle.Path, target, StringComparison.OrdinalIgnoreCase)))
                {
                    return PosixResult.EBUSY;
                }
            }

            // An exception or unknown result leaves publication uncertain. Only
            // a defined outcome permits further namespace operations.
            uncertain = true;
            var result = provider.Rename(source, target, options);
            if (result == RenameResult.Success)
            {
                foreach (var update in updates)
                {
                    update.Handle.Path = update.Path;
                }
            }

            uncertain = false;
            return result switch
            {
                RenameResult.Success or RenameResult.NoChange => PosixResult.Success,
                RenameResult.NotFound => PosixResult.ENOENT,
                RenameResult.DestinationExists => PosixResult.EEXIST,
                RenameResult.NotDirectory => PosixResult.ENOTDIR,
                RenameResult.IsDirectory => PosixResult.EISDIR,
                RenameResult.DirectoryNotEmpty => IsLinux ? LinuxResult.ENOTEMPTY : FreeBSDResult.ENOTEMPTY,
                RenameResult.InvalidArgument => PosixResult.EINVAL,
                RenameResult.Unsupported => options == RenameOptions.None ? PosixResult.ENOTSUP : PosixResult.EINVAL,
                RenameResult.Busy => PosixResult.EBUSY,
                RenameResult.ReadOnly => PosixResult.EROFS,
                RenameResult.AccessDenied => PosixResult.EACCES,
                RenameResult.CrossDevice => PosixResult.EXDEV,
                RenameResult.NameTooLong => PosixResult.ENAMETOOLONG,
                RenameResult.NoSpace => PosixResult.ENOSPC,
                _ => UnknownResult(result)
            };
        });

    private PosixResult UnknownResult(RenameResult result)
    {
        uncertain = true;
        return Failure(new IOException($"Unknown rename outcome {(int)result}"));
    }

    private PosixResult LegacyMove(string source, string target)
    {
        var file = FileSystem.FileExists(source);
        if (!file && !IsDirectory(source))
        {
            return PosixResult.ENOENT;
        }

        if (FileIdentityPath(source) != source || FileIdentityPath(target) != target)
        {
            // A generic MoveFile cannot promise to rename only the named attribute.
            return PosixResult.ENOTSUP;
        }

        if (source == target)
        {
            return PosixResult.Success;
        }

        if (Exists(target))
        {
            return PosixResult.EEXIST;
        }

        if (!IsDirectory(Parent(target)))
        {
            return PosixResult.ENOENT;
        }

        if (HasOpenEntry(source) || HasOpenEntry(target) ||
            (file ? ConflictsWithAlias(source) : handles.Count != 0))
        {
            return PosixResult.EBUSY;
        }

        if (file)
        {
            FileSystem.MoveFile(source, target);
        }
        else
        {
            FileSystem.MoveDirectory(source, target);
        }

        return PosixResult.Success;
    }

    /// <inheritdoc/>
    public PosixResult MkDir(ReadOnlyNativeMemory<byte> fileNamePtr, PosixFileMode mode)
        => Run(() =>
        {
            if (!FileSystem.CanWrite)
            {
                return PosixResult.EROFS;
            }

            var path = Decode(fileNamePtr);
            if (Exists(path))
            {
                return PosixResult.EEXIST;
            }

            if (!IsDirectory(Parent(path)))
            {
                return PosixResult.ENOENT;
            }

            FileSystem.CreateDirectory(path);
            return PosixResult.Success;
        });

    /// <inheritdoc/>
    public PosixResult RmDir(ReadOnlyNativeMemory<byte> fileNamePtr)
        => Remove(fileNamePtr, directory: true);

    /// <inheritdoc/>
    public PosixResult Unlink(ReadOnlyNativeMemory<byte> fileNamePtr)
        => Remove(fileNamePtr, directory: false);

    private PosixResult Remove(ReadOnlyNativeMemory<byte> name, bool directory)
        => Run(() =>
        {
            if (!FileSystem.CanWrite)
            {
                return PosixResult.EROFS;
            }

            var path = Decode(name);
            if (!Exists(path))
            {
                return PosixResult.ENOENT;
            }

            if (directory != IsDirectory(path))
            {
                return directory ? PosixResult.ENOTDIR : PosixResult.EISDIR;
            }

            if (HasOpenEntry(path) || (!directory && ConflictsWithAlias(path)))
            {
                return PosixResult.EBUSY;
            }

            if (directory)
            {
                FileSystem.DeleteDirectory(path);
            }
            else
            {
                FileSystem.DeleteFile(path);
            }

            return PosixResult.Success;
        });

    /// <inheritdoc/>
    public PosixResult Link(ReadOnlyNativeMemory<byte> from, ReadOnlyNativeMemory<byte> to)
        => Run(() => FileSystem.CanWrite ? PosixResult.ENOSYS : PosixResult.EROFS);

    /// <inheritdoc/>
    public PosixResult SymLink(ReadOnlyNativeMemory<byte> from, ReadOnlyNativeMemory<byte> to)
        => Link(from, to);

    /// <inheritdoc/>
    public PosixResult ReadLink(ReadOnlyNativeMemory<byte> fileNamePtr, NativeMemory<byte> target)
        => PosixResult.ENOSYS;

    /// <inheritdoc/>
    public PosixResult IoCtl(ReadOnlyNativeMemory<byte> readOnlySpan, int cmd, nint arg, ref FuseFileInfo fileInfo, FuseIoctlFlags flags, nint data)
        => PosixResult.ENOSYS;
}
