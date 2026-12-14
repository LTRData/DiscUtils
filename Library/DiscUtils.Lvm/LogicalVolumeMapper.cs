using DiscUtils.Streams;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VolumeStatus = DiscUtils.LogicalVolumeStatus;

namespace DiscUtils.Lvm;

/// <summary>Resolves a volume group's names once and builds fresh, independently positioned views on open.</summary>
internal sealed class LogicalVolumeMapper
{
    private readonly ulong _extentSize;
    private readonly List<(PhysicalVolume Pv, StreamExtent Range)> _allocations = [];
    private readonly ILookup<string, PhysicalVolume> _devices;
    private readonly ILookup<string, MetadataPhysicalVolumeSection> _pvs;
    private readonly ILookup<string, MetadataLogicalVolumeSection> _lvs;

    internal LogicalVolumeMapper(MetadataVolumeGroupSection group, ILookup<string, PhysicalVolume> devices)
    {
        _extentSize = group.ExtentSize;
        _devices = devices;
        _pvs = (group.PhysicalVolumes ?? []).ToLookup(pv => pv.Name);
        _lvs = (group.LogicalVolumes ?? []).ToLookup(lv => lv.Name);
    }

    internal LogicalVolumeInfo Map(MetadataLogicalVolumeSection volume, bool conflicting)
    {
        var name = $"Linux LVM {volume.Name}";
        long length = 0;
        try
        {
            length = GetLength(volume);
            if (conflicting)
            {
                throw new IOException("Conflicting volume group metadata");
            }

            _allocations.Clear();
            var open = MapSegments(volume, component: false);
            CheckAllocations();
            return new LogicalVolumeInfo(volume.Identity, null, open, length, 0, VolumeStatus.Healthy, name);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or OverflowException)
        {
            // A failed LV must not prevent enumeration of independent siblings.
            var reason = ex.Message;
            var unsupported = ex is NotSupportedException;
            return new LogicalVolumeInfo(volume.Identity, null,
                () => throw (unsupported ? new NotSupportedException(reason) : new IOException(reason)),
                length, 0, VolumeStatus.Failed, $"{name} ({reason})");
        }
    }

    // No two parts of one supported LV may claim the same physical extent, even via different names.
    private void CheckAllocations()
    {
        foreach (var pv in _allocations.GroupBy(item => item.Pv))
        {
            long end = 0;
            foreach (var range in pv.Select(item => item.Range).OrderBy(range => range.Start))
            {
                if (range.Start < end)
                {
                    throw new IOException("Overlapping LVM physical extents");
                }

                end = range.Start + range.Length;
            }
        }
    }

    private long Bytes(ulong count) => checked((long)(count * _extentSize * PhysicalVolume.SECTOR_SIZE));

    private long GetLength(MetadataLogicalVolumeSection volume)
    {
        if (_extentSize == 0 || volume.SegmentCount == 0 || volume.SegmentCount != (ulong)volume.Segments.Count)
        {
            throw new IOException("Invalid extent size or segment count");
        }

        ulong end = 0;
        foreach (var segment in volume.Segments)
        {
            if (segment.InvalidReason != null || segment.StartExtent != end || segment.ExtentCount == 0)
            {
                throw new IOException(segment.InvalidReason ?? "Empty or non-contiguous LVM segment");
            }

            end = checked(end + segment.ExtentCount);
        }

        return Bytes(end);
    }

    private SparseStreamOpenDelegate MapSegments(MetadataLogicalVolumeSection volume, bool component)
    {
        if ((volume.Status & LogicalVolumeStatus.Read) == 0 ||
            (volume.Status & LogicalVolumeStatus.Unsupported) != 0 || volume.UnsupportedParameter != null)
        {
            throw new NotSupportedException($"Unsupported properties or state of LV '{volume.Name}'");
        }

        var segments = new List<SparseStreamOpenDelegate>();
        var readOnly = component || (volume.Status & LogicalVolumeStatus.Write) == 0;
        foreach (var segment in volume.Segments)
        {
            if (segment.UnsupportedParameter != null)
            {
                throw new NotSupportedException($"Unsupported LVM segment type or parameter '{segment.UnsupportedParameter}'");
            }

            if (segment.Type == SegmentType.Striped)
            {
                segments.Add(MapStripes(segment));
                readOnly |= segment.StripeCount != 1;
            }
            else if (!component && segment.Type == SegmentType.Raid0)
            {
                segments.Add(MapRaid0(segment));
                readOnly = true;
            }
            else if (!component && segment.Type == SegmentType.Raid1)
            {
                segments.Add(MapRaid1(segment));
                readOnly = true;
            }
            else
            {
                throw new NotSupportedException($"Unsupported LVM segment type '{segment.Type}'");
            }
        }

        return () =>
        {
            var stream = Compose(segments, 0);
            return readOnly ? SparseStream.ReadOnly(stream, Ownership.Dispose) : stream;
        };
    }

