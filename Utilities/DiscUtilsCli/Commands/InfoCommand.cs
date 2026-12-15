using System.ComponentModel;
using System.Globalization;

namespace DiscUtilsCli.Commands;

[Description(
    "Show the volumes of an image and the details of the file system opened, and any Storage Spaces pools of the disks; with --detail also the disks, partitions and physical volumes, and each pool's drives and space layouts")]
internal sealed class InfoCommand : ImageCommand<InfoSettings>
{
    /// <summary>
    ///     Unlike the other commands, <c>info</c> also works when no volume holds a file system DiscUtils reads: it shows the disks and volumes and
    ///     says so (exit code 0). When opening the file system fails, the disks and volumes are still shown before the error (exit code 1).
    /// </summary>
    protected override int RunOnDisks(CliContext cli, DiskSet disks, InfoSettings settings, string? image, CancellationToken cancellationToken)
    {
        OpenedImage? opened;
        string? none = null;

        try
        {
            opened = Status(cli, "Opening the file system...", () => OpenedImage.TryOpen(disks, settings.Options, out none));
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            WriteDisksAndVolumes(cli, disks, settings, null);
            throw;
        }

        using (opened)
        {
            WriteDisksAndVolumes(cli, disks, settings, opened?.VolumeIndex);

            if (opened is null)
            {
                Details.Write(cli, [("File system", $"none: {none}")], 12, image ?? settings.Image);
                return CliRunner.Ok;
            }

            return Run(cli, opened, settings, image, cancellationToken);
        }
    }

    protected override int Run(CliContext cli, OpenedImage opened, InfoSettings settings, string? image, CancellationToken cancellationToken)
    {
        Details.Write(cli, Details.Volume(opened), 12, image ?? settings.Image);
        return CliRunner.Ok;
    }

    private static void WriteDisksAndVolumes(CliContext cli, DiskSet disks, InfoSettings settings, int? current)
    {
        IReadOnlyList<VolumeChoice> volumes;

        try
        {
            volumes = disks.ListVolumes();
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            // The volumes could not be read (the error itself follows from the open): nothing more to show.
            return;
        }

        var paths = disks.Paths;

        if (settings.Detail)
        {
            DiskDetails.WriteDisks(cli, disks);
        }
        else if (paths.Count > 1)
        {
            if (cli.Terminal is null)
            {
                for (var i = 0; i < paths.Count; i++)
                {
                    cli.Output.WriteLine(string.Format(CultureInfo.InvariantCulture, "disk {0}: {1}", i, paths[i]));
                }

                cli.Output.WriteLine();
            }
            else
            {
                cli.Render(terminal => terminal.Write(Details.Table([.. paths.Select((path, i) => (i.ToString(CultureInfo.InvariantCulture), path))], "Disks")));
            }
        }

        if (settings.Extents)
        {
            DiskDetails.WriteExtents(cli, disks);
        }

        if (cli.Terminal is null)
        {
            foreach (var volume in volumes)
            {
                cli.Output.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0} {1,-4} {2}offset {3,14} size {4,14}  {5,-24} {6}{7}{8}",
                    volume.Index == current ? "*" : " ", volume.Index == OpenedImage.WholeDisk ? "disk" : volume.Index.ToString(CultureInfo.InvariantCulture),
                    volume.Disk is null ? string.Empty : $"disk {volume.Disk,-6} ", volume.Start, volume.Length, volume.Type, volume.FileSystem ?? "(no file system detected)",
                    $"  {volume.Identity}", volume.Space is null ? string.Empty : $"  {volume.Space}"));
            }

            cli.Output.WriteLine();
        }
        else
        {
            cli.Render(terminal => terminal.Write(Details.VolumeTable(volumes, current)));
        }

        // Storage Spaces pools, opened or not (a pool that does not open gives no volume, so its reason is shown here).
        PoolDetails.Write(cli, disks, volumes, settings.Detail);
    }
}
