using System.Globalization;
using DiscUtils;
using DiscUtils.Partitions;
using DiscUtils.Streams;
using DiscUtilsCli.Commands;
using Spectre.Console;

namespace DiscUtilsCli;

/// <summary>
///     The disk level of <c>info --detail</c> and <c>info --extents</c>: each disk of a set (format, capacity, geometry, signature, partition
///     table), its partitions, the physical volumes and the extents a disk stores. What the old DiskDump and VolInfo tools showed, without the hex
///     dumps.
/// </summary>
internal static class DiskDetails
{
    public static void WriteDisks(CliContext cli, DiskSet disks)
    {
        for (var i = 0; i < disks.Disks.Count; i++)
        {
            var disk = disks.Disks[i];
            var title = string.Format(CultureInfo.InvariantCulture, "disk {0}: {1}", i, disks.Paths[i]);

            if (cli.Terminal is null)
            {
                cli.Output.WriteLine(title);
                Details.Write(cli, Disk(disk), 13);
                cli.Output.WriteLine();
                WritePartitionsPlain(cli, disk);
            }
            else
            {
                cli.Render(terminal =>
                {
                    terminal.Write(Details.Table(Disk(disk), title));

                    if (PartitionTable(disk) is { } table)
                    {
                        terminal.Write(table);
                    }
                });
            }
        }

        WritePhysicalVolumes(cli, disks);
    }

    /// <summary>The stored extents of every disk, as plain lines (also on a terminal: there can be many).</summary>
    public static void WriteExtents(CliContext cli, DiskSet disks)
    {
        cli.Output.Flush();

        for (var i = 0; i < disks.Disks.Count; i++)
        {
            List<StreamExtent> extents;

            try
            {
                extents = [.. disks.Disks[i].Content.Extents];
            }
            catch (Exception ex) when (ImageCommand<ImageSettings>.IsReadFailure(ex))
            {
                cli.Output.WriteLine(string.Format(CultureInfo.InvariantCulture, "Stored extents of disk {0}: unavailable: {1}", i, ex.Message));
                cli.Output.WriteLine();
                continue;
            }

            var stored = extents.Sum(e => e.Length);
            cli.Output.WriteLine(string.Format(CultureInfo.InvariantCulture, "Stored extents of disk {0}: {1} extent(s), {2} of {3}", i, extents.Count,
                Details.SizeWithBytes(stored), Details.SizeWithBytes(disks.Disks[i].Capacity)));

            foreach (var extent in extents)
            {
                cli.Output.WriteLine(string.Format(CultureInfo.InvariantCulture, "  {0:X16} - {1:X16}  {2}", extent.Start, extent.Start + extent.Length,
                    Details.Size(extent.Length)));
            }

            cli.Output.WriteLine();
        }
    }

    private static List<(string Label, string Value)> Disk(VirtualDisk disk)
    {
        var rows = new List<(string, string)>
        {
            ("Format", Try(() => disk.DiskTypeInfo is { } type ? string.IsNullOrEmpty(type.Variant) ? $"{type.Name}" : $"{type.Name} ({type.Variant})" : "unknown")),
            ("Class", Try(() => $"{disk.DiskClass}")),
            ("Capacity", Details.SizeWithBytes(disk.Capacity)),
            ("Sector size", disk.SectorSize.ToString(CultureInfo.InvariantCulture)),
            ("Geometry", Try(() => disk.Geometry?.ToString() ?? "unknown")),
            ("BIOS geometry", Try(() => $"{disk.BiosGeometry}")),
            ("Signature", Try(() => $"0x{disk.Signature:X8}"))
        };

        var table = Try(() => disk.Partitions, out var error);
        rows.Add(("Partitions", table switch
        {
            null when error is not null => $"unavailable: {error}",
            null => "none (no partition table)",
            GuidPartitionTable gpt => $"GPT, {gpt.Count} partition(s), disk GUID {gpt.DiskGuid}",
            BiosPartitionTable mbr => $"MBR, {mbr.Count} partition(s)",
            _ => $"{table.GetType().Name}, {table.Count} partition(s)"
        }));

        return rows;
    }

    private static List<PartitionInfo> Partitions(VirtualDisk disk) => Try(() => disk.Partitions, out _)?.Partitions.ToList() ?? [];

