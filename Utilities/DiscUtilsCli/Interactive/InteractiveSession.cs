using System.Globalization;
using DiscUtils;
using DiscUtils.Windows;
using DiscUtilsCli.Commands;
using Spectre.Console;

namespace DiscUtilsCli.Interactive;

/// <summary>
///     <c>DiscUtilsCli</c> without arguments in a console, or <c>browse</c>: asks for an image (or takes the disk set given), shows its volumes
///     (partitions, and the volumes of several disks: Storage Spaces spaces, dynamic disks, LVM) to choose from, then offers a menu (browse,
///     details, Storage Spaces pools, and for ReFS validate and redo log). Further disks of the set can be added from the volume list. Browsing is
///     a directory tree with a details pane, driven by the arrow keys (<see cref="TreeBrowser" />); a file or folder can be extracted from it.
///     Ctrl+C stops a running validation or extraction and returns to the menu; at a prompt it ends the program.
/// </summary>
internal static class InteractiveSession
{
    private const string Browse = "Browse files";
    private const string VolumeDetails = "Volume details";
    private const string PoolSummary = "Storage Spaces pools";
    private const string Validate = "Validate (ReFS)";
    private const string RedoLog = "Redo log (ReFS)";
    private const string OtherVolume = "Choose another volume";
    private const string OtherImage = "Open another image";
    private const string Quit = "Quit";

    /// <summary>Runs the session; <paramref name="first" /> is a disk set to open first (<c>browse</c>), else the session asks for an image.</summary>
    public static int Run(IAnsiConsole console, IReadOnlyList<string>? first = null)
    {
        console.Write(new Rule($"[bold]{CliRunner.Name}[/] [grey]read-only disk image browser[/]").LeftJustified());

        var paths = first;

        while (true)
        {
            if (paths is null)
            {
                if (AskImage(console) is not { } image)
                {
                    return CliRunner.Ok;
                }

                paths = [image];
            }

            if (BrowseVolumes(console, paths) == MenuExit.Quit)
            {
                return CliRunner.Ok;
            }

            paths = null;
        }
    }

    /// <summary>
    ///     Shows the volume list of a disk set and opens the volumes chosen from it, until the user quits or wants another image. Disks added from
    ///     the volume list stay in the set.
    /// </summary>
    private static MenuExit BrowseVolumes(IAnsiConsole console, IReadOnlyList<string> paths)
    {
        while (ChooseVolume(console, ref paths) is ({ } volume, { } disks))
        {
            OpenedImage? opened = null;
            var set = paths;

            try
            {
                // The image takes over the set the volume was picked from (its volumes and pools are not read again).
                console.Status().Spinner(Spinner.Known.Dots).Start($"Opening volume {VolumeNumber(volume)} of {Markup.Escape(SetName(set))}...",
                    _ => opened = OpenedImage.OpenOwning(disks, new ImageOptions(volume.Index)));
            }
            catch (Exception ex) when (ImageCommand<ImageSettings>.IsReadFailure(ex))
            {
                console.MarkupLine($"[red]Could not open volume {VolumeNumber(volume)}:[/] {Markup.Escape(ex.Message)}");
                continue;
            }

            using (opened)
            {
                var fs = opened!.FileSystem;
                console.MarkupLine($"[green]Opened[/] {Markup.Escape(opened.FileSystemName)} on volume {Markup.Escape(opened.Volume)}, {Details.Size(fs.Size)}"
                                   + (Details.TryGetSpace(fs, out _, out var available, out _) ? $", {Details.Size(available)} available" : string.Empty)
                                   + (fs.VolumeLabel is { Length: > 0 } label ? $", label [bold]{Markup.Escape(label)}[/]" : string.Empty));

                var exit = Menu(console, opened, set);

                if (exit != MenuExit.OtherVolume)
                {
                    return exit;
                }
            }
        }

        return MenuExit.OtherImage;
    }

