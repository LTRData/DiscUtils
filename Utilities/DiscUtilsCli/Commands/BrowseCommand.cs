using System.ComponentModel;
using DiscUtilsCli.Interactive;
using Spectre.Console.Cli;

namespace DiscUtilsCli.Commands;

[Description("Start the interactive browser on an image and the other disks of its set (--disk); without arguments the program asks for the image")]
internal sealed class BrowseCommand : Command<BrowseSettings>
{
    public override int Execute(CommandContext context, BrowseSettings settings, CancellationToken cancellationToken)
    {
        var cli = (CliContext)context.Data!;

        // The browser prompts: it needs a console on both sides.
        if (cli.Terminal is null || Console.IsInputRedirected)
        {
            cli.Error.WriteLine("error: browse needs an interactive console (input and output not redirected).");
            return CliRunner.Usage;
        }

        return InteractiveSession.Run(cli.Terminal, [settings.Image, .. settings.Disks]);
    }
}
