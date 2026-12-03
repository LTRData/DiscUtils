using DiscUtils;
using DiscUtilsCli.Commands;
using Spectre.Console;

namespace DiscUtilsCli;

/// <summary>
///     Copies a file or a directory tree out of a file system, preserving file timestamps where supported. On a terminal it first measures the tree
///     (a metadata walk) and shows a progress bar by bytes; otherwise it copies silently and writes failures to the error writer as they occur.
/// </summary>
internal sealed class Extraction
{
    private const int BufferSize = 1 << 20;
    private readonly byte[] _buffer = new byte[BufferSize];
    private readonly List<string> _failures = [];

    public int Files { get; private set; }

    public int Directories { get; private set; }

    public long Bytes { get; private set; }

    public int Failures => _failures.Count;

    public string Summary => $"Extracted {Files} file(s), {Directories} directorie(s), {Bytes} bytes; {Failures} failure(s).";

    /// <summary>Extracts the file or directory at <paramref name="path" /> into <paramref name="destination" />, which is created.</summary>
    public static Extraction Run(DiscFileSystem fs, string path, string destination, bool force, TextWriter error, IAnsiConsole? terminal,
        CancellationToken cancellationToken)
    {
        var extraction = new Extraction();

        if (terminal is null)
        {
            ExtractionDirectory.Run(destination, root => extraction.Copy(fs, path, root, force, null, failure =>
            {
                extraction._failures.Add(failure);
                error.WriteLine(failure);
            }, cancellationToken));

            return extraction;
        }

        var (files, bytes) = (0, 0L);
        terminal.Status().Spinner(Spinner.Known.Dots).Start("Measuring what to extract...", status =>
            (files, bytes) = Measure(fs, path, status, cancellationToken));

        terminal.Progress()
                .AutoClear(false)
                .Columns(new TaskDescriptionColumn { Alignment = Justify.Left }, new ProgressBarColumn(), new PercentageColumn(), new DownloadedColumn(),
                    new TransferSpeedColumn(), new RemainingTimeColumn(), new SpinnerColumn())
                .Start(context =>
                {
                    var task = context.AddTask($"Extracting {files} file(s)", maxValue: Math.Max(bytes, 1));
                    ExtractionDirectory.Run(destination, root => extraction.Copy(fs, path, root, force, (copied, name) =>
                    {
                        task.Increment(copied);

                        if (name is not null)
                        {
                            task.Description = $"Extracting {extraction.Files + 1}/{files} [grey]{Markup.Escape(Shorten(name, 50))}[/]";
                        }
                    }, extraction._failures.Add, cancellationToken));

                    task.Description = $"Extracted {extraction.Files} file(s)";
                    task.Value = task.MaxValue;
                });

        foreach (var failure in extraction._failures.Take(50))
        {
            terminal.MarkupLine($"[red]{Markup.Escape(failure)}[/]");
        }

        if (extraction._failures.Count > 50)
        {
            terminal.MarkupLine($"[red]... and {extraction._failures.Count - 50} more failure(s)[/]");
        }

        return extraction;
    }

