using DiscUtils;
using DiscUtils.Streams;
using DiscUtils.Vfs;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VirtualStore = DiscUtils.VirtualFileSystem.VirtualFileSystem;

namespace MountFuseTests;

/// <summary>Atomically publishes name maps over stable, independently addressable VFS entries.</summary>
internal sealed class RenameFileSystem : VfsFileSystemFacade, IRenameFileSystem
{
    private readonly object gate = new();
    private readonly VirtualStore store;
    private Dictionary<string, string> entries = new(StringComparer.Ordinal) { ["/"] = "/" };
    private int next;
    private bool disposed;

    public RenameFileSystem() : this(new(new DiscUtils.VirtualFileSystem.VirtualFileSystemOptions()))
    {
    }

    private RenameFileSystem(VirtualStore store) : base(store)
    {
        this.store = store;
    }

    public RenameResult? Refusal { get; set; }
    public bool FailBefore { get; set; }
    public bool FailAfter { get; set; }
    public int Calls { get; private set; }
    public int LegacyCalls { get; private set; }
    public RenameOptions LastOptions { get; private set; }

    public void Seed(string path, params byte[] bytes)
    {
        var key = $"/object{++next}";
        // Each open needs its own position, but resizes must survive close and reopen.
        var buffer = new SparseMemoryBuffer(4096);
        buffer.Write(0, bytes);
        // VFS refreshes its cached length on the wrapper's Disposing event.
        store.AddFile(key, (_, access) =>
            SparseStream.FromStream(new SparseMemoryStream(buffer, access), Ownership.Dispose)).Length = bytes.Length;
        entries.Add(path, key);
    }

    public void Alias(string source, string destination) => entries.Add(destination, entries[source]);

    public (string, string) Snapshot(string first, string second)
    {
        lock (gate)
        {
            return (entries[first], entries[second]);
        }
    }

    public override void CreateDirectory(string path)
    {
        var key = $"/directory{++next}";
        store.CreateDirectory(key);
        entries.Add(path, key);
    }

    public override bool Exists(string path) => entries.ContainsKey(path);

    public override bool DirectoryExists(string path) => entries.TryGetValue(path, out var key) && store.DirectoryExists(key);

    public override bool FileExists(string path) => entries.TryGetValue(path, out var key) && store.FileExists(key);

    public override long GetFileLength(string path) => store.GetFileLength(entries[path]);

    public override DiscFileSystemInfo GetFileSystemInfo(string path)
        => store.GetFileSystemInfo(entries.GetValueOrDefault(path, "/missing"));

    public override void SetLastWriteTimeUtc(string path, DateTime newTime) => store.SetLastWriteTimeUtc(entries[path], newTime);

    public override void SetLastAccessTimeUtc(string path, DateTime newTime) => store.SetLastAccessTimeUtc(entries[path], newTime);

    public override SparseStream OpenFile(string path, FileMode mode, FileAccess access)
        => store.OpenFile(entries[path], mode, access);

    public override void MoveFile(string sourceName, string destinationName, bool overwrite)
        => LegacyCalls++;

    public override void MoveDirectory(string sourceDirectoryName, string destinationDirectoryName)
        => LegacyCalls++;

    protected override void Dispose(bool disposing)
    {
        disposed = true;
        base.Dispose(disposing);
    }

    public RenameResult Rename(string sourcePath, string destinationPath, RenameOptions options)
    {
        ArgumentNullException.ThrowIfNull(sourcePath);
        ArgumentNullException.ThrowIfNull(destinationPath);
        ObjectDisposedException.ThrowIf(disposed, this);
        lock (gate)
        {
            Calls++;
            LastOptions = options;
            if (FailBefore)
            {
                throw new IOException("Before publication");
            }

            if (Refusal.HasValue)
            {
                return Refusal.Value;
            }

            if (options is not (RenameOptions.None or RenameOptions.NoReplace or RenameOptions.Exchange))
            {
                return RenameResult.InvalidArgument;
            }

            var parent = Path.GetDirectoryName(destinationPath) ?? "/";
            if (!Exists(sourcePath) || !Exists(parent))
            {
                return RenameResult.NotFound;
            }

            if (!DirectoryExists(parent))
            {
                return RenameResult.NotDirectory;
            }

            var occupied = Exists(destinationPath);
            if (options == RenameOptions.NoReplace && occupied)
            {
                return RenameResult.DestinationExists;
            }

            if (options == RenameOptions.Exchange && !occupied)
            {
                return RenameResult.NotFound;
            }

            if (occupied && entries[sourcePath] == entries[destinationPath])
            {
                return RenameResult.NoChange;
            }

            if (Below(destinationPath, sourcePath) || Below(sourcePath, destinationPath))
            {
                return RenameResult.InvalidArgument;
            }

            if (options != RenameOptions.Exchange && occupied)
            {
                if (DirectoryExists(sourcePath) != DirectoryExists(destinationPath))
                {
                    return DirectoryExists(sourcePath) ? RenameResult.NotDirectory : RenameResult.IsDirectory;
                }

                if (entries.Keys.Any(path => Below(path, destinationPath)))
                {
                    return RenameResult.DirectoryNotEmpty;
                }
            }

            var updated = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (path, key) in entries)
            {
                if (path == sourcePath || Below(path, sourcePath))
                {
                    updated.Add(destinationPath + path[sourcePath.Length..], key);
                }
                else if (path == destinationPath || Below(path, destinationPath))
                {
                    if (options == RenameOptions.Exchange)
                    {
                        updated.Add(sourcePath + path[destinationPath.Length..], key);
                    }
                }
                else
                {
                    updated.Add(path, key);
                }
            }

            entries = updated;
            return FailAfter ? throw new IOException("After publication") : RenameResult.Success;
        }
    }

    private static bool Below(string child, string parent)
        => child.StartsWith(parent + "/", StringComparison.Ordinal);
}