    /// <summary>
    ///     The volume list: the set's volumes with their offset, size, type, detected file system and (Storage Spaces) space, one of which the user
    ///     picks. The list also offers the set's Storage Spaces pools, the numbered files beside the first disk (<see cref="NumberedDisks" />) and
    ///     another disk; added disks go into <paramref name="paths" /> and the list is read again. Returns the picked volume with the open set it
    ///     was picked from (the caller disposes it), or nulls to go back to the image prompt. A single disk without a partition table is shown as
    ///     one volume.
    /// </summary>
    private static (VolumeChoice? Volume, DiskSet? Disks) ChooseVolume(IAnsiConsole console, ref IReadOnlyList<string> paths)
    {
        // The last set that opened: disks added from the list that break the set are dropped back to it.
        IReadOnlyList<string>? opened = null;

        while (true)
        {
            var set = paths;
            DiskSet? disks = null;
            IReadOnlyList<VolumeChoice> volumes = [];

            try
            {
                console.Status().Spinner(Spinner.Known.Dots).Start($"Reading the volumes of {Markup.Escape(SetName(set))}...", _ =>
                {
                    disks = DiskSet.Open(set);
                    volumes = disks.ListVolumes();
                });
            }
            catch (Exception ex) when (ImageCommand<ImageSettings>.IsReadFailure(ex))
            {
                disks?.Dispose();
                console.MarkupLine($"[red]Could not open {Markup.Escape(SetName(set))}:[/] {Markup.Escape(ex.Message)}");

                // Disks just added from this list that break the set are dropped again; a set that never opened goes back to the image prompt.
                if (opened is null)
                {
                    return (null, null);
                }

                console.MarkupLine($"[yellow]Left out the {set.Count - opened.Count} disk(s) just added.[/]");
                paths = opened;
                continue;
            }

            opened = set;
            var kept = false;

            try
            {
                var action = PickVolume(console, disks!, volumes, set);

                switch (action)
                {
                    case { Volume: { } volume }:
                        kept = true;
                        return (volume, disks);
                    case { Added: { } added }:
                        paths = [.. set, .. added];
                        break;
                    default:
                        return (null, null);
                }
            }
            finally
            {
                if (!kept)
                {
                    disks!.Dispose();
                }
            }
        }
    }

    /// <summary>One pick from the volume list: a volume, disks to add, or back (neither).</summary>
    private static (VolumeChoice? Volume, IReadOnlyList<string>? Added) PickVolume(IAnsiConsole console, DiskSet disks, IReadOnlyList<VolumeChoice> volumes,
        IReadOnlyList<string> paths)
    {
        while (true)
        {
            console.Write(Details.VolumeTable(volumes, title: $"Volumes of {SetName(paths)}"));

            // The extra entries are choices of their own (sentinel indexes); the cursor starts on the first volume with a file system.
            var back = new VolumeChoice(int.MinValue, string.Empty, 0, 0, string.Empty, null);
            var addDisk = new VolumeChoice(int.MinValue + 1, string.Empty, 0, 0, string.Empty, null);
            var addNumbered = new VolumeChoice(int.MinValue + 2, string.Empty, 0, 0, string.Empty, null);
            var pools = new VolumeChoice(int.MinValue + 3, string.Empty, 0, 0, string.Empty, null);
            var numbered = NumberedDisks.Siblings(paths[0], paths);
            var hasPools = Guard(console, () => _ = disks.Pools) && disks.Pools.Count > 0;

            var prompt = new SelectionPrompt<VolumeChoice>()
                         .Title("Open which volume?")
                         .PageSize(Math.Max(3, Math.Min(volumes.Count + 4, 20)))
                         .UseConverter(v => v == back ? "Back (another image)"
                             : v == addDisk ? "Add another disk of the set..."
                             : v == addNumbered ? $"Add the numbered disks beside it ({Markup.Escape(NumberedList(numbered))})"
                             : v == pools ? "Storage Spaces pools"
                             : $"{VolumeNumber(v),-5} {Details.Size(v.Length),12}  {Markup.Escape(v.Type)}  "
                               + (v.FileSystem is null ? "[grey](no file system detected)[/]" : $"[green]{Markup.Escape(v.FileSystem)}[/]")
                               + (v.Space is null ? string.Empty : $"  [grey]{Markup.Escape(v.Space)}[/]"))
                         .AddChoices(volumes.Where(v => v.FileSystem is not null).Concat(volumes.Where(v => v.FileSystem is null)));

            if (hasPools)
            {
                prompt.AddChoices(pools);
            }

            if (numbered.Count > 0)
            {
                prompt.AddChoices(addNumbered);
            }

            var chosen = console.Prompt(prompt.AddChoices(addDisk, back));

            if (chosen == pools)
            {
                WritePools(console, disks, volumes);
                continue;
            }

            if (chosen == addNumbered)
            {
                return (null, numbered);
            }

            if (chosen == addDisk)
            {
                if (AskImage(console, "Another disk of the set", paths) is { } added)
                {
                    return (null, [added]);
                }

                continue;
            }

            return chosen == back ? (null, null) : (chosen, null);
        }
    }