    private SparseStreamOpenDelegate MapPhysical(MetadataStripe stripe, ulong count)
    {
        var metadata = Resolve(_pvs, stripe.PhysicalVolumeName);
        var pv = Resolve(_devices, metadata.Id);
        if (pv.PvHeader.DiskAreas.Count != 1)
        {
            throw new NotSupportedException("Expected one LVM physical data area");
        }

        var area = pv.PvHeader.DiskAreas[0];
        var relative = Bytes(stripe.StartExtentNumber);
        var length = Bytes(count);
        var start = checked((long)area.Offset + relative);
        var end = checked(start + length);
        if (area.Offset != checked(metadata.PeStart * PhysicalVolume.SECTOR_SIZE) ||
            checked(stripe.StartExtentNumber + count) > metadata.PeCount ||
            (area.Length != 0 && (ulong)(relative + length) > area.Length) ||
            (ulong)end > pv.PvHeader.DeviceSize || end > pv.Length)
        {
            throw new IOException("Stripe outside LVM physical data area");
        }

        _allocations.Add((pv, new StreamExtent(start, length)));
        return () => pv.OpenRange(start, length);
    }

    private SparseStreamOpenDelegate MapStripes(MetadataSegmentSection segment)
    {
        if (segment.Stripes == null || segment.StripeCount != (ulong)segment.Stripes.Length ||
            segment.Raid0Lvs != null || segment.Raids != null || segment.DeviceCount != 0 || segment.RegionSize != 0)
        {
            throw new IOException("Invalid LVM stripe list");
        }

        if (segment.StripeCount == 1)
        {
            return MapPhysical(segment.Stripes[0], segment.ExtentCount);
        }

        var chunk = StripeBytes(segment);
        var members = segment.Stripes.Select(s => MapPhysical(s, segment.ExtentCount / segment.StripeCount)).ToArray();
        return () => Compose(members, chunk);
    }

    private SparseStreamOpenDelegate MapRaid0(MetadataSegmentSection segment)
    {
        var names = segment.Raid0Lvs;
        if (names == null || segment.StripeCount > 253 || segment.StripeCount != (ulong)names.Length ||
            names.Distinct().Count() != names.Length ||
            segment.Stripes != null || segment.DeviceCount != 0 || segment.Raids != null || segment.RegionSize != 0)
        {
            throw new IOException("Invalid LVM RAID0 image list");
        }

        var chunk = StripeBytes(segment);
        var length = Bytes(segment.ExtentCount / segment.StripeCount);
        var members = names.Select(name => MapComponent(name, length)).ToArray();
        return () => Compose(members, chunk);
    }

    private SparseStreamOpenDelegate MapRaid1(MetadataSegmentSection segment)
    {
        var names = segment.Raids;
        if (names == null || segment.DeviceCount is < 2 or > 253 || (ulong)names.Length != 2 * segment.DeviceCount ||
            names.Distinct().Count() != names.Length || segment.Stripes != null || segment.StripeCount != 0 ||
            segment.Raid0Lvs != null || segment.StripeSize != 0)
        {
            throw new IOException("Invalid LVM RAID1 component pairs");
        }

        var length = Bytes(segment.ExtentCount);
        var count = (int)segment.DeviceCount;
        SparseStreamOpenDelegate first = null;
        ulong generation = 0;
        for (var i = 0; i < count; i++)
        {
            // The "raids" list alternates metadata and data LV references in array order.
            var openMetadata = MapComponent(names[2 * i], null);
            var image = MapComponent(names[2 * i + 1], length);
            first ??= image;
            using var metadata = openMetadata();
            var events = Raid1Metadata.ReadCleanGeneration(metadata, i, count,
                (ulong)length / PhysicalVolume.SECTOR_SIZE, segment.RegionSize);
            if (i != 0 && generation != events)
            {
                throw new IOException("RAID1 members have different event generations");
            }

            generation = events;
        }

        // Only after every member is accounted for and clean can we read from the first image.
        return first;
    }

    private long StripeBytes(MetadataSegmentSection segment)
    {
        if (segment.StripeCount < 2 || segment.ExtentCount % segment.StripeCount != 0 ||
            segment.StripeSize == 0 || (segment.StripeSize & (segment.StripeSize - 1)) != 0 ||
            _extentSize % segment.StripeSize != 0)
        {
            throw new IOException("Invalid LVM stripe geometry");
        }

        return checked((long)segment.StripeSize * PhysicalVolume.SECTOR_SIZE);
    }

    private SparseStreamOpenDelegate MapComponent(string name, long? length)
    {
        var component = Resolve(_lvs, name);
        var actualLength = GetLength(component);
        if ((component.Status & LogicalVolumeStatus.Visible) != 0 || (length.HasValue && actualLength != length))
        {
            throw new IOException($"Invalid LVM RAID component '{name}'");
        }

        // Only PV-backed component segments are supported. This also excludes recursive LV graphs.
        return MapSegments(component, component: true);
    }

    private static T Resolve<T>(ILookup<string, T> lookup, string name)
    {
        var matches = lookup[name];
        if (matches.Count() != 1)
        {
            throw new IOException($"Missing or ambiguous LVM reference '{name}'");
        }

        return matches.First();
    }

    private static SparseStream Compose(IEnumerable<SparseStreamOpenDelegate> openers, long stripeBytes)
    {
        var streams = new List<SparseStream>();
        try
        {
            foreach (var open in openers)
            {
                var stream = open();
                streams.Add(stripeBytes == 0 ? stream : SparseStream.ReadOnly(stream, Ownership.Dispose));
            }

            return stripeBytes == 0
                ? new ConcatStream(Ownership.Dispose, streams)
                : new StripedStream(stripeBytes, Ownership.Dispose, streams);
        }
        catch
        {
            foreach (var stream in streams)
            {
                stream.Dispose();
            }

            throw;
        }
    }
}
