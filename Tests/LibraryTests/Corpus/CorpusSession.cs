using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using DiscUtils;

namespace LibraryTests.Corpus;

/// <summary>Bounds synchronous reader calls. Only the process supervisor can stop a stuck worker.</summary>
internal sealed class CorpusSession(CorpusReport report, Func<CorpusSession.Image> open) : IDisposable
{
    internal sealed class Image(DiscFileSystem fileSystem, IDisposable? disk = null) : IDisposable
    {
        public DiscFileSystem FileSystem => fileSystem;

        public void Dispose()
        {
            try { fileSystem.Dispose(); }
            finally { disk?.Dispose(); }
        }
    }

    private readonly string? _trace = Environment.GetEnvironmentVariable("DISCUTILS_CORPUS_TRACE");
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private static readonly TimeSpan Budget = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private Image? _image;
    private bool _stopped;

    private bool Wait(Task task, string path, string operation)
    {
        var remaining = Budget - _clock.Elapsed;
        if (remaining > TimeSpan.Zero && task.Wait(remaining < Timeout ? remaining : Timeout))
        {
            return true;
        }

        _stopped = _clock.Elapsed >= Budget;
        report.Fail(_stopped ? "budget" : "timeout", path, operation);
        return false;
    }

    private void Trace(string operation, string path)
    {
        if (!string.IsNullOrEmpty(_trace))
        {
            File.WriteAllText(_trace, $"{operation} {path}");
        }
    }

    /// <summary>Ext currently signals both unsupported features and invalid metadata with IOException.
    /// Recognize only known validation failures. Unknown I/O failures remain failures even on refused views.</summary>
    private static string OpenFailure(Exception ex)
    {
        if (ex is InvalidDataException) { return "setup"; }
        if (ex is NotSupportedException) { return "unsupported-open"; }
        if (ex is not IOException) { return "open-error"; }
        var message = ex.Message;
        if (message.StartsWith("Incompatible ext features present:", StringComparison.Ordinal) ||
            message == "Old ext revision - not supported")
        {
            return "unsupported-open";
        }

        return message.StartsWith("Invalid ext ", StringComparison.Ordinal) ||
            message.StartsWith("Invalid superblock magic", StringComparison.Ordinal) ||
            message.StartsWith("Invalid journal ", StringComparison.Ordinal) ||
            message.StartsWith("Inconsistent ext metadata", StringComparison.Ordinal) ||
            message == "Ext group descriptor table exceeds the filesystem" ? "rejected" : "open-error";
    }

    internal bool Open(bool refused, bool retry = false)
    {
        var operation = retry ? "reopen" : "open";
        Trace(operation, "/");
        if (!retry)
        {
            report.Field("mount").Available++;
            report.Field("mount").Attempted++;
        }

        var task = Task.Run(open);
        try
        {
            if (!Wait(task, "/", operation))
            {
                _ = task.ContinueWith(t =>
                {
                    if (t.Status == TaskStatus.RanToCompletion) { t.Result.Dispose(); }
                    else { _ = t.Exception; }
                }, TaskScheduler.Default);
                return false;
            }

            _image = task.Result;
            return retry || report.Compare("mount", "/", !refused, "Linux refused, reader opened", "unexpected-open");
        }
        catch (AggregateException e)
        {
            var error = e.InnerException ?? e;
            var kind = OpenFailure(error);
            if (!retry && kind == "rejected")
            {
                if (report.Compare("mount", "/", refused, error.Message, kind))
                {
                    report.Note("refused", "/", error.Message);
                }
            }
            else
            {
                report.Fail(retry ? "reopen" : kind, "/", error.ToString());
            }

            return false;
        }
    }

    /// <summary>Keep workers away from the report. After a timeout, retire that entire image
    /// and reopen lazily for the next operation. Compare Linux errors only at the named operation.</summary>
    internal bool Run<T>(string path, string operation, Func<DiscFileSystem, T> action, out T value, string? errno = null)
    {
        value = default!;
        if (_stopped || (_image == null && !Open(false, retry: true)))
        {
            _stopped = true;
            return false;
        }

        Trace(operation, path);
        var image = _image ?? throw new InvalidOperationException("No image after successful open");
        if (errno != null)
        {
            report.Field("error." + operation).Attempted++;
        }
        else if (operation != "open")
        {
            report.Field(operation == "lstat" ? "type" : operation).Attempted++;
        }
        var task = Task.Run(() => action(image.FileSystem));
        try
        {
            if (!Wait(task, path, operation))
            {
                _image = null;
                _ = task.ContinueWith(t =>
                {
                    _ = t.Exception;
                    image.Dispose();
                }, TaskScheduler.Default);
                return false;
            }

            value = task.Result;
            if (errno == null) { return true; }
            report.Compare("error." + operation, path, false, $"{operation} expected {errno}", "unexpected-success");
        }
        catch (AggregateException e)
        {
            var error = e.InnerException ?? e;
            if (errno != null && error is IOException or UnauthorizedAccessException)
            {
                report.Compare("error." + operation, path, true, string.Empty);
                report.Note("operation-refused", path, $"{operation} Linux {errno}, reader {error.GetType().Name}: {error.Message}");
            }
            else
            {
                report.Fail("error", path, $"{operation} {error.GetType().Name}: {error.Message}");
            }
        }

        return false;
    }

    public void Dispose() => _image?.Dispose();
}