    /// <summary>The Storage Spaces pools of a set, one table each.</summary>
    private static void WritePools(IAnsiConsole console, DiskSet disks, IReadOnlyList<VolumeChoice> volumes) =>
        Guard(console, () =>
        {
            foreach (var found in disks.Pools)
            {
                console.Write(PoolDetails.Table(found, PoolDetails.Rows(disks, found, volumes, detail: true)));
            }
        });

    private static string NumberedList(IReadOnlyList<string> files) =>
        files.Count <= 3 ? string.Join(", ", files.Select(Path.GetFileName)) : $"{Path.GetFileName(files[0])} and {files.Count - 1} more";

    /// <summary>The first disk's file name, and how many more disks the set has.</summary>
    private static string SetName(IReadOnlyList<string> paths)
    {
        var name = Path.GetFileName(paths[0]) is { Length: > 0 } file ? file : paths[0];
        return paths.Count == 1 ? name : $"{name} and {paths.Count - 1} more disk(s)";
    }

    private static string VolumeNumber(VolumeChoice volume) => volume.Index == OpenedImage.WholeDisk ? "disk" : volume.Index.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    ///     The image path or device path (such as <c>\\.\PhysicalDrive1</c>) to open, or null to quit (or not to add one). Quotes around a pasted
    ///     path are removed. With <paramref name="set" />, a disk already in it is refused.
    /// </summary>
    private static string? AskImage(IAnsiConsole console, string title = "Disk image", IReadOnlyList<string>? set = null)
    {
        var answer = console.Prompt(new TextPrompt<string>(
                                        $@"{title} ([grey]VHDX, VHD, VMDK, VDI, raw[/]) or device ([grey]\\.\PhysicalDriveN, \\.\X:[/]; empty to {(set is null ? "quit" : "go back")}):")
                                    .AllowEmpty()
                                    .Validate(text =>
                                    {
                                        var path = text.Trim().Trim('"');

                                        if (path.Length != 0 && set is not null
                                            && set.Any(p => string.Equals(ImageSettings.FullPath(p), ImageSettings.FullPath(path), StringComparison.OrdinalIgnoreCase)))
                                        {
                                            return ValidationResult.Error("[red]That disk is already in the set.[/]");
                                        }

                                        return path.Length == 0 || File.Exists(path) || DeviceDisk.IsDevicePath(path)
                                            ? ValidationResult.Success()
                                            : ValidationResult.Error("[red]No such file.[/]");
                                    }));

        var image = answer.Trim().Trim('"');
        return image.Length == 0 ? null : image;
    }

