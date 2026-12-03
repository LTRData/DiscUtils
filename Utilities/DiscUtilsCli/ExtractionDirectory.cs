using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace DiscUtilsCli;

/// <summary>An opened output directory. Guest names enter the host namespace one component at a time.</summary>
internal abstract class ExtractionDirectory : IDisposable
{
    internal static void Run(string path, Action<ExtractionDirectory> extract)
    {
#if NET48
        if (Type.GetType("Mono.Runtime") is not null)
            throw new PlatformNotSupportedException("Mono FileStream cannot adopt the native extraction handles.");
#endif
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            using var root = WindowsExtractionDirectory.OpenRoot(path);
            extract(root);
            return;
        }

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ||
            RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
            throw new PlatformNotSupportedException("Confined extraction requires Windows or 64-bit x86/Arm Linux with Landlock.");

        // Landlock applies to the calling thread and its future children. Never restrict a caller or thread-pool thread.
        ExceptionDispatchInfo? error = null;
        var worker = new Thread(() =>
        {
            try
            {
                using var root = LinuxExtractionDirectory.OpenRoot(path);
                extract(root);
            }
            catch (Exception ex)
            {
                error = ExceptionDispatchInfo.Capture(ex);
            }
        });
        worker.Start();
        worker.Join();
        error?.Throw();
    }

    protected static void CheckName(string name)
    {
        if (name.Length == 0 || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.Contains('/') || name.Contains('\\'))
            throw new IOException($"Invalid extraction filename '{name}'.");
    }

    internal abstract ExtractionDirectory OpenChild(string name);
    internal abstract void WriteFile(string name, bool replace, DateTime created, DateTime modified,
        Action<Stream> copy, CancellationToken cancellation);
    public abstract void Dispose();
}
