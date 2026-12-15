using System.ComponentModel;
using DiscUtils.Windows;
using Spectre.Console;
using Spectre.Console.Cli;

namespace DiscUtilsCli.Commands;

/// <summary>The options every command that opens an image shares.</summary>
internal class ImageSettings : CommandSettings
{
    [CommandArgument(0, "<image>")]
    [Description(
        @"Disk image (VHDX, VHD, VMDK, VDI, raw) or Windows device (\\.\PhysicalDriveN, \\.\X:, \\?\Volume{...}; needs administrator rights). An image file name may hold * and ? to run on every match.")]
    public string Image { get; init; } = "";

    [CommandOption("--disk <path>")]
    [Description(
        "Another disk of the same set, read together with <image> (repeat for more): volumes that span disks (dynamic disks, LVM) need every disk. Volumes are numbered across all disks. Not with a wildcard image")]
    public string[] Disks { get; init; } = [];

    [CommandOption("--volume <n>")]
    [Description(
        "Index of the volume to open, as 'info' lists them (default: the first volume with a file system). The partitions of every disk come first, in disk order, then the volumes built from several partitions (dynamic disks, LVM, Storage Spaces spaces); the partitions a pool or dynamic disk group is made of are not numbered")]
    public int? Volume { get; init; }

    [CommandOption("--no-verify")]
    [Description("ReFS: skip metadata and data checksum verification")]
    public bool NoVerify { get; init; }

    [CommandOption("--replay")]
    [Description("ReFS, experimental: also apply the redo log records written after the last checkpoint (dirty volumes)")]
    public bool Replay { get; init; }

    public ImageOptions Options => new ImageOptions(Volume, NoVerify, Replay);

    /// <summary>The disks to open for <paramref name="image" /> (the image argument, or one wildcard match): the image, then every <c>--disk</c>.</summary>
    public IReadOnlyList<string> DiskPaths(string image) => [image, .. Disks];

    public override ValidationResult Validate()
    {
        if (Volume is < 0)
        {
            return ValidationResult.Error("--volume takes a number from 0.");
        }

        return Disks.Length == 0 ? ValidationResult.Success() : ValidateDisks(Image, Disks);
    }

    /// <summary>The checks of <c>--disk</c>: not with a wildcard image, no pattern, and no disk given twice.</summary>
    internal static ValidationResult ValidateDisks(string image, IReadOnlyList<string> disks)
    {
        if (ImageCommand<ImageSettings>.HasWildcard(image))
        {
            return ValidationResult.Error("--disk cannot be used with a wildcard image: give every disk of the set by name.");
        }

        if (disks.FirstOrDefault(ImageCommand<ImageSettings>.HasWildcard) is { } pattern)
        {
            return ValidationResult.Error($"--disk takes one disk, not a pattern: '{pattern}'.");
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in (IEnumerable<string>)[image, .. disks])
        {
            if (!seen.Add(FullPath(path)))
            {
                return ValidationResult.Error($"'{path}' is given more than once.");
            }
        }

        return ValidationResult.Success();
    }

    /// <summary>A path to compare: a file's full path; a device path, a URI or a path that does not parse is compared as given.</summary>
    internal static string FullPath(string path)
    {
        if (DeviceDisk.IsDevicePath(path) || Uri.TryCreate(path, UriKind.Absolute, out var uri) && !uri.IsFile)
        {
            return path;
        }

        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }
}
