//
// Copyright (c) 2008-2012, Kenneth Bell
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
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Internal;
using DiscUtils.Streams;

namespace DiscUtils.Vhdx;

/// <summary>
/// Represents a VHDX-backed disk.
/// </summary>
public sealed class Disk : VirtualDisk
{
    /// <summary>
    /// The stream representing the disk's contents.
    /// </summary>
    private SparseStream _content;

    /// <summary>
    /// The list of files that make up the disk.
    /// </summary>
    private List<(DiskImageFile DiakImageFile, Ownership Ownership)> _files;

    /// <summary>
    /// Initializes a new instance of the Disk class.  Differencing disks are not supported.
    /// </summary>
    /// <param name="stream">The stream to read.</param>
    /// <param name="ownsStream">Indicates if the new instance should control the lifetime of the stream.</param>
    public Disk(Stream stream, Ownership ownsStream)
    {
        _files =
        [
            (new DiskImageFile(stream, ownsStream),
            Ownership.Dispose)
        ];

        if (_files[0].DiakImageFile.NeedsParent)
        {
            throw new NotSupportedException("Differencing disks cannot be opened from a stream");
        }
    }

    /// <summary>
    /// Initializes a new instance of the Disk class.  Differencing disks are supported.
    /// </summary>
    /// <param name="path">The path to the disk.</param>
    public Disk(string path)
        : this(path, useAsync: false)
    {
    }

    /// <summary>
    /// Initializes a new instance of the Disk class.  Differencing disks are supported.
    /// </summary>
    /// <param name="path">The path to the disk image.</param>
    /// <param name="useAsync">Underlying files will be opened optimized for async use.</param>
    public Disk(string path, bool useAsync)
    {
        var file = new DiskImageFile(path, FileAccess.ReadWrite, useAsync);
        _files =
        [
            (file, Ownership.Dispose)
        ];
        ResolveFileChain();
    }

    /// <summary>
    /// Initializes a new instance of the Disk class.  Differencing disks are supported.
    /// </summary>
    /// <param name="path">The path to the disk image.</param>
    /// <param name="access">The access requested to the disk.</param>
    public Disk(string path, FileAccess access)
        : this(path, access, useAsync: false)
    {
    }

    /// <summary>
    /// Initializes a new instance of the Disk class.  Differencing disks are supported.
    /// </summary>
    /// <param name="path">The path to the disk image.</param>
    /// <param name="access">The access requested to the disk.</param>
    /// <param name="useAsync">Underlying files will be opened optimized for async use.</param>
    public Disk(string path, FileAccess access, bool useAsync)
    {
        var file = new DiskImageFile(path, access, useAsync);
        _files =
        [
            (file, Ownership.Dispose)
        ];
        ResolveFileChain();
    }

    /// <summary>
    /// Initializes a new instance of the Disk class.  Differencing disks are supported.
    /// </summary>
    /// <param name="fileSystem">The file system containing the disk.</param>
    /// <param name="path">The file system relative path to the disk.</param>
    /// <param name="access">The access requested to the disk.</param>
    public Disk(DiscFileSystem fileSystem, string path, FileAccess access)
    {
        FileLocator fileLocator = new DiscFileLocator(fileSystem, Utilities.GetDirectoryFromPath(path));
        var file = new DiskImageFile(fileLocator, Utilities.GetFileFromPath(path), access);
        _files =
        [
            (file, Ownership.Dispose)
        ];
        ResolveFileChain();
    }

