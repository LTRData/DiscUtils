using DiscUtils.Streams.Compatibility;
using FuseDotNet;
using FuseDotNet.Extensions;
using FuseDotNet.Logging;
using LTRData.Extensions.Native.Memory;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DiscUtils.MountFuse;

/// <summary>Exposes an exclusively managed filesystem through FuseDotNet.</summary>
#if NET5_0_OR_GREATER
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("freebsd")]
#endif
public partial class FuseDiscUtils : IFuseOperations
{
    // One gate covers namespace changes, positioning plus transfer, and handle retirement.
    private readonly object gate = new();
    private readonly HashSet<Handle> handles = [];
    private readonly ILogger logger;
    private bool uncertain;
    private bool directWriteOnly;

    private sealed class Handle(object owner, string path, Stream? stream, FileAccess access, bool append, FileAccess granted)
    {
        public object Owner { get; } = owner;
        public string Path { get; set; } = path;
        public Stream? Stream { get; } = stream;
        public FileAccess Access { get; } = access;
        public bool Append { get; } = append;
        public FileAccess Granted { get; } = granted;
    }

    /// <summary>The mounted filesystem. Serialize all access through this adapter.</summary>
    public IFileSystem FileSystem { get; }

    /// <summary>Whether the filesystem distinguishes name case.</summary>
    public bool CaseSensitive { get; }

    /// <summary>Whether Unix metadata is available.</summary>
    public bool PosixFileSystem { get; }

    /// <summary>Whether file execution is disabled in access checks and reported modes.</summary>
    public bool BlockExecute { get; }

    /// <summary>Leave the supplied filesystem open when disposing this adapter.</summary>
    public bool LeaveFSOpen { get; set; }

    /// <summary>Whether this adapter has retired its handles.</summary>
    public bool IsDisposed { get; private set; }

    /// <summary>Creates an adapter and takes ownership of the logger and, unless requested otherwise, the filesystem.</summary>
    public FuseDiscUtils(IFileSystem fileSystem, FuseDiscUtilsOptions options, ILogger? logger = null)
    {
        FileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        if (options.HasFlag(FuseDiscUtilsOptions.AccessCheck))
        {
            throw new NotImplementedException("Access check not implemented");
        }

        CaseSensitive = fileSystem is VirtualFileSystem.VirtualFileSystem vfs
            ? vfs.Options.CaseSensitive
            : fileSystem is IUnixFileSystem;
        PosixFileSystem = fileSystem is IUnixFileSystem &&
            (fileSystem is not Iso9660.CDReader cdReader || cdReader.ActiveVariant == Iso9660.Iso9660Variant.RockRidge);
        BlockExecute = options.HasFlag(FuseDiscUtilsOptions.BlockExecute);
        LeaveFSOpen = options.HasFlag(FuseDiscUtilsOptions.LeaveFSOpen);
        this.logger = logger ?? new NullLogger();
    }

    private static bool IsLinux => RuntimeInformation.IsOSPlatform(OSPlatform.Linux);

    private static PosixResult Overflow => IsLinux ? LinuxResult.EOVERFLOW : FreeBSDResult.EOVERFLOW;

    private PosixResult Failure(Exception error)
    {
        try
        {
            logger.Error(error.ToString());
        }
        catch
        {
            // Diagnostics must not obscure the original error.
        }

        return error switch
        {
            OverflowException => Overflow,
            NotImplementedException => PosixResult.ENOTSUP,
            DirectoryNotFoundException => PosixResult.ENOENT,
            _ => error.ToPosixResult()
        };
    }

    private PosixResult Run(Func<PosixResult> operation, [CallerMemberName] string? name = null)
    {
        lock (gate)
        {
            if (IsDisposed || uncertain)
            {
                return IsDisposed ? PosixResult.EBADF : PosixResult.EIO;
            }

            try
            {
                var result = operation();
                try
                {
                    if (logger.DebugEnabled)
                    {
                        logger.Debug($"{name} -> {(int)result}");
                    }
                }
                catch
                {
                    // A completed mutation must never be reported as failed by tracing.
                }

                return result;
            }
            catch (Exception error)
            {
                return Failure(error);
            }
        }
    }

