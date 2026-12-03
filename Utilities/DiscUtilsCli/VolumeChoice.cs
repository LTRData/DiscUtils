namespace DiscUtilsCli;

/// <summary>
///     A volume of an image: its index (or <see cref="OpenedImage.WholeDisk" />), place and size in bytes, type, and detected file system. With
///     several disks, <paramref name="Disk" /> is the index of the disk holding the volume, or "-" for a volume that is not one partition of one
///     disk (spanned, striped, LVM); null with one disk.
/// </summary>
internal sealed record VolumeChoice(int Index, string Identity, long Start, long Length, string Type, string? FileSystem, string? Disk = null);
