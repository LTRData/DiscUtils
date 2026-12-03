using System.ComponentModel;
using Spectre.Console.Cli;

namespace DiscUtilsCli.Commands;

internal sealed class InfoSettings : ImageSettings
{
    [CommandOption("--detail")]
    [Description("Also show each disk (format, capacity, geometry, signature, GUID), its partition table and the physical volumes")]
    public bool Detail { get; init; }

    [CommandOption("--extents")]
    [Description("Also list the extents each disk stores (sparse and differencing images store only part of the disk)")]
    public bool Extents { get; init; }
}
