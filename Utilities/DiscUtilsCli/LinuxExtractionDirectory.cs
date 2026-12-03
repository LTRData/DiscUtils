using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DiscUtilsCli;

/// <summary>Single-component *at operations anchored to directory descriptors. Landlock also checks the actual
/// parent of a creation or rename if another process moves an already opened descendant outside the root.</summary>
internal sealed class LinuxExtractionDirectory : ExtractionDirectory
{
    private const int AtCurrentDirectory = -100, AtFollow = 0x400;
    private static readonly int Directory = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 1 << 14 : 1 << 16;
    private static readonly int NoFollow = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 1 << 15 : 1 << 17;
    private const int CloseOnExec = 0x80000, ReadWrite = 2;
    private static readonly int Temporary = 0x400000 | Directory;
    private const int Exists = 17, Missing = 2;
    private readonly SafeFileHandle _directory;
    private int Descriptor => _directory.DangerousGetHandle().ToInt32();

    private LinuxExtractionDirectory(int fd) => _directory = new SafeFileHandle((IntPtr)fd, true);

    internal static LinuxExtractionDirectory OpenRoot(string path)
    {
        var current = new LinuxExtractionDirectory(Check(openat(AtCurrentDirectory, "/", Directory | CloseOnExec, 0), "open root"));
        try
        {
            bool creating = false;
            foreach (var name in Path.GetFullPath(path).Split(['/'], StringSplitOptions.RemoveEmptyEntries))
            {
                var fd = openat(current.Descriptor, name, Directory | NoFollow | CloseOnExec, 0);
                if (fd < 0 && Marshal.GetLastWin32Error() == Missing)
                {
                    if (!creating)
                    {
                        current.RestrictWrites();
                        creating = true;
                    }
                    fd = current.OpenDirectory(name);
                }

                var next = new LinuxExtractionDirectory(Check(fd, "open destination"));
                current.Dispose();
                current = next;
            }

            current.RestrictWrites();
            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    private void RestrictWrites()
    {
        const int CreateRuleset = 444, AddRule = 445, RestrictSelf = 446;
        // Handle writes, removal, creation of all entry kinds, and cross-directory rename/link.
        // ABI 3 also provides truncate mediation. Reads of the source image remain available.
        if (query(CreateRuleset, IntPtr.Zero, UIntPtr.Zero, 1) < 3)
            throw new PlatformNotSupportedException("Confined extraction requires Linux Landlock ABI 3 or later.");

        ulong access = (1UL << 1) | (0x7ffUL << 4);
        using var rules = new SafeFileHandle((IntPtr)Check((int)create(CreateRuleset, ref access, (UIntPtr)8, 0), "create Landlock ruleset"), true);
        var beneath = new PathBeneath { Access = access, DirectoryFd = Descriptor };
        Check((int)add(AddRule, rules, 1, ref beneath, 0), "authorize destination");
        Check(prctl(38, (UIntPtr)1, UIntPtr.Zero, UIntPtr.Zero, UIntPtr.Zero), "set no_new_privs");
        Check((int)restrict(RestrictSelf, rules, 0), "restrict extraction");
    }

    private int OpenDirectory(string name)
    {
        if (mkdirat(Descriptor, name, 0x1c0) < 0 && Marshal.GetLastWin32Error() != Exists)
            throw Error("create directory");
        // Do not descend into a bind mount supplied inside the output tree.
        var how = new OpenHow { Flags = (ulong)(Directory | NoFollow | CloseOnExec), Resolve = 0x01 | 0x04 | 0x08 };
        return (int)openat2(437, Descriptor, name, ref how, (UIntPtr)24);
    }

    internal override ExtractionDirectory OpenChild(string name)
    {
        CheckName(name);
        return new LinuxExtractionDirectory(Check(OpenDirectory(name), "open child directory"));
    }

    internal override void WriteFile(string name, bool replace, DateTime created, DateTime modified,
        Action<Stream> copy, CancellationToken cancellation)
    {
        CheckName(name);
        // No name exists while source reads, cancellation, flushing or timestamp setting can still fail.
        int fd = Check(openat(Descriptor, ".", Temporary | ReadWrite | CloseOnExec, 0x180), "create anonymous output (O_TMPFILE)");
        using var handle = new SafeFileHandle((IntPtr)fd, true);
        using var file = new FileStream(handle, FileAccess.Write);
        copy(file);
        file.Flush();
        var ticks = modified.ToUniversalTime().Ticks - 621355968000000000L;
        var seconds = Math.DivRem(ticks, TimeSpan.TicksPerSecond, out var remainder);
        if (remainder < 0) { seconds--; remainder += TimeSpan.TicksPerSecond; }
        var times = new[] { new Timespec { Nanoseconds = (1L << 30) - 2 }, new Timespec { Seconds = seconds, Nanoseconds = remainder * 100 } };
        Check(futimens(fd, times), "set output timestamp");
        cancellation.ThrowIfCancellationRequested();

        string source = "/proc/self/fd/" + fd.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (linkat(AtCurrentDirectory, source, Descriptor, name, AtFollow) == 0) return;
        if (!replace || Marshal.GetLastWin32Error() != Exists) throw Error("publish output");

        string staging = ".discutils-" + Guid.NewGuid().ToString("N");
        Check(linkat(AtCurrentDirectory, source, Descriptor, staging, AtFollow), "link completed output");
        try
        {
            cancellation.ThrowIfCancellationRequested();
            Check(renameat(Descriptor, staging, Descriptor, name), "replace output");
        }
        catch
        {
            Check(unlinkat(Descriptor, staging, 0), "remove staged output");
            throw;
        }
    }

    public override void Dispose() => _directory.Dispose();

    private static int Check(int result, string operation) => result < 0 ? throw Error(operation) : result;
    private static IOException Error(string operation) => new IOException($"Cannot {operation}.", new Win32Exception(Marshal.GetLastWin32Error()));

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenHow { public ulong Flags, Mode, Resolve; }
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern long openat2(long id, int directory, string name, ref OpenHow how, UIntPtr size);
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct PathBeneath { public ulong Access; public int DirectoryFd; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec { public long Seconds; public long Nanoseconds; }

    [DllImport("libc", SetLastError = true)] private static extern int openat(int parent, string name, int flags, uint mode);
    [DllImport("libc", SetLastError = true)] private static extern int mkdirat(int parent, string name, uint mode);
    [DllImport("libc", SetLastError = true)] private static extern int unlinkat(int parent, string name, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int renameat(int parent, string from, int newParent, string to);
    [DllImport("libc", SetLastError = true)] private static extern int linkat(int parent, string from, int newParent, string to, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int futimens(int fd, Timespec[] times);
    [DllImport("libc", SetLastError = true)] private static extern int prctl(int option, UIntPtr arg, UIntPtr a, UIntPtr b, UIntPtr c);
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)] private static extern long query(long id, IntPtr attr, UIntPtr size, uint flags);
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)] private static extern long create(long id, ref ulong access, UIntPtr size, uint flags);
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)] private static extern long add(long id, SafeFileHandle rules, int type, ref PathBeneath attr, uint flags);
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)] private static extern long restrict(long id, SafeFileHandle rules, uint flags);
}
