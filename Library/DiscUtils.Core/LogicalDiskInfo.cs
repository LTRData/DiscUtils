using System;
using System.IO;

namespace DiscUtils;

/// <summary>Describes a complete virtual disk reconstructed from one or more member disks.</summary>
/// <remarks>
/// Discovery leaves the disk unopened. Keep the original members open while using the descriptor
/// and any disks it opens. The provider determines the disk's geometry, content and access mode.
/// </remarks>
public sealed class LogicalDiskInfo
{
    private readonly Func<VirtualDisk>? _opener;

    /// <summary>Describes a disk mapped by a logical disk provider.</summary>
    /// <param name="identity">Stable, provider-qualified identity, independent of member order.</param>
    /// <param name="name">Optional display name, which need not be unique.</param>
    /// <param name="typeAsString">Provider-specific disk type or layout.</param>
    /// <param name="capacity">Logical capacity in bytes.</param>
    /// <param name="status">Availability with the supplied members.</param>
    /// <param name="opener">Creates a fresh disk without taking ownership of the members.
    /// May be <see langword="null"/> for a failed disk.</param>
    /// <param name="description">Optional provider diagnostics, such as a missing member.</param>
    public LogicalDiskInfo(string identity, string? name, string typeAsString, long capacity,
        LogicalDiskStatus status, Func<VirtualDisk>? opener, string? description = null)
    {
        if (string.IsNullOrWhiteSpace(identity))
        {
            throw new ArgumentException("A disk identity is required.", nameof(identity));
        }

        if (string.IsNullOrWhiteSpace(typeAsString))
        {
            throw new ArgumentException("A disk type is required.", nameof(typeAsString));
        }

        if (capacity < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }

        if (status is < LogicalDiskStatus.Healthy or > LogicalDiskStatus.Failed)
        {
            throw new ArgumentOutOfRangeException(nameof(status));
        }

        if (opener is null && status != LogicalDiskStatus.Failed)
        {
            throw new ArgumentNullException(nameof(opener));
        }

        Identity = identity;
        Name = name;
        TypeAsString = typeAsString;
        Capacity = capacity;
        Status = status;
        _opener = opener;
        Description = description;
    }

    /// <summary>Gets the stable, case-sensitive disk identity supplied by the provider.</summary>
    public string Identity { get; }

    /// <summary>Gets the optional display name.</summary>
    public string? Name { get; }

    /// <summary>Gets the provider-specific disk type or layout.</summary>
    public string TypeAsString { get; }

    /// <summary>Gets the logical capacity in bytes.</summary>
    public long Capacity { get; }

    /// <summary>Gets the disk's availability at discovery time.</summary>
    public LogicalDiskStatus Status { get; }

    /// <summary>Gets optional provider diagnostics about the disk or its members.</summary>
    public string? Description { get; }

    /// <summary>Opens a new, independently disposable view of this disk.</summary>
    /// <returns>A disk owned by the caller. Dispose it before closing the original members.</returns>
    /// <exception cref="IOException">The disk was unavailable during discovery or cannot be opened.</exception>
    /// <exception cref="InvalidDataException">The opened disk has a different capacity.</exception>
    public VirtualDisk OpenDisk()
    {
        if (Status == LogicalDiskStatus.Failed || _opener is null)
        {
            throw new IOException(Description ?? $"Logical disk '{Identity}' is unavailable.");
        }

        var disk = _opener() ?? throw new IOException($"The provider did not open logical disk '{Identity}'.");
        try
        {
            if (disk.Capacity != Capacity)
            {
                throw new InvalidDataException($"The capacity of logical disk '{Identity}' differs from its description.");
            }

            return disk;
        }
        catch
        {
            disk.Dispose();
            throw;
        }
    }
}