    private static void WritePartitionsPlain(CliContext cli, VirtualDisk disk)
    {
        var partitions = Partitions(disk);

        for (var i = 0; i < partitions.Count; i++)
        {
            var p = partitions[i];
            cli.Output.WriteLine(string.Format(CultureInfo.InvariantCulture, "  {0,-3} start {1,14} end {2,14} size {3,14}  {4,-24} {5}", i,
                p.FirstSector * disk.SectorSize, (p.LastSector + 1) * disk.SectorSize, p.SectorCount * disk.SectorSize, p.TypeAsString, Extra(p)));
        }

        if (partitions.Count > 0)
        {
            cli.Output.WriteLine();
        }
    }

    private static Table? PartitionTable(VirtualDisk disk)
    {
        var partitions = Partitions(disk);

        if (partitions.Count == 0)
        {
            return null;
        }

        var table = new Table().Border(TableBorder.Rounded).AddColumn("#").AddColumn(new TableColumn("Start").RightAligned())
                               .AddColumn(new TableColumn("End").RightAligned()).AddColumn(new TableColumn("Size").RightAligned())
                               .AddColumn("Type").AddColumn("Details");

        for (var i = 0; i < partitions.Count; i++)
        {
            var p = partitions[i];
            table.AddRow(new Text(i.ToString(CultureInfo.InvariantCulture)), new Text(Details.Size(p.FirstSector * disk.SectorSize)),
                new Text(Details.Size((p.LastSector + 1) * disk.SectorSize)), new Text(Details.Size(p.SectorCount * disk.SectorSize)), new Text(p.TypeAsString),
                new Markup($"[grey]{Markup.Escape(Extra(p))}[/]"));
        }

        return table;
    }

    /// <summary>What a partition table stores beyond place and type: the BIOS type byte, active flag and CHS addresses; the GPT name and GUIDs.</summary>
    private static string Extra(PartitionInfo partition) =>
        partition switch
        {
            BiosPartitionInfo bios => string.Format(CultureInfo.InvariantCulture, "bios 0x{0:X2}{1}  chs {2} - {3}", bios.BiosType, bios.IsActive ? " active" : string.Empty,
                bios.Start, bios.End),
            GuidPartitionInfo gpt => string.Format(CultureInfo.InvariantCulture, "name '{0}'  id {1}  type {2}  attributes 0x{3:X}", gpt.Name, gpt.Identity, gpt.GuidType,
                gpt.Attributes),
            _ => partition.BiosType == 0 ? string.Empty : string.Format(CultureInfo.InvariantCulture, "bios 0x{0:X2}", partition.BiosType)
        };

    private static void WritePhysicalVolumes(CliContext cli, DiskSet disks)
    {
        var volumes = disks.PhysicalVolumes;

        if (cli.Terminal is null)
        {
            cli.Output.WriteLine("Physical volumes:");

            foreach (var volume in volumes)
            {
                cli.Output.WriteLine(string.Format(CultureInfo.InvariantCulture, "  disk {0,-2} {1,-14} first sector {2,12} size {3,14}  {4}{5}",
                    disks.DiskOf(volume)?.ToString(CultureInfo.InvariantCulture) ?? "-", volume.VolumeType, volume.PhysicalStartSector, volume.Length,
                    volume.Identity, volume.PartitionIdentity == Guid.Empty ? string.Empty : $"  partition {volume.PartitionIdentity}"));
            }

            cli.Output.WriteLine();
            return;
        }

        var table = new Table().Border(TableBorder.Rounded).Title("[bold]Physical volumes[/]").AddColumn("Disk").AddColumn("Type")
                               .AddColumn(new TableColumn("First sector").RightAligned()).AddColumn(new TableColumn("Size").RightAligned()).AddColumn("Identity");

        foreach (var volume in volumes)
        {
            table.AddRow(new Text(disks.DiskOf(volume)?.ToString(CultureInfo.InvariantCulture) ?? "-"), new Text($"{volume.VolumeType}"),
                new Text(volume.PhysicalStartSector.ToString(CultureInfo.InvariantCulture)), new Text(Details.Size(volume.Length)),
                new Markup($"[grey]{Markup.Escape(volume.Identity)}[/]"));
        }

        cli.Render(terminal => terminal.Write(table));
    }

    private static string Try(Func<string> read)
    {
        var value = Try(read, out var error);
        return value ?? $"unavailable: {error}";
    }

    private static T? Try<T>(Func<T?> read, out string? error) where T : class
    {
        error = null;

        try
        {
            return read();
        }
        catch (Exception ex) when (ImageCommand<ImageSettings>.IsReadFailure(ex) || ex is InvalidOperationException)
        {
            error = ex.Message;
            return null;
        }
    }
}
