using System.Globalization;
using DiscUtils;
using DiscUtils.StorageSpaces;
using DiscUtils.StorageSpaces.Enums;
using Spectre.Console;

namespace DiscUtilsCli;

/// <summary>
///     The Storage Spaces pools of a <see cref="DiskSet" /> for <c>info</c> and the interactive menu: one block of label and value rows per pool
///     found, opened or not (a pool that does not open shows why). Plain rows by default; <c>--detail</c> adds the drives, sector sizes,
///     record versions and each space's layout, allocation, tiers, journal and write-back cache.
/// </summary>
internal static class PoolDetails
{
    /// <summary>The label width of the rows (as <c>info</c>'s file system rows).</summary>
    public const int Width = 12;

    /// <summary>"space 'Name' of pool 'Name'": how a volume list names the space a volume is on.</summary>
    public static string SpaceLabel(StorageSpacesPool pool, StorageSpace space) => $"space '{space.Name}' of pool '{pool.Name}'";

    /// <summary>The space label (<see cref="SpaceLabel" />) of every volume a pool's space gives, by volume identity.</summary>
    public static Dictionary<string, string> SpaceLabels(DiskSet disks)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var found in disks.Pools)
        {
            if (!found.TryGetPool(out var pool))
            {
                continue;
            }

            foreach (var space in pool.Spaces)
            {
                foreach (var identity in space.GetVolumeIdentities())
                {
                    // The volume manager keeps the first volume with an identity; so does this.
                    if (!labels.ContainsKey(identity))
                    {
                        labels.Add(identity, SpaceLabel(pool, space));
                    }
                }
            }
        }

        return labels;
    }

    /// <summary>The rows of one pool. <paramref name="volumes" /> (the set's volume list) gives the volume numbers of each space.</summary>
    public static List<(string Label, string Value)> Rows(DiskSet disks, StorageSpacesPoolDiscovery found, IReadOnlyList<VolumeChoice> volumes, bool detail)
    {
        var rows = new List<(string, string)>();

        if (!found.TryGetPool(out var pool))
        {
            rows.Add(("Pool", $"{found.PoolId} (not opened)"));
            rows.Add(("Members", $"{(found.MemberIndexes.Count == 1 ? "disk" : "disks")} {string.Join(", ", found.MemberIndexes)}"));
            rows.Add(("Error", found.Error?.Message ?? string.Empty));
            return rows;
        }

        var present = pool.DriveCount - pool.MissingDriveCount;
        rows.Add(("Pool", $"{pool.Name} ({pool.Id})"));
        rows.Add(("Drives", $"{pool.DriveCount} recorded, {present} present, {pool.MissingDriveCount} missing"));
        rows.Add(("Quorum", pool.IsQuorate
            ? $"yes ({pool.MetadataDrivesPresent} of {pool.MetadataDriveCount} metadata copies present)"
            : $"no ({pool.MetadataDrivesPresent} of {pool.MetadataDriveCount} metadata copies present; too few for Windows to bring the pool online without a witness; still read)"));

        if (detail)
        {
            rows.Add(("Sector size", $"{pool.LogicalSectorSize} logical, {pool.PhysicalSectorSize} physical"));
            rows.Add(("Metadata", $"pool record version {pool.RecordVersion}"
                                  + (pool.CompatibleVersion is { } compatible ? $", compatible version {compatible}" : string.Empty)));

            foreach (var drive in pool.Drives)
            {
                rows.Add(("Drive", DriveText(disks, drive)));
            }
        }

        foreach (var space in pool.Spaces)
        {
            var identities = new HashSet<string>(space.GetVolumeIdentities(), StringComparer.Ordinal);
            var numbers = volumes.Where(v => identities.Contains(v.Identity)).Select(v => v.Index.ToString(CultureInfo.InvariantCulture)).ToList();
            rows.Add(("Space", $"{space.Name} ({space.Id}): {space.Resiliency}, {Details.SizeWithBytes(space.Length)}, {StatusText(space.Status)}"
                               + ReasonText(space)
                               + (numbers.Count == 0 ? string.Empty : $", {(numbers.Count == 1 ? "volume" : "volumes")} {string.Join(", ", numbers)}")));

            if (detail)
            {
                rows.Add((string.Empty, SpaceLayoutText(space)));
            }
        }

        foreach (var failed in pool.FailedSpaces)
        {
            rows.Add(("Failed space", $"{failed.Name} ({failed.Id}): {failed.Error.Message}"));
        }

        return rows;
    }

    /// <summary>Writes every pool of the set (nothing when there is none): plain rows with a blank line after each, or a table per pool.</summary>
    public static void Write(CliContext cli, DiskSet disks, IReadOnlyList<VolumeChoice> volumes, bool detail)
    {
        foreach (var found in disks.Pools)
        {
            var rows = Rows(disks, found, volumes, detail);

            if (cli.Terminal is null)
            {
                Details.Write(cli, rows, Width);
                cli.Output.WriteLine();
            }
            else
            {
                cli.Render(terminal => terminal.Write(Table(found, rows)));
            }
        }
    }

    /// <summary>A pool's rows as a table, titled with the pool's name.</summary>
    public static Table Table(StorageSpacesPoolDiscovery found, IReadOnlyList<(string Label, string Value)> rows) =>
        Details.Table(rows, found.TryGetPool(out var pool) ? $"Storage Spaces pool {pool.Name}" : "Storage Spaces pool (not opened)");

    /// <summary>The status words the volume list uses.</summary>
    public static string StatusText(LogicalVolumeStatus status) =>
        status switch
        {
            LogicalVolumeStatus.Healthy => "healthy",
            LogicalVolumeStatus.FailedRedundancy => "redundancy failed",
            LogicalVolumeStatus.Failed => "failed",
            _ => status.ToString()
        };

    /// <summary>" (reasons)" after a space's status: its own copy faults, then those of its journal and cache; empty when it has none.</summary>
    private static string ReasonText(StorageSpace space)
    {
        var parts = new List<string>();

        if (space.CopyFaults != StorageSpaceCopyFaults.None)
        {
            parts.Add(FaultsText(space.CopyFaults));
        }

        if (space.OverlayCopyFaults != StorageSpaceCopyFaults.None)
        {
            parts.Add("journal or cache: " + FaultsText(space.OverlayCopyFaults));
        }

        return parts.Count == 0 ? string.Empty : $" ({string.Join("; ", parts)})";
    }

    /// <summary>The reasons copies are not read, in words.</summary>
    public static string FaultsText(StorageSpaceCopyFaults faults)
    {
        var words = new List<string>();
        Add(StorageSpaceCopyFaults.DriveMissing, "drive missing");
        Add(StorageSpaceCopyFaults.StaleExtent, "stale copies");
        Add(StorageSpaceCopyFaults.ColumnNotActive, "column copies not active");
        Add(StorageSpaceCopyFaults.DriveNotInPool, "extents on a drive the pool does not list");
        Add(StorageSpaceCopyFaults.OutsideDriveRegions, "extents outside their drive");
        Add(StorageSpaceCopyFaults.OverlayNotLoaded, "journal or cache not loaded");
        Add(StorageSpaceCopyFaults.CopyWithoutExtent, "copies without an extent");
        return string.Join(", ", words);

        void Add(StorageSpaceCopyFaults fault, string text)
        {
            if (faults.HasFlag(fault))
            {
                words.Add(text);
            }
        }
    }

    private static string DriveText(DiskSet disks, StorageSpacesDrive drive)
    {
        var index = drive.Disk is null ? -1 : disks.Disks.IndexOf(drive.Disk);
        var parts = new List<string>
        {
            index < 0 ? "missing" : $"disk {index}",
            $"usage {drive.Usage}"
        };

        if (drive.MediaType is { } media)
        {
            parts.Add($"media {media}");
        }

        if (drive.Size is { } size)
        {
            parts.Add(Details.SizeWithBytes(checked((long)size)));
        }

        if (drive.Model is { Length: > 0 } model)
        {
            parts.Add($"model {model.Trim()}");
        }

        if (drive.SerialNumber is { Length: > 0 } serial)
        {
            parts.Add($"serial {serial.Trim()}");
        }

        if (drive.HoldsMetadataCopy)
        {
            parts.Add("metadata copy");
        }

        parts.Add($"record version {drive.RecordVersion}");
        // Pools written by Windows usually leave the drive name empty.
        return (drive.Name.Length == 0 ? drive.Id.ToString() : $"{drive.Name} ({drive.Id})") + $": {string.Join(", ", parts)}";
    }

    private static string SpaceLayoutText(StorageSpace space)
    {
        var parts = new List<string>
        {
            $"{Plural(checked((int)space.Columns), "column")}",
            $"{Plural(checked((int)space.Copies), "copy", "copies")}",
            $"interleave {Details.Size(space.Interleave)}",
            space.Provisioning switch
            {
                ProvisioningType.Thin => "thin",
                ProvisioningType.Fixed => "fixed",
                _ => $"provisioning {space.Provisioning}"
            },
            $"allocated {Details.SizeWithBytes(space.AllocatedLength)}",
            $"record version {space.RecordVersion}"
        };

        if (space.Tiers.Count > 0)
        {
            parts.Add("tiers " + string.Join(", ", space.Tiers.Select(t => $"{t.Name} ({t.MediaType}, {Details.Size(checked((long)t.Length))})")));
        }

        AddOverlay(parts, "journal", space.Journal);
        AddOverlay(parts, "dirty-region table", space.DirtyRegions);
        AddOverlay(parts, "write-back cache", space.WriteBackCache,
            space.WriteBackCache is StorageSpaceOverlayState.Clean or StorageSpaceOverlayState.Dirty ? $" ({Plural(space.WriteBackCacheLines, "line")})" : string.Empty);
        return string.Join(", ", parts);
    }

    private static void AddOverlay(List<string> parts, string name, StorageSpaceOverlayState state, string suffix = "")
    {
        var text = state switch
        {
            StorageSpaceOverlayState.None => null,
            StorageSpaceOverlayState.Clean => "clean",
            StorageSpaceOverlayState.Dirty => "dirty",
            StorageSpaceOverlayState.NotLoaded => "present, not loaded",
            _ => state.ToString()
        };

        if (text is not null)
        {
            parts.Add($"{name} {text}{suffix}");
        }
    }

    private static string Plural(int count, string one, string? many = null) =>
        string.Format(CultureInfo.InvariantCulture, "{0} {1}", count, count == 1 ? one : many ?? one + "s");
}
