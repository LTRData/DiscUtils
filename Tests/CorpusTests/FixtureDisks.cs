using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.Streams;

namespace CorpusTests;

/// <summary>The disks of a fixture, opened read-only. Each is the bare volume, except where the partition table is what the set is about.</summary>
public sealed class FixtureDisks : IDisposable
{
    private readonly List<(string Role, VirtualDisk Disk)> _disks = [];

    /// <summary>All disks in the manifest's order: the one of role image first, then the others.</summary>
    public IReadOnlyList<VirtualDisk> All => [.. _disks.Select(d => d.Disk)];

    /// <summary>The disk to open.</summary>
    public VirtualDisk Image => Of("image").Single();

    /// <summary>The disks of a role: image, journal, volume, realtime, log or pv.</summary>
    public IReadOnlyList<VirtualDisk> Of(string role) => [.. _disks.Where(d => d.Role == role).Select(d => d.Disk)];

    /// <summary>Opens the images of a fixture.</summary>
    /// <exception cref="AggregateException">Opening failed and cleanup also failed. The opening error comes first.</exception>
    public static FixtureDisks Open(Fixture fixture) => Open(fixture.Images, fixture.Set.OpenFile);

    internal static FixtureDisks Open(IReadOnlyList<FixtureImage> images, Func<string, Stream> openFile)
    {
        var disks = new FixtureDisks();
        IDisposable? pending = null;
        try
        {
            foreach (var image in images)
            {
                // Keep the stream until construction succeeds, then the owning disk until registration succeeds.
                var stream = openFile(image.File);
                pending = stream;
                var disk = new DiscUtils.Vhdx.Disk(stream, Ownership.Dispose);
                pending = disk;
                disks._disks.Add((image.Role, disk));
                pending = null;
            }

            return disks;
        }
        catch (Exception openingError)
        {
            List<Exception>? errors = null;
            void Close(IDisposable owner)
            {
                try
                {
                    owner.Dispose();
                }
                catch (Exception closeError)
                {
                    errors ??= [openingError];
                    errors.Add(closeError);
                }
            }

            if (pending is not null)
            {
                Close(pending);
            }

            foreach (var (_, disk) in disks._disks)
            {
                Close(disk);
            }

            if (errors is not null)
            {
                throw new AggregateException(errors);
            }

            throw;
        }
    }

    /// <summary>Closes the disks.</summary>
    public void Dispose()
    {
        foreach (var (_, disk) in _disks)
        {
            disk.Dispose();
        }
    }
}