    private PosixResult WithHandle(ref FuseFileInfo info, Func<Handle, PosixResult> operation,
        [CallerMemberName] string? name = null)
    {
        lock (gate)
        {
            return info.Context is Handle handle && handles.Contains(handle)
                ? Run(() => operation(handle), name)
                : PosixResult.EBADF;
        }
    }

    // DiscUtils providers differ on whether DirectoryExists accepts "/" for the root.
    private bool Exists(string path)
        => path == "/" || FileSystem.Exists(path);

    private bool IsDirectory(string path)
        => path == "/" || FileSystem.DirectoryExists(path);

    private static string Decode(ReadOnlyNativeMemory<byte> path)
        => path.Length == 0 ? throw new FileNotFoundException() : FuseHelper.GetString(path);

    /// <summary>Disable writeback because append and access checks run in the adapter.</summary>
    public void Init(ref FuseConnInfo fuse_conn_info)
        => fuse_conn_info.want &= ~FuseCapabilities.WritebackCache;

    void IFuseOperations.Init(ref FuseConnInfo fuse_conn_info, ref FuseConfig config)
    {
        lock (gate)
        {
            Init(ref fuse_conn_info);
            // Standalone callbacks have no negotiated protocol and need no native layout.
            directWriteOnly = fuse_conn_info.proto_major != 0 &&
                RuntimeInformation.IsOSPlatform(OSPlatform.Create("FREEBSD"));
        }
    }

    /// <inheritdoc/>
    public PosixResult Access(ReadOnlyNativeMemory<byte> fileNamePtr, PosixAccessMode mask)
        => Run(() =>
        {
            var path = Decode(fileNamePtr);
            if (!Exists(path))
            {
                return PosixResult.ENOENT;
            }

            if (BlockExecute && mask.HasFlag(PosixAccessMode.Execute) && !IsDirectory(path))
            {
                return PosixResult.EPERM;
            }

            return mask.HasFlag(PosixAccessMode.Write) && !FileSystem.CanWrite ? PosixResult.EROFS : PosixResult.Success;
        });

    /// <inheritdoc/>
    public PosixResult Create(ReadOnlyNativeMemory<byte> fileNamePtr, int mode, ref FuseFileInfo fileInfo)
        => OpenHandle(fileNamePtr, ref fileInfo, create: true);

    /// <inheritdoc/>
    public PosixResult Open(ReadOnlyNativeMemory<byte> fileNamePtr, ref FuseFileInfo fileInfo)
        => OpenHandle(fileNamePtr, ref fileInfo);

    /// <inheritdoc/>
    public PosixResult OpenDir(ReadOnlyNativeMemory<byte> fileNamePtr, ref FuseFileInfo fileInfo)
        => OpenHandle(fileNamePtr, ref fileInfo, directory: true);

    private PosixResult OpenHandle(ReadOnlyNativeMemory<byte> name, ref FuseFileInfo info, bool create = false, bool directory = false)
    {
        lock (gate)
        {
            if (info.Context is not null || IsDisposed)
            {
                return PosixResult.EBADF;
            }

            if (uncertain)
            {
                return PosixResult.EIO;
            }

            Handle? handle = null;
            try
            {
                var path = Decode(name);
                if (directory)
                {
                    if (!IsDirectory(path))
                    {
                        return FileSystem.FileExists(path) ? PosixResult.ENOTDIR : PosixResult.ENOENT;
                    }

                    handle = new(handles, path, null, FileAccess.Read, false, FileAccess.Read);
                }
                else
                {
                    // FreeBSD may omit O_APPEND and read partial blocks on write-only opens.
                    // Resolve the native layout before OpenData can create or truncate a file.
                    var prepared = info;
                    if (directWriteOnly && (info.flags & PosixOpenFlags.AccessModes) == PosixOpenFlags.Write)
                    {
                        prepared.options |= FuseFileInfoOptions.direct_io;
                    }

                    var result = OpenData(path, create ? info.flags | PosixOpenFlags.Create : info.flags, out handle);
                    if (result != PosixResult.Success || handle is null)
                    {
                        return result;
                    }

                    info = prepared;
                }

                handles.Add(handle);
                info.Context = handle;
                return PosixResult.Success;
            }
            catch (Exception error)
            {
                if (handle is not null)
                {
                    Retire(handle);
                }

                return Failure(error);
            }
        }
    }