    /// <summary>
    /// Initializes a new instance of the Disk class.
    /// </summary>
    /// <param name="files">The set of image files.</param>
    /// <param name="ownsFiles">Indicates if the new instance controls the lifetime of the image files.</param>
    /// <remarks>The disks should be ordered with the first file referencing the second, etc.  The final
    /// file must not require any parent.</remarks>
    public Disk(IList<DiskImageFile> files, Ownership ownsFiles)
    {
        if (files == null || files.Count == 0)
        {
            throw new ArgumentException("At least one file must be provided");
        }

        if (files[files.Count - 1].NeedsParent)
        {
            throw new ArgumentException("Final image file needs a parent");
        }

        var tempList =
            new List<(DiskImageFile DiskImageFile, Ownership Ownership)>(files.Count);

        for (var i = 0; i < files.Count - 1; ++i)
        {
            if (!files[i].NeedsParent)
            {
                throw new ArgumentException($"File at index {i} does not have a parent disk");
            }

            if (files[i].ParentUniqueId != files[i + 1].UniqueId)
            {
                throw new ArgumentException($"File at index {i + 1} is not the parent of file at index {i} - Unique Ids don't match");
            }

            tempList.Add((files[i], ownsFiles));
        }

        tempList.Add((files[files.Count - 1], ownsFiles));

        _files = tempList;
    }

    /// <summary>
    /// Initializes a new instance of the Disk class.  Differencing disks are supported.
    /// </summary>
    /// <param name="locator">The locator to access relative files.</param>
    /// <param name="path">The path to the disk image.</param>
    /// <param name="access">The access requested to the disk.</param>
    internal Disk(FileLocator locator, string path, FileAccess access)
    {
        var file = new DiskImageFile(locator, path, access);
        _files =
        [
            (file, Ownership.Dispose)
        ];

        ResolveFileChain();
    }

    /// <summary>
    /// Initializes a new instance of the Disk class.  Differencing disks are not supported.
    /// </summary>
    /// <param name="file">The file containing the disk.</param>
    /// <param name="ownsFile">Indicates if the new instance should control the lifetime of the file.</param>
    private Disk(DiskImageFile file, Ownership ownsFile)
    {
        _files =
        [
            (file, ownsFile)
        ];
        ResolveFileChain();
    }

    /// <summary>
    /// Initializes a new instance of the Disk class.  Differencing disks are supported.
    /// </summary>
    /// <param name="file">The file containing the disk.</param>
    /// <param name="ownsFile">Indicates if the new instance should control the lifetime of the file.</param>
    /// <param name="parentLocator">Object used to locate the parent disk.</param>
    /// <param name="parentPath">Path to the parent disk (if required).</param>
    private Disk(DiskImageFile file, Ownership ownsFile, FileLocator parentLocator, string parentPath)
    {
        _files =
        [
            (file, ownsFile)
        ];

        if (file.NeedsParent)
        {
            _files.Add(
                (
                    new DiskImageFile(parentLocator, parentPath, FileAccess.Read),
                    Ownership.Dispose));
            ResolveFileChain();
        }
    }

