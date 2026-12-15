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
using System.IO;
using DiscUtils.Partitions;
using DiscUtils.Streams;
using DiscUtils.Streams.Compatibility;

namespace DiscUtils.Raw;

/// <summary>
/// Represents a single raw disk image file.
/// </summary>
public sealed class DiskImageFile : VirtualDiskLayer
{
    private readonly Ownership _ownsContent;

    /// <summary>
    /// Initializes a new instance of the DiskImageFile class.
    /// </summary>
    /// <param name="stream">The stream to interpret.</param>
    public DiskImageFile(Stream stream)
        : this(stream, Ownership.None) { }

    /// <summary>
    /// Initializes a new instance of the DiskImageFile class.
    /// </summary>
    /// <param name="stream">The stream to interpret.</param>
    /// <param name="ownsStream">Indicates if the new instance should control the lifetime of the stream.</param>
    /// <param name="geometry">The emulated geometry of the disk.</param>
    public DiskImageFile(Stream stream, Ownership ownsStream, Geometry? geometry = null)
    {
        if (stream is SparseStream sparseStream)
        {
            Content = sparseStream;
            _ownsContent = ownsStream;
        }
        else
        {
            Content = SparseStream.FromStream(stream, ownsStream);
            _ownsContent = Ownership.Dispose;
        }

        Geometry = NormalizeGeometry(geometry) ?? DetectGeometry(Content);
    }

    public override long Capacity => Content.Length;

    internal SparseStream Content { get; private set; }

    /// <summary>
    /// Gets the type of disk represented by this object.
    /// </summary>
    public VirtualDiskClass DiskType => DetectDiskType(Capacity);

    /// <summary>
    /// Gets the geometry of the file.
    /// </summary>
    public override Geometry Geometry { get; }

    /// <summary>
    /// Gets a value indicating if the layer only stores meaningful sectors.
    /// </summary>
    public override bool IsSparse => false;

    /// <summary>
    /// Gets a value indicating whether the file is a differencing disk.
    /// </summary>
    public override bool NeedsParent => false;

    public override FileLocator? RelativeFileLocator => null;

    /// <summary>
    /// Initializes a stream as a raw disk image.
    /// </summary>
    /// <param name="stream">The stream to initialize.</param>
    /// <param name="ownsStream">Indicates if the new instance controls the lifetime of the stream.</param>
    /// <param name="capacity">The requested capacity in bytes, rounded up to a whole logical sector.</param>
    /// <param name="geometry">The geometry of the new disk. A null or default geometry uses 512-byte sectors.</param>
    /// <returns>An object that accesses the stream as a raw disk image.</returns>
    public static DiskImageFile Initialize(Stream stream, Ownership ownsStream, long capacity, Geometry? geometry = null)
    {
        var sectorSize = NormalizeGeometry(geometry)?.BytesPerSector ?? Sizes.Sector;
        var length = MathUtilities.RoundUp(capacity, sectorSize);
        stream.SetLength(length);

        // Clear only the 512-byte MBR/BPB prefix, even on disks with larger logical sectors.
        stream.Position = 0;
        Span<byte> buffer = stackalloc byte[(int)Math.Min(length, Sizes.Sector)];
        buffer.Clear();
        stream.Write(buffer);
        stream.Position = 0;

        return new DiskImageFile(stream, ownsStream, geometry);
    }

    /// <summary>
    /// Initializes a stream as an unformatted floppy disk.
    /// </summary>
    /// <param name="stream">The stream to initialize.</param>
    /// <param name="ownsStream">Indicates if the new instance controls the lifetime of the stream.</param>
    /// <param name="type">The type of floppy disk image to create.</param>
    /// <returns>An object that accesses the stream as a disk.</returns>
    public static DiskImageFile Initialize(Stream stream, Ownership ownsStream, FloppyDiskType type)
    {
        return Initialize(stream, ownsStream, FloppyCapacity(type));
    }

    /// <summary>
    /// Gets the content of this layer.
    /// </summary>
    /// <param name="parent">The parent stream (if any).</param>
    /// <param name="ownsParent">Controls ownership of the parent stream.</param>
    /// <returns>The content as a stream.</returns>
    public override SparseStream OpenContent(SparseStream parent, Ownership ownsParent)
    {
        if (parent != null)
        {
            if (ownsParent == Ownership.Dispose)
            {
                parent.Dispose();
            }
        }

        return SparseStream.FromStream(Content, Ownership.None);
    }

    /// <summary>
    /// Disposes of underlying resources.
    /// </summary>
    /// <param name="disposing">Set to <c>true</c> if called within Dispose(),
    /// else <c>false</c>.</param>
    protected override void Dispose(bool disposing)
    {
        try
        {
            if (disposing)
            {
                if (Content != null)
                {
                    if (_ownsContent == Ownership.Dispose)
                    {
                        Content.Dispose();
                    }
                    else if (Content.CanWrite)
                    {
                        Content.Flush();
                    }
                }

                Content = null!;
            }
        }
        finally
        {
            base.Dispose(disposing);
        }
    }

    public override void Flush() => Content?.Flush();

    // A default-initialized Geometry has no sector size. Treat it as unspecified.
    private static Geometry? NormalizeGeometry(Geometry? geometry)
        => geometry is { BytesPerSector: 0 } ? null : geometry;

    /// <summary>
    /// Calculates the best guess geometry of a disk.
    /// </summary>
    /// <param name="disk">The disk to detect the geometry of.</param>
    /// <returns>The geometry of the disk.</returns>
    private static Geometry DetectGeometry(SparseStream disk)
    {
        var capacity = disk.Length;

        // First, check for floppy disk capacities - these have well-defined geometries
        if (capacity == Sizes.Sector * 1440)
        {
            return new Geometry(80, 2, 9);
        }

        if (capacity == Sizes.Sector * 2880)
        {
            return new Geometry(80, 2, 18);
        }

        if (capacity == Sizes.Sector * 5760)
        {
            return new Geometry(80, 2, 36);
        }

        // Failing that, try to detect the geometry from any partition table.
        // Note: this call falls back to guessing the geometry from the capacity
        return BiosPartitionTable.DetectGeometry(disk);
    }

    /// <summary>
    /// Calculates the best guess disk type (i.e. floppy or hard disk).
    /// </summary>
    /// <param name="capacity">The capacity of the disk.</param>
    /// <returns>The disk type.</returns>
    private static VirtualDiskClass DetectDiskType(long capacity)
    {
        if (capacity
            is (Sizes.Sector * 1440)
            or (Sizes.Sector * 2880)
            or (Sizes.Sector * 5760))
        {
            return VirtualDiskClass.FloppyDisk;
        }

        return VirtualDiskClass.HardDisk;
    }

    private static long FloppyCapacity(FloppyDiskType type)
    {
        return type switch
        {
            FloppyDiskType.DoubleDensity => Sizes.Sector * 1440,
            FloppyDiskType.HighDensity => Sizes.Sector * 2880,
            FloppyDiskType.Extended => Sizes.Sector * 5760,
            _ => throw new ArgumentException("Invalid floppy disk type", nameof(type)),
        };
    }

    public override bool CanWrite => Content.CanWrite;
}