    private PosixResult OpenData(string path, PosixOpenFlags flags, out Handle? handle)
    {
        handle = null;
        var bits = flags & PosixOpenFlags.AccessModes;
        if (bits != PosixOpenFlags.Read && bits != PosixOpenFlags.Write && bits != PosixOpenFlags.ReadWrite)
        {
            return PosixResult.EINVAL;
        }

        var access = flags.ToFileAccess();
        var mode = flags.ToFileMode();
        var truncate = flags.HasFlag(PosixOpenFlags.Truncate);
        if (!FileSystem.CanWrite && (access != FileAccess.Read || mode != FileMode.Open))
        {
            return PosixResult.EROFS;
        }

        if (truncate && access == FileAccess.Read)
        {
            return PosixResult.EINVAL;
        }

        // O_PATH is outside glibc's O_ACCMODE. FreeBSD-specific flags throw on Linux.
        var unsupported = PosixOpenFlags.Direct | PosixOpenFlags.SynchronousWrites | PosixOpenFlags.DataSync;
        unsupported |= IsLinux ? (PosixOpenFlags)0x00200000 :
            PosixOpenFlags.SharedLock | PosixOpenFlags.ExclusiveLock | PosixOpenFlags.Execute;
        if ((flags & unsupported) != 0)
        {
            return PosixResult.ENOTSUP;
        }

        if (IsDirectory(path))
        {
            return PosixResult.EISDIR;
        }

        if (flags.HasFlag(PosixOpenFlags.Directory))
        {
            return PosixResult.ENOTDIR;
        }

        var exists = FileSystem.FileExists(path);
        if (exists && mode == FileMode.CreateNew)
        {
            return PosixResult.EEXIST;
        }

        if (!exists && (!flags.HasFlag(PosixOpenFlags.Create) || !IsDirectory(Parent(path))))
        {
            return PosixResult.ENOENT;
        }

        var previous = FindData(path);
        Stream stream;
        if (previous?.Stream is { } shared)
        {
            // A provider can return a more permissive stream than the requested access.
            // Reuse only the rights originally granted, even after the first handle closes.
            stream = shared;
            if (!previous.Granted.HasFlag(access))
            {
                return PosixResult.EBUSY;
            }
        }
        else
        {
            if (ConflictsWithAlias(path, exists))
            {
                return PosixResult.EBUSY;
            }

            stream = FileSystem.OpenFile(path, mode, access);
        }

        handle = new(handles, path, stream, access, flags.HasFlag(PosixOpenFlags.Append), previous?.Granted ?? access);
        if (!stream.CanSeek || (access.HasFlag(FileAccess.Read) && !stream.CanRead) ||
            (access.HasFlag(FileAccess.Write) && !stream.CanWrite))
        {
            Retire(handle);
            handle = null;
            return PosixResult.ENOTSUP;
        }

        // A virtual filesystem delegate may ignore the requested truncation mode.
        if (truncate && (previous is not null || stream.Length != 0))
        {
            stream.SetLength(0);
        }

        return PosixResult.Success;
    }

    private Handle? FindData(string path)
        => handles.FirstOrDefault(handle => handle.Stream is not null && handle.Path == path);

    /// <inheritdoc/>
    public PosixResult Read(ReadOnlyNativeMemory<byte> fileNamePtr, NativeMemory<byte> buffer, long position, out int readLength, ref FuseFileInfo fileInfo)
    {
        var count = 0;
        var result = WithHandle(ref fileInfo, handle =>
        {
            if (handle.Stream is not { CanRead: true } stream || !handle.Access.HasFlag(FileAccess.Read))
            {
                return PosixResult.EBADF;
            }

            if (position < 0 || position > long.MaxValue - buffer.Length)
            {
                return PosixResult.EINVAL;
            }

            stream.Position = position;
            while (count < buffer.Length)
            {
                var read = stream.Read(buffer.Span[count..]);
                if (read == 0)
                {
                    break;
                }

                count += read;
            }

            return PosixResult.Success;
        });
        readLength = result == PosixResult.Success ? count : 0;
        return result;
    }