    /// <summary>The main menu of an open volume, until the user quits or picks another volume or image.</summary>
    private static MenuExit Menu(IAnsiConsole console, OpenedImage opened, IReadOnlyList<string> paths)
    {
        var hasPools = Guard(console, () => _ = opened.Disks.Pools) && opened.Disks.Pools.Count > 0;
        List<string> choices = [Browse, VolumeDetails];

        if (hasPools)
        {
            choices.Add(PoolSummary);
        }

        if (opened.ReFs is not null)
        {
            choices.AddRange([Validate, RedoLog]);
        }

        choices.AddRange([OtherVolume, OtherImage, Quit]);

        while (true)
        {
            var choice = console.Prompt(new SelectionPrompt<string>()
                                        .Title($"[bold]{Markup.Escape(SetName(paths))}[/]")
                                        .AddChoices(choices));

            switch (choice)
            {
                case Browse:
                    TreeBrowser? browser = null;

                    // A replay step opens the volume again on the same disks (whose volumes and pools are already read); its image leaves them open.
                    if (Guard(console, () => browser = new TreeBrowser(console, opened.FileSystem,
                            step => OpenedImage.Open(opened.Disks, new ImageOptions(opened.VolumeIndex, ReplayTransactions: step)))))
                    {
                        browser!.Run((fs, path, stream) => ExtractInteractively(console, fs, path, stream), action => Cancellable(console, action));
                    }

                    break;
                case VolumeDetails:
                    Guard(console, () => console.Write(Details.Table(Details.Volume(opened), SetName(paths))));
                    break;
                case PoolSummary:
                    Guard(console, () => WritePools(console, opened.Disks, opened.ListVolumes()));
                    break;
                case Validate:
                    var data = console.Confirm("Also read and verify all file data?");
                    Cancellable(console, token =>
                    {
                        var report = ValidateCommand.RunWithProgress(console, opened.ReFs!, data, token);
                        ValidateCommand.WriteTable(console, report, !data);
                    });

                    break;
                case RedoLog:
                    var log = new StringWriter();
                    Guard(console, () => LogCommand.Write(log, opened.ReFs!, false));
                    console.WriteLine(log.ToString().TrimEnd());
                    break;
                case OtherVolume:
                    return MenuExit.OtherVolume;
                case OtherImage:
                    return MenuExit.OtherImage;
                default:
                    return MenuExit.Quit;
            }
        }
    }

    /// <summary>Extracts a file or directory, or only one stream of a file (chosen with Tab in the browser) to "name_stream".</summary>
    private static void ExtractInteractively(IAnsiConsole console, DiscFileSystem fs, string path, StreamChoice? stream)
    {
        var destination = console.Prompt(new TextPrompt<string>(stream is null ? "Extract into folder:" : $"Extract stream '{Markup.Escape(stream.Name)}' into folder:")
            .DefaultValue(Path.Combine(Environment.CurrentDirectory, "discutils-extract")));

        destination = destination.Trim().Trim('"');

        var target = stream is not null ? Path.Combine(destination, Extraction.StreamFileName(path, stream.Name))
            : path.Length == 0 ? destination
            : Path.Combine(destination, Details.Name(path));

        var force = (File.Exists(target) || Directory.Exists(target)) && console.Confirm($"{Markup.Escape(target)} exists. Overwrite existing files?", false);

        Cancellable(console, token =>
        {
            var extraction = stream is null
                ? Extraction.Run(fs, path, destination, force, TextWriter.Null, console, token)
                : Extraction.RunStream(fs, path, stream.Name, stream.Length, stream.SnapshotTime?.UtcDateTime ?? fs.GetLastWriteTimeUtc(path), destination,
                    force, console, token);

            console.MarkupLine(extraction.Failures == 0 ? $"[green]{extraction.Summary}[/]" : $"[yellow]{extraction.Summary}[/]");
        });
    }

    /// <summary>Runs a long operation that Ctrl+C stops (back to the menu) instead of ending the program; read errors are shown.</summary>
    private static void Cancellable(IAnsiConsole console, Action<CancellationToken> action)
    {
        using var cancellation = new CancellationTokenSource();

        void Stop(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            cancellation.Cancel();
        }

        Console.CancelKeyPress += Stop;

        try
        {
            Guard(console, () => action(cancellation.Token));
        }
        catch (OperationCanceledException)
        {
            console.MarkupLine("[yellow]Cancelled.[/]");
        }
        finally
        {
            Console.CancelKeyPress -= Stop;
        }
    }

    private static bool Guard(IAnsiConsole console, Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception ex) when (ImageCommand<ImageSettings>.IsReadFailure(ex))
        {
            console.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
            return false;
        }
    }

    private enum MenuExit
    {
        Quit,
        OtherImage,
        OtherVolume
    }
}