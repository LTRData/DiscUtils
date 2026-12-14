//
// Copyright (c) 2008-2011, Kenneth Bell
//
// Permission is hereby granted, free of charge, to any person obtaining a
// copy of this software and associated documentation files (the "Software"),
// to deal in the Software without restriction, including without limitation
// the rights to use, copy, modify, merge, publish, distribute, sublicense,
// and/or sell copies of the Software, and to permit persons to whom the
// Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.
//

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using DiscUtils.Internal;
using DiscUtils.Raw;
using DiscUtils.Streams;

namespace DiscUtils;

/// <summary>
/// VolumeManager interprets partitions and other on-disk structures (possibly combining multiple disks).
/// </summary>
/// <remarks>
/// <para>Although file systems commonly are placed directly within partitions on a disk, in some
/// cases a logical volume manager / logical disk manager may be used, to combine disk regions in multiple
/// ways for data redundancy or other purposes.</para>
/// </remarks>
public sealed class VolumeManager
    : MarshalByRefObject
{
    private readonly List<VirtualDisk> _disks;
    private bool _needScan;

    private Dictionary<string, PhysicalVolumeInfo> _physicalVolumes;
    private Dictionary<string, LogicalVolumeInfo> _logicalVolumes;
    private Dictionary<string, LogicalDiskInfo>? _logicalDisks;
    private IReadOnlyList<VirtualDisk>? _memberSnapshot;

    // A provider can key shared discovery by this snapshot without confusing managers or
    // changing the input captured by an earlier disk opener when another member is added.
    private IReadOnlyList<VirtualDisk> MemberSnapshot => _memberSnapshot ??= Array.AsReadOnly(_disks.ToArray());

    /// <summary>
    /// Initializes a new instance of the VolumeManager class.
    /// </summary>
    public VolumeManager()
    {
        _disks = [];
        _physicalVolumes = [];
        _logicalVolumes = [];
    }

    /// <summary>
    /// Initializes a new instance of the VolumeManager class.
    /// </summary>
    /// <param name="initialDisk">The initial disk to add.</param>
    public VolumeManager(VirtualDisk initialDisk)
        : this()
    {
        AddDisk(initialDisk);
    }

    /// <summary>
    /// Initializes a new instance of the VolumeManager class.
    /// </summary>
    /// <param name="initialDiskContent">Content of the initial disk to add.</param>
    public VolumeManager(Stream initialDiskContent)
        : this()
    {
        AddDisk(initialDiskContent);
    }

    private static readonly ConcurrentBag<LogicalVolumeFactory> LogicalVolumeFactories = new();

    /// <summary>Registers a logical-volume factory without assembly scanning.</summary>
    /// <param name="factory">The factory to append. Enumeration order is unspecified.</param>
    /// <remarks>Factories implementing <see cref="ILogicalDiskProvider"/> also participate in
    /// <see cref="GetLogicalDisks"/>. Register factories before querying a manager.</remarks>
    public static void RegisterLogicalVolumeFactory(LogicalVolumeFactory factory)
    {
        if (factory == null) throw new ArgumentNullException(nameof(factory));
        LogicalVolumeFactories.Add(factory);
    }

#if NET5_0_OR_GREATER
    [RequiresUnreferencedCode("Assembly discovery requires untrimmed factory types and constructors.")]
#endif
    private static IEnumerable<LogicalVolumeFactory> GetLogicalVolumeFactories(Assembly assembly)
    {
        foreach (var type in assembly.GetTypes())
        {
            foreach (var attr in type.GetCustomAttributes<LogicalVolumeFactoryAttribute>(false))
            {
                var factory = (LogicalVolumeFactory)Activator.CreateInstance(type)!;
                yield return factory;
            }
        }
    }

    /// <summary>
    /// Register new LogicalVolumeFactories detected in an assembly
    /// </summary>
    /// <param name="assembly">The assembly to inspect</param>
#if NET5_0_OR_GREATER
    [RequiresUnreferencedCode("Assembly discovery requires untrimmed factory types and constructors. Register a factory instance instead.")]
#endif
    public static void RegisterLogicalVolumeFactory(Assembly assembly)
    {
        if (assembly == null) throw new ArgumentNullException(nameof(assembly));
        if (Setup.SetupHelper.IsAssemblyRegistered(assembly)) return;

        foreach (var factory in GetLogicalVolumeFactories(assembly))
        {
            RegisterLogicalVolumeFactory(factory);
        }
    }

    /// <summary>
    /// Gets the physical volumes held on a disk.
    /// </summary>
    /// <param name="diskContent">The contents of the disk to inspect.</param>
    /// <returns>An array of volumes.</returns>
    /// <remarks>
    /// <para>By preference, use the form of this method that takes a disk parameter.</para>
    /// <para>If the disk isn't partitioned, this method returns the entire disk contents
    /// as a single volume.</para>
    /// </remarks>
    public static PhysicalVolumeInfo[] GetPhysicalVolumes(Stream diskContent)
    {
        return GetPhysicalVolumes(new Disk(diskContent, Ownership.None));
    }

    /// <summary>
    /// Gets the physical volumes held on a disk.
    /// </summary>
    /// <param name="disk">The disk to inspect.</param>
    /// <returns>An array of volumes.</returns>
    /// <remarks>If the disk isn't partitioned, this method returns the entire disk contents
    /// as a single volume.</remarks>
    public static PhysicalVolumeInfo[] GetPhysicalVolumes(VirtualDisk disk)
    {
        return new VolumeManager(disk).GetPhysicalVolumes();
    }

    /// <summary>
    /// Adds a disk to the volume manager.
    /// </summary>
    /// <param name="disk">The disk to add.</param>
    /// <returns>The GUID the volume manager will use to identify the disk.</returns>
    public string AddDisk(VirtualDisk disk)
    {
        _needScan = true;
        _logicalDisks = null;
        _memberSnapshot = null;
        var ordinal = _disks.Count;
        _disks.Add(disk);
        return GetDiskId(ordinal);
    }

    /// <summary>
    /// Adds a disk to the volume manager.
    /// </summary>
    /// <param name="content">The contents of the disk to add.</param>
    /// <returns>The GUID the volume manager will use to identify the disk.</returns>
    public string AddDisk(Stream content)
    {
        return AddDisk(new Disk(content, Ownership.None));
    }

    /// <summary>
    /// Gets the physical volumes from all disks added to this volume manager.
    /// </summary>
    /// <returns>An array of physical volumes.</returns>
    public PhysicalVolumeInfo[] GetPhysicalVolumes()
    {
        if (_needScan)
        {
            Scan();
        }

        return _physicalVolumes.Values.ToArray();
    }

    /// <summary>
    /// Gets the logical volumes from all disks added to this volume manager.
    /// </summary>
    /// <returns>An array of logical volumes.</returns>
    public LogicalVolumeInfo[] GetLogicalVolumes()
    {
        if (_needScan)
        {
            Scan();
        }

        return _logicalVolumes.Values.ToArray();
    }

    /// <summary>Discovers complete logical disks reconstructed by registered providers.</summary>
    /// <returns>A snapshot of disk descriptors, including unavailable disks reported by providers.
    /// Ordinary member disks and logical volumes are excluded. Ordering is unspecified.</returns>
    /// <remarks>
    /// This operation is independent of partition and volume discovery. It does not open the
    /// reconstructed disks. Successful discovery is cached until the next call to either
    /// <c>AddDisk</c> overload. A failed scan is retried on the next query.
    /// The caller retains ownership of the members and must keep them open while using the results.
    /// Serialize access to this manager and coordinate access to shared member streams.
    /// </remarks>
    /// <exception cref="InvalidDataException">A provider returned a missing or incorrectly keyed descriptor.</exception>
    /// <exception cref="ArgumentException">Multiple providers reported the same disk identity.</exception>
    public LogicalDiskInfo[] GetLogicalDisks()
    {
        if (_disks.Count == 0)
        {
            return [];
        }

        _logicalDisks ??= ScanForLogicalDisks();
        return _logicalDisks.Values.ToArray();
    }

    /// <summary>
    /// Gets a particular volume, based on it's identity.
    /// </summary>
    /// <param name="identity">The volume's identity.</param>
    /// <returns>The volume information for the volume, or returns <c>null</c>.</returns>
    public VolumeInfo? GetVolume(string identity)
    {
        if (_needScan)
        {
            Scan();
        }

        if (_physicalVolumes.TryGetValue(identity, out var pvi))
        {
            return pvi;
        }

        if (_logicalVolumes.TryGetValue(identity, out var lvi))
        {
            return lvi;
        }

        return null;
    }

    private static void MapPhysicalVolume(PhysicalVolumeInfo physicalVol, Dictionary<string, LogicalVolumeInfo> result)
    {
        var lvi = new LogicalVolumeInfo(
            physicalVol.PartitionIdentity,
            physicalVol,
            physicalVol.Open,
            physicalVol.Length,
            physicalVol.BiosType,
            LogicalVolumeStatus.Healthy,
            physicalVol.Partition?.TypeAsString);

        result.Add(lvi.Identity, lvi);
    }

    /// <summary>
    /// Scans all of the disks for their physical and logical volumes.
    /// </summary>
    private void Scan()
    {
        var newPhysicalVolumes = ScanForPhysicalVolumes();
        var newLogicalVolumes = ScanForLogicalVolumes(newPhysicalVolumes.Values);

        _physicalVolumes = newPhysicalVolumes;
        _logicalVolumes = newLogicalVolumes;

        _needScan = false;
    }

    private Dictionary<string, LogicalDiskInfo> ScanForLogicalDisks()
    {
        Core.Formats.Register();
        var result = new Dictionary<string, LogicalDiskInfo>(StringComparer.Ordinal);
        foreach (var factory in LogicalVolumeFactories)
        {
            if (factory is not ILogicalDiskProvider provider)
            {
                continue;
            }

            // Isolate each provider so it cannot overwrite another provider's identity.
            var mapped = new Dictionary<string, LogicalDiskInfo>(StringComparer.Ordinal);
            provider.MapLogicalDisks(MemberSnapshot, mapped);
            foreach (var entry in mapped)
            {
                if (entry.Value is null || entry.Key != entry.Value.Identity)
                {
                    throw new InvalidDataException("A logical disk mapping must be keyed by its disk identity.");
                }

                result.Add(entry.Key, entry.Value);
            }
        }

        return result;
    }

    private Dictionary<string, LogicalVolumeInfo> ScanForLogicalVolumes(IEnumerable<PhysicalVolumeInfo> physicalVols)
    {
        Core.Formats.Register();
        var result = new Dictionary<string, LogicalVolumeInfo>();

        foreach (var pvi in physicalVols)
        {
            var handled = false;

            foreach (var volFactory in LogicalVolumeFactories)
            {
                if (volFactory.HandlesPhysicalVolume(pvi))
                {
                    handled = true;
                    break;
                }
            }

            if (!handled)
            {
                MapPhysicalVolume(pvi, result);
            }
        }

        foreach (var volFactory in LogicalVolumeFactories)
        {
            volFactory.MapDisks(volFactory is ILogicalDiskProvider ? MemberSnapshot : _disks, result);
        }

        return result;
    }

    private Dictionary<string, PhysicalVolumeInfo> ScanForPhysicalVolumes()
    {
        var result = new Dictionary<string, PhysicalVolumeInfo>();

        // First scan physical volumes
        for (var i = 0; i < _disks.Count; ++i)
        {
            var disk = _disks[i];
            var diskId = GetDiskId(i);

            if (disk.IsPartitioned)
            {
                foreach (var part in disk.Partitions.Partitions)
                {
                    var pvi = new PhysicalVolumeInfo(diskId, disk, part);
                    result.Add(pvi.Identity, pvi);
                }
            }
            else
            {
                var pvi = new PhysicalVolumeInfo(diskId, disk);
                result.Add(pvi.Identity, pvi);
            }
        }

        return result;
    }

    private string GetDiskId(int ordinal)
    {
        var disk = _disks[ordinal];
        if (disk.IsPartitioned)
        {
            var guid = disk.Partitions.DiskGuid;
            if (guid != Guid.Empty)
            {
                return $"DG{guid:B}";
            }
        }

        var sig = disk.Signature;
        if (sig != 0)
        {
            return $"DS{sig:X8}";
        }

        return $"DO{ordinal}";
    }
}