    /// <inheritdoc/>
    public PosixResult Write(ReadOnlyNativeMemory<byte> fileNamePtr, ReadOnlyNativeMemory<byte> buffer, long position, out int writtenLength, ref FuseFileInfo fileInfo)
    {
        var result = WithHandle(ref fileInfo, handle =>
        {
            if (!FileSystem.CanWrite)
            {
                return PosixResult.EROFS;
            }

            if (handle.Stream is not { CanWrite: true } stream || !handle.Access.HasFlag(FileAccess.Write))
            {
                return PosixResult.EBADF;
            }

            var start = handle.Append ? stream.Length : position;
            if (position < 0 || start > long.MaxValue - buffer.Length)
            {
                return PosixResult.EINVAL;
            }

            if (buffer.Length > 0)
            {
                stream.Position = start;
                stream.Write(buffer.Span);
            }

            return PosixResult.Success;
        });
        writtenLength = result == PosixResult.Success ? buffer.Length : 0;
        return result;
    }

    /// <inheritdoc/>
    public PosixResult Flush(ReadOnlyNativeMemory<byte> fileNamePtr, ref FuseFileInfo fileInfo)
        => WithHandle(ref fileInfo, handle =>
        {
            if (handle.Stream is null)
            {
                return PosixResult.EBADF;
            }

            if (!handle.Stream.CanWrite)
            {
                // A provider fault can revoke write access. The original grant survives
                // even when only read-only views of the shared stream remain.
                return handle.Granted.HasFlag(FileAccess.Write) ? PosixResult.EIO : PosixResult.Success;
            }

            handle.Stream.Flush();

            return PosixResult.Success;
        });

    /// <inheritdoc/>
    public PosixResult FSync(ReadOnlyNativeMemory<byte> fileNamePtr, bool datasync, ref FuseFileInfo fileInfo)
        => Flush(fileNamePtr, ref fileInfo);

    /// <inheritdoc/>
    public PosixResult FSyncDir(ReadOnlyNativeMemory<byte> fileNamePtr, bool datasync, ref FuseFileInfo fileInfo)
        => WithHandle(ref fileInfo, handle => handle.Stream is null ? PosixResult.ENOTSUP : PosixResult.EBADF);

    /// <inheritdoc/>
    public PosixResult Release(ReadOnlyNativeMemory<byte> fileNamePtr, ref FuseFileInfo fileInfo)
        => Close(ref fileInfo, directory: false);

    /// <inheritdoc/>
    public PosixResult ReleaseDir(ReadOnlyNativeMemory<byte> fileNamePtr, ref FuseFileInfo fileInfo)
        => Close(ref fileInfo, directory: true);

    private PosixResult Close(ref FuseFileInfo info, bool directory)
    {
        lock (gate)
        {
            if (info.Context is not Handle handle || (handle.Stream is null) != directory || handle.Owner != handles)
            {
                return PosixResult.EBADF;
            }

            try
            {
                return handles.Contains(handle) ? Retire(handle) : PosixResult.EBADF;
            }
            finally
            {
                info.Context = null;
            }
        }
    }

    private PosixResult Retire(Handle handle)
    {
        handles.Remove(handle);
        try
        {
            if (handle.Stream is not null && !handles.Any(other => other.Stream == handle.Stream))
            {
                handle.Stream.Dispose();
            }

            return PosixResult.Success;
        }
        catch (Exception error)
        {
            return Failure(error);
        }
    }

    /// <summary>Retires outstanding streams before disposing the owned filesystem and logger.</summary>
    protected virtual void Dispose(bool disposing)
    {
        lock (gate)
        {
            if (IsDisposed)
            {
                return;
            }

            IsDisposed = true;
            if (!disposing)
            {
                return;
            }

            foreach (var handle in handles.ToArray())
            {
                Retire(handle);
            }

            try
            {
                if (!LeaveFSOpen && FileSystem is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
            finally
            {
                (logger as IDisposable)?.Dispose();
            }
        }
    }

    /// <summary>Retires this adapter without accessing managed resources.</summary>
    ~FuseDiscUtils()
    {
        Dispose(disposing: false);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }
}