    /// <summary>
    /// Initializes a new instance of the Disk class.  Differencing disks are supported.
    /// </summary>
    /// <param name="file">The file containing the disk.</param>
    /// <param name="ownsFile">Indicates if the new instance should control the lifetime of the file.</param>
    /// <param name="parentFile">The file containing the disk's parent.</param>
    /// <param name="ownsParent">Indicates if the new instance should control the lifetime of the parentFile.</param>
    private Disk(DiskImageFile file, Ownership ownsFile, DiskImageFile parentFile, Ownership ownsParent)
    {
        _files =
        [
            (file, ownsFile)
        ];

        if (file.NeedsParent)
        {
            _files.Add((parentFile, ownsParent));
            ResolveFileChain();
        }
        else
        {
            if (parentFile != null)
            {
                if (ownsParent == Ownership.Dispose)
                {
                    parentFile.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether the layer data is opened for writing.
    /// </summary>
    public override bool CanWrite => _files[0].DiakImageFile.CanWrite;

    /// <summary>
    /// Gets the size of the disk's logical blocks (aka sector size), in bytes.
    /// </summary>
    public override int BlockSize => (int)_files[0].DiakImageFile.LogicalSectorSize;

    /// <summary>
    /// Gets the capacity of the disk (in bytes).
    /// </summary>
    public override long Capacity => _files[0].DiakImageFile.Capacity;

    /// <summary>
    /// Gets the content of the disk as a stream.
    /// </summary>
    /// <remarks>Note the returned stream is not guaranteed to be at any particular position.  The actual position
    /// will depend on the last partition table/file system activity, since all access to the disk contents pass
    /// through a single stream instance.  Set the stream position before accessing the stream.</remarks>
    public override SparseStream Content
    {
        get
        {
            if (_content == null)
            {
                SparseStream stream = null;
                for (var i = _files.Count - 1; i >= 0; --i)
                {
                    stream = _files[i].DiakImageFile.OpenContent(stream, Ownership.Dispose);
                }

                _content = stream;
            }

            return _content;
        }
    }

    /// <summary>
    /// Gets the type of disk represented by this object.
    /// </summary>
    public override VirtualDiskClass DiskClass => VirtualDiskClass.HardDisk;

    /// <summary>
    /// Gets information about the type of disk.
    /// </summary>
    /// <remarks>This property provides access to meta-data about the disk format, for example whether the
    /// BIOS geometry is preserved in the disk file.</remarks>
    public override VirtualDiskTypeInfo DiskTypeInfo => DiskFactory.MakeDiskTypeInfo(_files[_files.Count - 1].DiakImageFile.IsSparse ? "dynamic" : "fixed");

    /// <summary>
    /// Gets the geometry of the disk.
    /// </summary>
    public override Geometry? Geometry => _files[0].DiakImageFile.Geometry;

    /// <summary>
    /// Gets the layers that make up the disk.
    /// </summary>
    public override IEnumerable<VirtualDiskLayer> Layers
    {
        get
        {
            foreach (var file in _files)
            {
                yield return file.DiakImageFile;
            }
        }
    }

    /// <summary>
    /// Initializes a stream as a fixed-sized VHDX file.
    /// </summary>
    /// <param name="stream">The stream to initialize.</param>
    /// <param name="ownsStream">Indicates if the new instance controls the lifetime of the stream.</param>
    /// <param name="capacity">The desired capacity of the new disk.</param>
    /// <returns>An object that accesses the stream as a VHDX file.</returns>
    public static Disk InitializeFixed(Stream stream, Ownership ownsStream, long capacity)
    {
        return InitializeFixed(stream, ownsStream, capacity, null);
    }

    /// <summary>
    /// Initializes a stream as a fixed-sized VHDX file.
    /// </summary>
    /// <param name="stream">The stream to initialize.</param>
    /// <param name="ownsStream">Indicates if the new instance controls the lifetime of the stream.</param>
    /// <param name="capacity">The desired capacity of the new disk.</param>
    /// <param name="geometry">The desired geometry of the new disk, or <c>null</c> for default.</param>
    /// <returns>An object that accesses the stream as a VHDX file.</returns>
    public static Disk InitializeFixed(Stream stream, Ownership ownsStream, long capacity, Geometry? geometry)
    {
        var initialLength = stream.CanSeek ? stream.Length : 0;
        var requiresExplicitZero = RequiresExplicitZeroOnFixedInit(stream);
        var dirtyPreExistingLimit = PrepareFixedStreamPreExistingRange(stream, capacity, initialLength);

        var diskImageFile = DiskImageFile.InitializeFixed(stream, ownsStream, capacity, geometry);

        var disk = new Disk(diskImageFile, Ownership.Dispose);

        var content = (ContentStream)((AligningStream)disk.Content).WrappedStream;

        var chunkSize = content.ChunkSize;

        for (var virtualOffset = 0L; virtualOffset < capacity; virtualOffset += chunkSize)
        {
            var chunk = content.GetChunk(virtualOffset, out _, out _, out _);

            var blockSize = chunkSize / chunk.BlocksPerChunk;

            var thisChunkSize = Math.Min(chunkSize, capacity - virtualOffset);

            var numBlocks = (int)(thisChunkSize / blockSize);

            chunk.AllocateFixedBlocks(numBlocks, dirtyPreExistingLimit, requiresExplicitZero);
        }

        return disk;
    }

    /// <summary>
    /// Initializes a stream as a fixed-sized VHDX file.
    /// </summary>
    /// <param name="stream">The stream to initialize.</param>
    /// <param name="ownsStream">Indicates if the new instance controls the lifetime of the stream.</param>
    /// <param name="capacity">The desired capacity of the new disk.</param>
    /// <param name="geometry">The desired geometry of the new disk, or <c>null</c> for default.</param>
    /// <param name="cancellationToken"></param>
    /// <returns>An object that accesses the stream as a VHDX file.</returns>
    public static async ValueTask<Disk> InitializeFixedAsync(Stream stream, Ownership ownsStream, long capacity, Geometry? geometry, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var initialLength = stream.CanSeek ? stream.Length : 0;
        var requiresExplicitZero = RequiresExplicitZeroOnFixedInit(stream);
        var dirtyPreExistingLimit = await PrepareFixedStreamPreExistingRangeAsync(stream, capacity, initialLength, cancellationToken).ConfigureAwait(false);

        var diskImageFile = await DiskImageFile.InitializeFixedAsync(stream, ownsStream, capacity, geometry, cancellationToken).ConfigureAwait(false);

        var disk = new Disk(diskImageFile, Ownership.Dispose);

        var content = (ContentStream)((AligningStream)disk.Content).WrappedStream;

        var chunkSize = content.ChunkSize;

        for (var virtualOffset = 0L; virtualOffset < capacity; virtualOffset += chunkSize)
        {
            var chunk = content.GetChunk(virtualOffset, out _, out _, out _);

            var blockSize = chunkSize / chunk.BlocksPerChunk;

            var thisChunkSize = Math.Min(chunkSize, capacity - virtualOffset);

            var numBlocks = (int)(thisChunkSize / blockSize);

            await chunk.AllocateFixedBlocksAsync(numBlocks, dirtyPreExistingLimit, requiresExplicitZero, cancellationToken).ConfigureAwait(false);
        }

        return disk;
    }

    private static bool RequiresExplicitZeroOnFixedInit(Stream stream)
    {
        return stream is not SparseStream and not MemoryStream and not FileStream;
    }

    private static long PrepareFixedStreamPreExistingRange(Stream stream, long capacity, long initialLength)
    {
        if (initialLength <= Sizes.OneMiB)
        {
            return 0;
        }

        if (stream is SparseStream sparse)
        {
            var toClear = Math.Min(initialLength, capacity) - Sizes.OneMiB;
            var pos = Sizes.OneMiB;
            while (toClear > 0)
            {
                var step = (int)Math.Min(toClear, int.MaxValue);
                sparse.Position = pos;
                sparse.Clear(step);
                pos += step;
                toClear -= step;
            }

            return 0;
        }

        return initialLength;
    }

    private static async ValueTask<long> PrepareFixedStreamPreExistingRangeAsync(
        Stream stream,
        long capacity,
        long initialLength,
        CancellationToken cancellationToken)
    {
        if (initialLength <= Sizes.OneMiB)
        {
            return 0;
        }

        if (stream is SparseStream sparse)
        {
            var toClear = Math.Min(initialLength, capacity) - Sizes.OneMiB;
            var pos = Sizes.OneMiB;
            while (toClear > 0)
            {
                var step = (int)Math.Min(toClear, int.MaxValue);
                sparse.Position = pos;
                await sparse.ClearAsync(step, cancellationToken).ConfigureAwait(false);
                pos += step;
                toClear -= step;
            }

            return 0;
        }

        return initialLength;
    }

    /// <summary>
    /// Initializes a stream as a dynamically-sized VHDX file.
    /// </summary>
    /// <param name="stream">The stream to initialize.</param>
    /// <param name="ownsStream">Indicates if the new instance controls the lifetime of the stream.</param>
    /// <param name="capacity">The desired capacity of the new disk.</param>
    /// <param name="geometry"></param>
    /// <returns>An object that accesses the stream as a VHDX file.</returns>
    public static Disk InitializeDynamic(Stream stream, Ownership ownsStream, long capacity, Geometry? geometry)
    {
        return new Disk(DiskImageFile.InitializeDynamic(stream, ownsStream, capacity, geometry), Ownership.Dispose);
    }

    /// <summary>
    /// Initializes a stream as a dynamically-sized VHDX file.
    /// </summary>
    /// <param name="stream">The stream to initialize.</param>
    /// <param name="ownsStream">Indicates if the new instance controls the lifetime of the stream.</param>
    /// <param name="capacity">The desired capacity of the new disk.</param>
    /// <returns>An object that accesses the stream as a VHDX file.</returns>
    public static Disk InitializeDynamic(Stream stream, Ownership ownsStream, long capacity)
    {
        return new Disk(DiskImageFile.InitializeDynamic(stream, ownsStream, capacity), Ownership.Dispose);
    }

    /// <summary>
    /// Initializes a stream as a dynamically-sized VHDX file.
    /// </summary>
    /// <param name="stream">The stream to initialize.</param>
    /// <param name="ownsStream">Indicates if the new instance controls the lifetime of the stream.</param>
    /// <param name="capacity">The desired capacity of the new disk.</param>
    /// <param name="geometry"></param>
    /// <param name="blockSize">The size of each block (unit of allocation).</param>
    /// <returns>An object that accesses the stream as a VHDX file.</returns>
    public static Disk InitializeDynamic(Stream stream, Ownership ownsStream, long capacity, Geometry? geometry, long blockSize)
    {
        return new Disk(DiskImageFile.InitializeDynamic(stream, ownsStream, capacity, geometry, blockSize), Ownership.Dispose);
    }

    /// <summary>
    /// Initializes a stream as a dynamically-sized VHDX file.
    /// </summary>
    /// <param name="stream">The stream to initialize.</param>
    /// <param name="ownsStream">Indicates if the new instance controls the lifetime of the stream.</param>
    /// <param name="capacity">The desired capacity of the new disk.</param>
    /// <param name="geometry"></param>
    /// <param name="blockSize">The size of each block (unit of allocation).</param>
    /// <param name="cancellationToken"></param>
    /// <returns>An object that accesses the stream as a VHDX file.</returns>
    public static async ValueTask<Disk> InitializeDynamicAsync(Stream stream, Ownership ownsStream, long capacity, Geometry? geometry, long? blockSize, CancellationToken cancellationToken)
    {
        var diskImageFile = await DiskImageFile.InitializeDynamicAsync(stream, ownsStream, capacity, geometry, blockSize, cancellationToken).ConfigureAwait(false);
        return new Disk(diskImageFile, Ownership.Dispose);
    }

    /// <summary>
    /// Creates a new VHDX differencing disk file.
    /// </summary>
    /// <param name="path">The path to the new disk file.</param>
    /// <param name="parentPath">The path to the parent disk file.</param>
    /// <returns>An object that accesses the new file as a Disk.</returns>
    public static Disk InitializeDifferencing(string path, string parentPath)
        => InitializeDifferencing(path, parentPath, useAsync: false);

    /// <summary>
    /// Creates a new VHDX differencing disk file.
    /// </summary>
    /// <param name="path">The path to the new disk file.</param>
    /// <param name="parentPath">The path to the parent disk file.</param>
    /// <param name="useAsync">Underlying files will be opened optimized for async use.</param>
    /// <returns>An object that accesses the new file as a Disk.</returns>
    public static Disk InitializeDifferencing(string path, string parentPath, bool useAsync)
    {
        var parentLocator = new LocalFileLocator(Path.GetDirectoryName(parentPath), useAsync);
        var parentFileName = Path.GetFileName(parentPath);

        DiskImageFile newFile;
        using (var parent = new DiskImageFile(parentLocator, parentFileName, FileAccess.Read))
        {
            var locator = new LocalFileLocator(Path.GetDirectoryName(path), useAsync);
            newFile = parent.CreateDifferencing(locator, Path.GetFileName(path));
        }

        return new Disk(newFile, Ownership.Dispose, parentLocator, parentFileName);
    }

    /// <summary>
    /// Creates a new VHDX differencing disk file.
    /// </summary>
    /// <param name="path">The path to the new disk file.</param>
    /// <param name="parentPath">The path to the parent disk file.</param>
    /// <param name="cancellationToken"></param>
    /// <returns>An object that accesses the new file as a Disk.</returns>
    public static async ValueTask<Disk> InitializeDifferencingAsync(string path, string parentPath, CancellationToken cancellationToken)
    {
        var parentLocator = new LocalFileLocator(Path.GetDirectoryName(parentPath), useAsync: true);
        var parentFileName = Path.GetFileName(parentPath);

        DiskImageFile newFile;
        using (var parent = new DiskImageFile(parentLocator, parentFileName, FileAccess.Read))
        {
            var locator = new LocalFileLocator(Path.GetDirectoryName(path), useAsync: true);
            newFile = await parent.CreateDifferencingAsync(locator, Path.GetFileName(path), cancellationToken).ConfigureAwait(false);
        }

        return new Disk(newFile, Ownership.Dispose, parentLocator, parentFileName);
    }

    /// <summary>
    /// Initializes a stream as a differencing disk VHDX file.
    /// </summary>
    /// <param name="stream">The stream to initialize.</param>
    /// <param name="ownsStream">Indicates if the new instance controls the lifetime of the <paramref name="stream"/>.</param>
    /// <param name="parent">The disk this file is a different from.</param>
    /// <param name="ownsParent">Indicates if the new instance controls the lifetime of the <paramref name="parent"/> file.</param>
    /// <param name="parentAbsolutePath">The full path to the parent disk.</param>
    /// <param name="parentRelativePath">The relative path from the new disk to the parent disk.</param>
    /// <param name="parentModificationTime">The time the parent disk's file was last modified (from file system).</param>
    /// <returns>An object that accesses the stream as a VHDX file.</returns>
    public static Disk InitializeDifferencing(
        Stream stream,
        Ownership ownsStream,
        DiskImageFile parent,
        Ownership ownsParent,
        string parentAbsolutePath,
        string parentRelativePath,
        DateTime parentModificationTime)
    {
        var file = DiskImageFile.InitializeDifferencing(stream, ownsStream, parent, parentAbsolutePath,
            parentRelativePath, parentModificationTime);
        return new Disk(file, Ownership.Dispose, parent, ownsParent);
    }

    /// <summary>
    /// Initializes a stream as a differencing disk VHDX file.
    /// </summary>
    /// <param name="stream">The stream to initialize.</param>
    /// <param name="ownsStream">Indicates if the new instance controls the lifetime of the <paramref name="stream"/>.</param>
    /// <param name="parent">The disk this file is a different from.</param>
    /// <param name="ownsParent">Indicates if the new instance controls the lifetime of the <paramref name="parent"/> file.</param>
    /// <param name="parentAbsolutePath">The full path to the parent disk.</param>
    /// <param name="parentRelativePath">The relative path from the new disk to the parent disk.</param>
    /// <param name="parentModificationTime">The time the parent disk's file was last modified (from file system).</param>
    /// <param name="cancellationToken"></param>
    /// <returns>An object that accesses the stream as a VHDX file.</returns>
    public static async ValueTask<Disk> InitializeDifferencingAsync(
        Stream stream,
        Ownership ownsStream,
        DiskImageFile parent,
        Ownership ownsParent,
        string parentAbsolutePath,
        string parentRelativePath,
        DateTime parentModificationTime,
        CancellationToken cancellationToken)
    {
        var file = await DiskImageFile.InitializeDifferencingAsync(stream, ownsStream, parent, parentAbsolutePath,
            parentRelativePath, parentModificationTime, cancellationToken).ConfigureAwait(false);
        return new Disk(file, Ownership.Dispose, parent, ownsParent);
    }

    /// <summary>
    /// Create a new differencing disk, possibly within an existing disk.
    /// </summary>
    /// <param name="fileSystem">The file system to create the disk on.</param>
    /// <param name="path">The path (or URI) for the disk to create.</param>
    /// <returns>The newly created disk.</returns>
    public override VirtualDisk CreateDifferencingDisk(DiscFileSystem fileSystem, string path)
    {
        FileLocator locator = new DiscFileLocator(fileSystem, Utilities.GetDirectoryFromPath(path));
        var file = _files[0].DiakImageFile.CreateDifferencing(locator, Utilities.GetFileFromPath(path));
        return new Disk(file, Ownership.Dispose);
    }

    /// <summary>
    /// Create a new differencing disk.
    /// </summary>
    /// <param name="path">The path (or URI) for the disk to create.</param>
    /// <param name="useAsync">Underlying files will be opened optimized for async use.</param>
    /// <returns>The newly created disk.</returns>
    public override VirtualDisk CreateDifferencingDisk(string path, bool useAsync = false)
    {
        FileLocator locator = new LocalFileLocator(Path.GetDirectoryName(path), useAsync);
        var file = _files[0].DiakImageFile.CreateDifferencing(locator, Path.GetFileName(path));
        return new Disk(file, Ownership.Dispose);
    }

    internal static Disk InitializeFixed(FileLocator fileLocator, string path, long capacity, Geometry? geometry)
    {
        return new Disk(DiskImageFile.InitializeFixed(fileLocator, path, capacity, geometry), Ownership.Dispose);
    }

    internal static Disk InitializeDynamic(FileLocator fileLocator, string path, long capacity, Geometry? geometry, long blockSize)
    {
        return new Disk(DiskImageFile.InitializeDynamic(fileLocator, path, capacity, geometry, blockSize), Ownership.Dispose);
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
                if (_content != null)
                {
                    _content.Dispose();
                    _content = null;
                }

                if (_files != null)
                {
                    foreach (var record in _files)
                    {
                        if (record.Ownership == Ownership.Dispose)
                        {
                            record.DiakImageFile.Dispose();
                        }
                        else if (record.DiakImageFile.CanWrite)
                        {
                            record.DiakImageFile.Flush();
                        }
                    }

                    _files = null;
                }
            }
        }
        finally
        {
            base.Dispose(disposing);
        }
    }

    private void ResolveFileChain()
    {
        var file = _files[_files.Count - 1].DiakImageFile;

        while (file.NeedsParent)
        {
            var fileLocator = file.RelativeFileLocator;
            var found = false;
            var parent_locations = file.GetParentLocations();

            foreach (var testPath in parent_locations)
            {
                if (fileLocator.Exists(testPath))
                {
                    var newFile = new DiskImageFile(fileLocator, testPath, FileAccess.Read);

                    if (newFile.UniqueId != file.ParentUniqueId)
                    {
                        throw new IOException($"Invalid disk chain found looking for parent with id {file.ParentUniqueId}, found {newFile.FullPath} with id {newFile.UniqueId}");
                    }

                    file = newFile;
                    _files.Add((file, Ownership.Dispose));
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                throw new IOException(@$"Failed to find parent for disk '{file.FullPath}'.

Paths tried:
{string.Join(Environment.NewLine, parent_locations)}");
            }
        }
    }
}