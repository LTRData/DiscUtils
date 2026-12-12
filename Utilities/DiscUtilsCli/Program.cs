using System.Text;
using DiscUtils.Containers;
using DiscUtilsCli;
using DiscUtilsCli.Interactive;
using Spectre.Console;

SetupHelper.SetupContainers();
DiscUtils.FileSystems.SetupHelper.SetupFileSystems();
DiscUtils.Transports.SetupHelper.SetupTransports();

var terminal = !Console.IsOutputRedirected;

// No arguments in a console: the interactive mode (it handles Ctrl+C itself).
if (args.Length == 0 && terminal && !Console.IsInputRedirected)
{
    return InteractiveSession.Run(AnsiConsole.Console);
}

// "browse <image> [--disk ...]": the same interactive mode on a given disk set. It writes straight to the console and handles Ctrl+C itself,
// so it gets neither the buffered writer nor the handler below (BrowseCommand refuses a redirected console).
if (args.Length > 0 && string.Equals(args[0], "browse", StringComparison.OrdinalIgnoreCase))
{
    using var console = Console.OpenStandardOutput();
    return CliRunner.Run(args, Console.Out, Console.Error, console, terminal ? AnsiConsole.Console : null);
}

// Ctrl+C asks the running command to stop (it ends at its next check, with exit code 1); a second Ctrl+C ends the process.
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    if (cancellation.IsCancellationRequested)
    {
        return;
    }

    e.Cancel = true;
    cancellation.Cancel();
};

// Console.Out flushes every line, and a console window draws only a few thousand lines a second, which limits a recursive listing.
// Text goes through one buffered writer instead, flushed when the command ends (and before anything is drawn on the terminal); stderr
// stays unbuffered. Same encoding as Console.Out, without a byte order mark.
using var stdout = Console.OpenStandardOutput();
var encoding = Console.OutputEncoding.CodePage == Encoding.UTF8.CodePage ? new UTF8Encoding(false) : Console.OutputEncoding;
using var output = new StreamWriter(stdout, encoding, 1 << 16, true);

try
{
    return CliRunner.Run(args, output, Console.Error, stdout, terminal ? AnsiConsole.Console : null, cancellation.Token);
}
finally
{
    output.Flush();
}