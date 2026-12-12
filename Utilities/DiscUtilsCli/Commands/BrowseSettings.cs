using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;

namespace DiscUtilsCli.Commands;

/// <summary>The options of <c>browse</c>: a disk image and the other disks of its set.</summary>
internal sealed class BrowseSettings : CommandSettings
{
    [CommandArgument(0, "<image>")]
    [Description(@"Disk image (VHDX, VHD, VMDK, VDI, raw) or Windows device (\\.\PhysicalDriveN, \\.\X:); no wildcard")]
    public string Image { get; init; } = "";

    [CommandOption("--disk <path>")]
    [Description(
        "Another disk of the same set, opened together with <image> (repeat for more): Storage Spaces pools, dynamic disks and LVM need every disk. More disks can also be added from the volume list")]
    public string[] Disks { get; init; } = [];

    public override ValidationResult Validate()
    {
        if (ImageCommand<ImageSettings>.HasWildcard(Image))
        {
            return ValidationResult.Error("browse opens one disk set: give the image by name, not a pattern.");
        }

        return Disks.Length == 0 ? ValidationResult.Success() : ImageSettings.ValidateDisks(Image, Disks);
    }
}
