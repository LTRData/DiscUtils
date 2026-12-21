using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using DiscUtils;

namespace LibraryTests.Corpus;

/// <summary>Bounds synchronous reader calls. Only the process supervisor can stop a stuck worker.</summary>
internal sealed class CorpusSession(CorpusReport report, Func<CorpusSession.Image> open, CorpusLimits limits) : IDisposable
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
    private readonly TimeSpan _budget = TimeSpan.FromSeconds(limits.ReaderSeconds);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private Image? _image;
    private bool _stopped;

    internal bool IsExt { get; private set; }

    internal bool SupportsLinkMetadata => IsExt;

    private bool Wait(Task task, string path, string operation, TimeSpan? timeout = null)
    {
        var remaining = _budget - _clock.Elapsed;
        var operationTimeout = timeout ?? Timeout;
        var budgetFirst = remaining <= operationTimeout;
        if (remaining > TimeSpan.Zero && task.Wait(budgetFirst ? remaining : operationTimeout))
        {
            return true;
        }

        _stopped = budgetFirst || _clock.Elapsed >= _budget;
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

    /// <summary>Ext uses IOException for both unsupported features and validation failures.
    /// Classify the reader's evidence without inferring an equivalent Linux errno.</summary>
    private static string RefusalCategory(Exception error, bool mounting)
    {
        if (error is InvalidDataException)
        {
            return "setup";
        }

        if (error is NotSupportedException)
        {
            return "missing-capability";
        }

        if (error is IOException)
        {
            var message = error.Message;
            if (message.StartsWith("Incompatible ext features present:", StringComparison.Ordinal) ||
                message == "Old ext revision - not supported")
            {
                return "missing-capability";
            }

            // Preserve the mount rejection allowlist. Recognize additional known extent
            // validation failures when observing a file or directory operation.
            if (message.StartsWith("Invalid ext ", StringComparison.Ordinal) ||
                message.StartsWith("Invalid superblock magic", StringComparison.Ordinal) ||
                message.StartsWith("Invalid journal ", StringComparison.Ordinal) ||
                message.StartsWith("Inconsistent ext metadata", StringComparison.Ordinal) ||
                message == "Ext group descriptor table exceeds the filesystem" ||
                (!mounting && message is "Invalid extent header magic" or "Invalid extent tree depth" or
                    "Invalid extent node capacity or entry count" or "Invalid extent logical block order" or
                    "Invalid zero-length extent" or "Extent index points outside the filesystem data blocks" or
                    "Truncated extent header" or "Cyclic extent index" or "Extent index exceeds its parent range" or
                    "Empty indexed extent leaf" or "Invalid allocation extent range" or "Invalid extent file size" or
                    "Truncated ext inode" or "Unexpected ext attribute value inode" or "Incomplete ext directory record" or
                    "Directory entry references an invalid inode" or "Ext logical block exceeds the legacy block map" or
                    "Ext file size exceeds the legacy block map"))
            {
                return "malformed-metadata";
            }

            return mounting ? "unknown-io" : "operation-refusal";
        }

        return !mounting && error is UnauthorizedAccessException ? "operation-refusal" : "unexpected-exception";
    }

    private string ObserveRefusal(string path, string operation, Exception error, bool mounting)
    {
        var category = RefusalCategory(error, mounting);
        report.Note("reader-refusal", path, $"{operation} {category}, {error.GetType().Name}: {error.Message}");
        return category;
    }

    internal bool Open(bool refused, bool retry = false)
    {
        var operation = retry ? "reopen" : "open";
        Trace(operation, "/");
        if (!retry)
        {
            report.Field("mount").Available++;
            report.Field("mount").Attempted++;
            if (refused)
            {
                report.Note("errno-unavailable", "/", "mount reference errno unavailable");
            }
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
            IsExt = _image.FileSystem is DiscUtils.Ext.ExtFileSystem;
            return retry || report.Compare("mount", "/", !refused, "Linux refused, reader opened", "unexpected-open");
        }
        catch (AggregateException e)
        {
            var error = e.InnerException ?? e;
            var category = ObserveRefusal("/", operation, error, mounting: true);
            var kind = category switch
            {
                "setup" => "setup",
                "missing-capability" => "unsupported-open",
                "malformed-metadata" => "rejected",
                _ => "open-error"
            };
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
    /// and reopen lazily for the next operation. Compare Linux errors only at the named operation.
    /// An incomplete result is returned to the caller without comparing a reference refusal.</summary>
    internal bool Run<T>(string path, string operation, Func<DiscFileSystem, T> action, out T value,
        string? errno = null, TimeSpan? timeout = null, Func<T, bool>? completed = null)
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
            report.Field(operation switch
            {
                "lstat" => "type",
                "readlink" => "target",
                _ => operation
            }).Attempted++;
        }
        var task = Task.Run(() => action(image.FileSystem));
        try
        {
            if (!Wait(task, path, operation, timeout))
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
            if (errno == null || (completed != null && !completed(value))) { return true; }
            report.Compare("error." + operation, path, false, $"{operation} expected {errno}", "unexpected-success");
        }
        catch (AggregateException e)
        {
            var error = e.InnerException ?? e;
            var category = ObserveRefusal(path, operation, error, mounting: false);
            if (errno != null && category is "malformed-metadata" or "operation-refusal")
            {
                // This compares the outcome of the named call only. The reader does not expose POSIX errno.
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