    /// <summary>
    ///     The file name one stream of a file is extracted to: "name_stream" (characters a file name cannot hold become '_'), so it works on any
    ///     destination volume, not only one with alternate data streams.
    /// </summary>
    public static string StreamFileName(string path, string stream)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return $"{Details.Name(path)}_{new string(stream.Select(c => invalid.Contains(c) ? '_' : c).ToArray())}";
    }

    /// <summary>Extracts one stream (a named stream or, on ReFS, a snapshot) of a file to <see cref="StreamFileName" />, with a progress bar.</summary>
    public static Extraction RunStream(DiscFileSystem fs, string path, string stream, long length, DateTime modified, string destination, bool force,
        IAnsiConsole terminal, CancellationToken cancellationToken)
    {
        var name = StreamFileName(path, stream);
        var extraction = new Extraction();

        terminal.Progress()
                .AutoClear(false)
                .Columns(new TaskDescriptionColumn { Alignment = Justify.Left }, new ProgressBarColumn(), new PercentageColumn(), new DownloadedColumn(),
                    new TransferSpeedColumn(), new RemainingTimeColumn(), new SpinnerColumn())
                .Start(context =>
                {
                    var task = context.AddTask($"Extracting [grey]{Markup.Escape(path)}:{Markup.Escape(stream)}[/]", maxValue: Math.Max(length, 1));

                    try
                    {
                        ExtractionDirectory.Run(destination, root => extraction.WriteFile(fs, path, stream, root, name, force, modified,
                            n => task.Increment(n), cancellationToken));
                    }
                    catch (Exception ex) when (ImageCommand<ImageSettings>.IsReadFailure(ex))
                    {
                        extraction._failures.Add($"failed: {path}:{stream}: {ex.Message}");
                    }

                    task.Value = task.MaxValue;
                });

        foreach (var failure in extraction._failures)
        {
            terminal.MarkupLine($"[red]{Markup.Escape(failure)}[/]");
        }

        if (extraction.Files == 1)
        {
            terminal.MarkupLine($"[grey]Written to {Markup.Escape(Path.Combine(destination, name))}[/]");
        }

        return extraction;
    }

    /// <summary>Files and bytes (default streams) below a path: a metadata walk.</summary>
    private static (int Files, long Bytes) Measure(DiscFileSystem fs, string path, StatusContext status, CancellationToken cancellationToken)
    {
        if (!fs.DirectoryExists(path))
        {
            return (1, fs.GetFileLength(path));
        }

        var files = 0;
        long bytes = 0;
        var directories = 0;
        var pending = new Stack<string>([path]);

        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                foreach (var child in fs.GetDirectories(directory))
                {
                    pending.Push(child);
                }

                foreach (var file in fs.GetFiles(directory))
                {
                    files++;
                    bytes += fs.GetFileLength(file);
                }
            }
            catch (Exception ex) when (ImageCommand<ImageSettings>.IsReadFailure(ex))
            {
                // Reported by the copy, which meets the same failure.
            }

            if (++directories % 256 == 0)
            {
                status.Status($"Measuring what to extract: {files} file(s), {Details.Size(bytes)}...");
            }
        }

        return (files, bytes);
    }

    private void Copy(DiscFileSystem fs, string path, ExtractionDirectory parent, bool force, Action<long, string?>? progress,
        Action<string> fail, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (fs.DirectoryExists(path))
            {
                using var childDirectory = path.Length == 0 ? null : parent.OpenChild(Details.Name(path));
                Directories++;
                foreach (var child in fs.GetFileSystemEntries(path))
                    Copy(fs, child, childDirectory ?? parent, force, progress, fail, cancellationToken);
                return;
            }

            progress?.Invoke(0, path);
            WriteFile(fs, path, null, parent, Details.Name(path), force, fs.GetLastWriteTimeUtc(path),
                n => progress?.Invoke(n, null), cancellationToken);
        }
        catch (Exception ex) when (ImageCommand<ImageSettings>.IsReadFailure(ex))
        {
            fail($"failed: {path}: {ex.Message}");
        }
    }

    private void WriteFile(DiscFileSystem fs, string path, string? stream, ExtractionDirectory parent, string name, bool force,
        DateTime modified, Action<long> progress, CancellationToken cancellationToken)
    {
        long copied = 0;
        parent.WriteFile(name, force, fs.GetCreationTimeUtc(path), modified, output =>
        {
            using var source = FileContent.OpenRead(fs, path, stream);
            var expected = source.Length;
            int read;
            while ((read = source.Read(_buffer, 0, _buffer.Length)) != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                output.Write(_buffer, 0, read);
                copied += read;
                progress(read);
            }
            if (copied != expected)
                throw new EndOfStreamException($"Expected {expected} bytes from '{path}', received {copied}.");
        }, cancellationToken);

        Bytes += copied;
        Files++;
    }

    internal static string Shorten(string text, int length) => length <= 3 || text.Length <= length ? text : "..." + text.Substring(text.Length - (length - 3));
}