using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DiscUtilsCli;

/// <summary>Open each component relative to a directory handle without processing reparses. Ancestors stay
/// open without delete sharing until publication, preventing a rename of the directory being written into.</summary>
internal sealed unsafe class WindowsExtractionDirectory : ExtractionDirectory
{
    private const uint Synchronize = 0x100000, ReadAttributes = 0x80, Delete = 0x10000;
    private const uint OpenReparsePoint = 0x200000, Synchronous = 0x20, DirectoryFile = 1, NonDirectoryFile = 0x40;
    private const uint DirectoryAttribute = 0x10, ReparseAttribute = 0x400;
    private readonly SafeFileHandle _directory;
    private readonly WindowsExtractionDirectory? _ownedParent;

    private WindowsExtractionDirectory(SafeFileHandle directory, WindowsExtractionDirectory? ownedParent = null)
    {
        _directory = directory;
        _ownedParent = ownedParent;
    }

    internal static WindowsExtractionDirectory OpenRoot(string path)
    {
        var full = Path.GetFullPath(path);
        string drive = Path.GetPathRoot(full)!;
        if (drive.Length != 3 || drive[1] != ':')
            throw new NotSupportedException("Confined Windows extraction requires a local drive path.");

        var handle = CreateFileW(@"\\?\" + drive, ReadAttributes | 0x20, 3, IntPtr.Zero, 3, 0x02000000 | OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid) throw LastError("open destination drive");
        var current = new WindowsExtractionDirectory(handle);
        try
        {
            foreach (var name in full.Substring(drive.Length).Split(['\\'], StringSplitOptions.RemoveEmptyEntries))
                current = new WindowsExtractionDirectory(current.OpenDirectory(name), current);
            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    internal override ExtractionDirectory OpenChild(string name) => new WindowsExtractionDirectory(OpenDirectory(name));

    private SafeFileHandle OpenDirectory(string name)
    {
        CheckName(name);
        var handle = OpenRelative(name, ReadAttributes | 0x20, 3, 3, DirectoryFile);
        try
        {
            if (!GetFileInformationByHandleEx(handle, 9, out var info, 8))
                throw LastError("read directory attributes");
            if ((info.Attributes & (ReparseAttribute | DirectoryAttribute)) != DirectoryAttribute)
                throw new IOException("An extraction directory is a reparse point or is not a directory.");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private SafeFileHandle OpenRelative(string name, uint access, uint share, uint disposition, uint options)
    {
        fixed (char* buffer = name)
        {
            ushort length = checked((ushort)(name.Length * sizeof(char)));
            var text = new UnicodeString { Length = length, MaximumLength = length, Buffer = (IntPtr)buffer };
            var attr = new ObjectAttributes
            {
                Length = sizeof(ObjectAttributes), Root = _directory.DangerousGetHandle(),
                Name = (IntPtr)(&text), Attributes = 0x1000 | CaseLookupFlags()
            };
            var status = NtCreateFile(out var file, access | Synchronize, ref attr, out _, IntPtr.Zero,
                0, share, disposition, options | OpenReparsePoint | Synchronous, IntPtr.Zero, 0);
            GC.KeepAlive(_directory);
            if (status < 0)
            {
                file.Dispose();
                throw NtError("open extraction component", status);
            }
            return file;
        }
    }

    private uint CaseLookupFlags()
    {
        if (GetFileInformationByHandleEx(_directory, 23, out var info, sizeof(uint)))
            return (info.Attributes & 1) != 0 ? 0u : 0x40u; // OBJ_CASE_INSENSITIVE
        int error = Marshal.GetLastWin32Error();
        if (error is 1 or 50 or 87) return 0x40; // Older systems have no per-directory case flag.
        throw LastError("query directory case sensitivity");
    }

    internal override void WriteFile(string name, bool replace, DateTime created, DateTime modified, Action<Stream> copy, CancellationToken cancellation)
    {
        CheckName(name);
        using var handle = OpenRelative(".discutils-" + Guid.NewGuid().ToString("N"), 0x40000000 | Delete, 0, 2, NonDirectoryFile);
        try
        {
            using (var borrowed = new SafeFileHandle(handle.DangerousGetHandle(), false))
            using (var output = new FileStream(borrowed, FileAccess.Write))
                copy(output); // Finish buffered writes before publication. The original handle owns the file.
            long creation = created.ToFileTimeUtc(), write = modified.ToFileTimeUtc();
            if (!SetFileTime(handle, ref creation, IntPtr.Zero, ref write)) throw LastError("set output timestamps");

            // FILE_RENAME_INFORMATION contains a BOOLEAN, an aligned HANDLE, a byte count and a UTF-16 name.
            int nameOffset = IntPtr.Size * 2 + sizeof(uint);
            int bytes = checked(name.Length * sizeof(char));
            var rename = new byte[Math.Max(IntPtr.Size == 8 ? 24 : 16, checked(nameOffset + bytes))];
            fixed (byte* info = rename)
            fixed (char* chars = name)
            {
                info[0] = replace ? (byte)1 : (byte)0;
                *(IntPtr*)(info + IntPtr.Size) = _directory.DangerousGetHandle();
                *(int*)(info + 2 * IntPtr.Size) = bytes;
                Buffer.MemoryCopy(chars, info + nameOffset, bytes, bytes);
                cancellation.ThrowIfCancellationRequested();
                int status = NtSetInformationFile(handle, out _, info, (uint)rename.Length, 10);
                GC.KeepAlive(_directory);
                if (status < 0) throw NtError("publish output", status);
            }
        }
        catch
        {
            byte remove = 1;
            int status = NtSetInformationFile(handle, out _, &remove, 1, 13);
            if (status < 0) throw NtError("remove staged output", status);
            throw;
        }
    }

    public override void Dispose()
    {
        _directory.Dispose();
        _ownedParent?.Dispose();
    }

    private static IOException LastError(string operation) => new IOException($"Cannot {operation}.", new Win32Exception(Marshal.GetLastWin32Error()));
    private static IOException NtError(string operation, int status) => new IOException($"Cannot {operation}.", new Win32Exception((int)RtlNtStatusToDosError(status)));

    [StructLayout(LayoutKind.Sequential)] private struct UnicodeString { public ushort Length, MaximumLength; public IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)] private struct ObjectAttributes { public int Length; public IntPtr Root, Name; public uint Attributes; public IntPtr Security, Quality; }
    [StructLayout(LayoutKind.Sequential)] private struct IoStatus { public IntPtr Status, Information; }
    [StructLayout(LayoutKind.Sequential)] private struct AttributeTag { public uint Attributes, Tag; }

    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32", SetLastError = true)] private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int type, out AttributeTag info, uint size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool SetFileTime(SafeFileHandle handle, ref long creation, IntPtr access, ref long modified);
    [DllImport("ntdll")] private static extern int NtCreateFile(out SafeFileHandle file, uint access, ref ObjectAttributes attributes, out IoStatus io,
        IntPtr allocation, uint fileAttributes, uint share, uint disposition, uint options, IntPtr ea, uint eaLength);
    [DllImport("ntdll")] private static extern int NtSetInformationFile(SafeFileHandle file, out IoStatus io, void* buffer, uint size, int type);
    [DllImport("ntdll")] private static extern uint RtlNtStatusToDosError(int status);
}
