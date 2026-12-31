//
// Copyright (c) 2008-2012, Kenneth Bell
// Copyright (c) 2017, Bianco Veigel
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
/// Represents a single .VHDX file.
/// </summary>
public sealed class DiskImageFile : VirtualDiskLayer
{
    /// <summary>
    /// Which VHDX header is active.
    /// </summary>
    private int _activeHeader;

    /// <summary>
    /// Block Allocation Table for disk content.
    /// </summary>
    private Stream _batStream;

    /// <summary>
    /// The object that can be used to locate relative file paths.
    /// </summary>
    private readonly FileLocator _fileLocator;

    /// <summary>
    /// The file name of this VHDX.
    /// </summary>
    private readonly string _fileName;

    /// <summary>
    /// The stream containing the VHDX file.
    /// </summary>
    private Stream _fileStream;

    /// <summary>
    /// Table of all free space in the file.
    /// </summary>
    private FreeSpaceTable _freeSpace;

    /// <summary>
    /// Value of the active VHDX header.
    /// </summary>
    private VhdxHeader _header;

    /// <summary>
    /// The stream containing the logical VHDX content and metadata allowing for log replay.
    /// </summary>
    private Stream _logicalStream;

    /// <summary>
    /// VHDX metadata region content.
    /// </summary>
    private Metadata _metadata;

    /// <summary>
    /// Indicates if this object controls the lifetime of the stream.
    /// </summary>
    private readonly Ownership _ownsStream;

    /// <summary>
    /// The set of VHDX regions.
    /// </summary>
    private RegionTable _regionTable;

    /// <summary>
    /// Initializes a new instance of the DiskImageFile class.
    /// </summary>
    /// <param name="stream">The stream to interpret.</param>
    public DiskImageFile(Stream stream)
    {
        _fileStream = stream;

        Initialize();
    }

    /// <summary>
    /// Initializes a new instance of the DiskImageFile class.
    /// </summary>
    /// <param name="stream">The stream to interpret.</param>
    /// <param name="ownsStream">Indicates if the new instance should control the lifetime of the stream.</param>
    public DiskImageFile(Stream stream, Ownership ownsStream)
    {
        _fileStream = stream;
        _ownsStream = ownsStream;

        Initialize();
    }

    /// <summary>
    /// Initializes a new instance of the DiskImageFile class.
    /// </summary>
    /// <param name="path">The file path to open.</param>
    /// <param name="access">Controls how the file can be accessed.</param>
    /// <param name="useAsync">Underlying files will be opened optimized for async use.</param>
    public DiskImageFile(string path, FileAccess access, bool useAsync = false)
        : this(new LocalFileLocator(Path.GetDirectoryName(path), useAsync), Path.GetFileName(path), access)
    {
    }

    internal DiskImageFile(FileLocator locator, string path, Stream stream, Ownership ownsStream)
        : this(stream, ownsStream)
    {
        _fileLocator = locator.GetRelativeLocator(locator.GetDirectoryFromPath(path));
        _fileName = locator.GetFileFromPath(path);
    }

    internal DiskImageFile(FileLocator locator, string path, FileAccess access)
    {
        // FileShare.ReadWrite makes it possible to create children from attached parents!
        var share = access == FileAccess.Read ? FileShare.ReadWrite : FileShare.Read;
        _fileStream = locator.Open(path, FileMode.Open, access, share);
        _ownsStream = Ownership.Dispose;

        try
        {
            _fileLocator = locator.GetRelativeLocator(locator.GetDirectoryFromPath(path));
            _fileName = locator.GetFileFromPath(path);

            Initialize();
        }
        catch
        {
            _fileStream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Gets a value indicating whether the layer data is opened for writing.
    /// </summary>
    public override bool CanWrite => _fileStream.CanWrite;

    public override long Capacity => (long)_metadata.DiskSize;

    /// <summary>
    /// Gets the extent that comprises this file.
    /// </summary>
    public override IList<VirtualDiskExtent> Extents
    {
        get
        {
            var result = new List<VirtualDiskExtent>
            {
                new DiskExtent(this)
            };
            return result;
        }
    }

    /// <summary>
    /// Gets the full path to this disk layer, or empty string.
    /// </summary>
    public override string FullPath
    {
        get
        {
            if (_fileLocator != null && _fileName != null)
            {
                return _fileLocator.GetFullPath(_fileName);
            }

            return string.Empty;
        }
    }

    /// <summary>
    /// Gets the geometry of the virtual disk.
    /// </summary>
    public override Geometry Geometry => Geometry.FromCapacity(Capacity, (int)_metadata.LogicalSectorSize);

    /// <summary>
    /// Gets detailed information about the VHDX file.
    /// </summary>
    public DiskImageFileInfo Information
    {
        get
        {
            _fileStream.Position = 0;
            var fileHeader = _fileStream.ReadStruct<FileHeader>();

            _fileStream.Position = 64 * Sizes.OneKiB;
            var vhdxHeader1 = _fileStream.ReadStruct<VhdxHeader>();

            _fileStream.Position = 128 * Sizes.OneKiB;
            var vhdxHeader2 = _fileStream.ReadStruct<VhdxHeader>();

            var activeLogSequence = FindActiveLogSequence();

            return new DiskImageFileInfo(fileHeader, vhdxHeader1, vhdxHeader2, _regionTable, _metadata,
                activeLogSequence);
        }
    }

    /// <summary>
    /// Gets a value indicating if the layer only stores meaningful sectors.
    /// </summary>
    public override bool IsSparse => true;

    /// <summary>
    /// Gets the logical sector size of the virtual disk.
    /// </summary>
    public long LogicalSectorSize => _metadata.LogicalSectorSize;

    /// <summary>
    /// Gets a value indicating whether the file is a differencing disk.
    /// </summary>
    public override bool NeedsParent => (_metadata.FileParameters.Flags & FileParametersFlags.HasParent) != 0;

    /// <summary>
    /// Gets the unique id of the parent disk.
    /// </summary>
    public Guid ParentUniqueId
    {
        get
        {
            if ((_metadata.FileParameters.Flags & FileParametersFlags.HasParent) == 0)
            {
                return Guid.Empty;
            }

            if (_metadata.ParentLocator.Entries.TryGetValue("parent_linkage", out var parentLinkage))
            {
                return new Guid(parentLinkage);
            }

            return Guid.Empty;
        }
    }

    public override FileLocator RelativeFileLocator => _fileLocator;

    internal long StoredSize => _fileStream.Length;

    /// <summary>
    /// Gets or sets the unique id of this file.
    /// </summary>
    public Guid UniqueId
    {
        get => _header.DataWriteGuid;
        set
        {
            _header.DataWriteGuid = value;

            var information = Information;

            _header.SequenceNumber = (ulong)(Math.Max(information.FirstHeader.SequenceNumber,
                information.SecondHeader.SequenceNumber) + 1);

            _header.CalcChecksum();

            _fileStream.Position = 64 * Sizes.OneKiB;
            _fileStream.WriteStruct(_header);

            var header2 = new VhdxHeader(_header)
            {
                SequenceNumber = _header.SequenceNumber + 1
            };

            header2.CalcChecksum();

            _fileStream.Position = 128 * Sizes.OneKiB;
            _fileStream.WriteStruct(header2);
        }
    }

    /// <summary>
    /// Initializes a stream as a fixed-sized VHDX file.
    /// </summary>
    /// <param name="stream">The stream to initialize.</param>
    /// <param name="ownsStream">Indicates if the new instance controls the lifetime of the stream.</param>
    /// <param name="capacity">The desired capacity of the new disk.</param>
    /// <returns>An object that accesses the stream as a VHDX file.</returns>
    public static DiskImageFile InitializeFixed(Stream stream, Ownership ownsStream, long capacity)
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
    public static DiskImageFile InitializeFixed(Stream stream, Ownership ownsStream, long capacity,
                                                Geometry? geometry)
    {
        InitializeFixedInternal(stream, capacity, geometry);
        return new DiskImageFile(stream, ownsStream);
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
    public static async ValueTask<DiskImageFile> InitializeFixedAsync(Stream stream, Ownership ownsStream, long capacity,
                                                Geometry? geometry, CancellationToken cancellationToken)
    {
        await InitializeFixedInternalAsync(stream, capacity, geometry, cancellationToken).ConfigureAwait(false);
        return new DiskImageFile(stream, ownsStream);
    }

    /// <summary>
    /// Initializes a stream as a dynamically-sized VHDX file.
    /// </summary>
    /// <param name="stream">The stream to initialize.</param>
    /// <param name="ownsStream">Indicates if the new instance controls the lifetime of the stream.</param>
    /// <param name="capacity">The desired capacity of the new disk.</param>
    /// <returns>An object that accesses the stream as a VHDX file.</returns>
    public static DiskImageFile InitializeDynamic(Stream stream, Ownership ownsStream, long capacity)
    {
        InitializeDynamicInternal(stream, capacity, null, FileParameters.DefaultDynamicBlockSize);
        return new DiskImageFile(stream, ownsStream);
    }

    /// <summary>
    /// Initializes a stream as a dynamically-sized VHDX file.
    /// </summary>
    /// <param name="stream">The stream to initialize.</param>
    /// <param name="ownsStream">Indicates if the new instance controls the lifetime of the stream.</param>
    /// <param name="capacity">The desired capacity of the new disk.</param>
    /// <param name="geometry"></param>
    /// <returns>An object that accesses the stream as a VHDX file.</returns>
    public static DiskImageFile InitializeDynamic(Stream stream, Ownership ownsStream, long capacity, Geometry? geometry)
    {
        InitializeDynamicInternal(stream, capacity, geometry, FileParameters.DefaultDynamicBlockSize);
        return new DiskImageFile(stream, ownsStream);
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
    public static DiskImageFile InitializeDynamic(Stream stream, Ownership ownsStream, long capacity, Geometry? geometry, long blockSize)
    {
        InitializeDynamicInternal(stream, capacity, geometry, blockSize);

        return new DiskImageFile(stream, ownsStream);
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
    public static async ValueTask<DiskImageFile> InitializeDynamicAsync(Stream stream, Ownership ownsStream, long capacity, Geometry? geometry, long? blockSize, CancellationToken cancellationToken)
    {
        await InitializeDynamicInternalAsync(stream, capacity, geometry, blockSize, cancellationToken).ConfigureAwait(false);

        return new DiskImageFile(stream, ownsStream);
    }

    /// <summary>
    /// Initializes a stream as a differencing disk VHDX file.
    /// </summary>
    /// <param name="stream">The stream to initialize.</param>
    /// <param name="ownsStream">Indicates if the new instance controls the lifetime of the stream.</param>
    /// <param name="parent">The disk this file is a different from.</param>
    /// <param name="parentAbsolutePath">The full path to the parent disk.</param>
    /// <param name="parentRelativePath">The relative path from the new disk to the parent disk.</param>
    /// <param name="parentModificationTimeUtc">The time the parent disk's file was last modified (from file system).</param>
    /// <returns>An object that accesses the stream as a VHDX file.</returns>
    public static DiskImageFile InitializeDifferencing(
        Stream stream,
        Ownership ownsStream,
        DiskImageFile parent,
        string parentAbsolutePath,
        string parentRelativePath,
        DateTime parentModificationTimeUtc)
    {
        InitializeDifferencingInternal(stream, parent, parentAbsolutePath, parentRelativePath,
            parentModificationTimeUtc);

        return new DiskImageFile(stream, ownsStream);
    }

    /// <summary>
    /// Initializes a stream as a differencing disk VHDX file.
    /// </summary>
    /// <param name="stream">The stream to initialize.</param>
    /// <param name="ownsStream">Indicates if the new instance controls the lifetime of the stream.</param>
    /// <param name="parent">The disk this file is a different from.</param>
    /// <param name="parentAbsolutePath">The full path to the parent disk.</param>
    /// <param name="parentRelativePath">The relative path from the new disk to the parent disk.</param>
    /// <param name="parentModificationTimeUtc">The time the parent disk's file was last modified (from file system).</param>
    /// <param name="cancellationToken"></param>
    /// <returns>An object that accesses the stream as a VHDX file.</returns>
    public static async ValueTask<DiskImageFile> InitializeDifferencingAsync(
        Stream stream,
        Ownership ownsStream,
        DiskImageFile parent,
        string parentAbsolutePath,
        string parentRelativePath,
        DateTime parentModificationTimeUtc,
        CancellationToken cancellationToken)
    {
        await InitializeDifferencingInternalAsync(stream, parent, parentAbsolutePath, parentRelativePath,
            parentModificationTimeUtc, cancellationToken).ConfigureAwait(false);

        return new DiskImageFile(stream, ownsStream);
    }

    /// <summary>
    /// Opens an existing region within the VHDX file.
    /// </summary>
    /// <param name="region">Identifier for the region to open.</param>
    /// <returns>A stream containing the region data.</returns>
    /// <remarks>Regions are an extension mechanism in VHDX - with some regions defined by
    /// the VHDX specification to hold metadata and the block allocation data.</remarks>
    public Stream OpenRegion(Guid region)
    {
        var metadataRegion = _regionTable.Regions[region];
        return new SubStream(_logicalStream, metadataRegion.FileOffset, metadataRegion.Length);
    }

    /// <summary>
    /// Opens the content of the disk image file as a stream.
    /// </summary>
    /// <param name="parent">The parent file's content (if any).</param>
    /// <param name="ownsParent">Whether the created stream assumes ownership of parent stream.</param>
    /// <returns>The new content stream.</returns>
    public override SparseStream OpenContent(SparseStream parent, Ownership ownsParent)
    {
        return DoOpenContent(parent, ownsParent);
    }

    /// <summary>
    /// Gets the location of the parent file, given a base path.
    /// </summary>
    /// <returns>Array of candidate file locations.</returns>
    public override IEnumerable<string> GetParentLocations()
    {
        return GetParentLocations(_fileLocator);
    }

    /// <summary>
    /// Gets the location of the parent file, given a base path.
    /// </summary>
    /// <param name="basePath">The full path to this file.</param>
    /// <returns>Array of candidate file locations.</returns>
    [Obsolete("Use GetParentLocations() by preference")]
    public IEnumerable<string> GetParentLocations(string basePath)
    {
        return GetParentLocations(new LocalFileLocator(basePath, useAsync: false));
    }

    internal static DiskImageFile InitializeFixed(FileLocator locator, string path, long capacity, Geometry? geometry)
    {
        DiskImageFile result = null;
        var stream = locator.Open(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        try
        {
            InitializeFixedInternal(stream, capacity, geometry);
            result = new DiskImageFile(locator, path, stream, Ownership.Dispose);
            stream = null;
        }
        finally
        {
            stream?.Dispose();
        }

        return result;
    }

    internal static DiskImageFile InitializeDynamic(FileLocator locator, string path, long capacity, Geometry? geometry, long blockSize)
    {
        DiskImageFile result = null;
        var stream = locator.Open(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        try
        {
            InitializeDynamicInternal(stream, capacity, geometry, blockSize);
            result = new DiskImageFile(locator, path, stream, Ownership.Dispose);
            stream = null;
        }
        finally
        {
            stream?.Dispose();
        }

        return result;
    }

    internal DiskImageFile CreateDifferencing(FileLocator fileLocator, string path)
    {
        var stream = fileLocator.Open(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);

        try
        {
            var fullPath = _fileLocator.GetFullPath(_fileName);
            var relativePath = fileLocator.MakeRelativePath(_fileLocator, _fileName);
            var lastWriteTime = _fileLocator.GetLastWriteTimeUtc(_fileName);

            InitializeDifferencingInternal(stream, this, fullPath, relativePath, lastWriteTime);

            return new DiskImageFile(fileLocator, path, stream, Ownership.Dispose);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal async ValueTask<DiskImageFile> CreateDifferencingAsync(FileLocator fileLocator, string path, CancellationToken cancellationToken)
    {
        var stream = fileLocator.Open(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);

        try
        {
            var fullPath = _fileLocator.GetFullPath(_fileName);
            var relativePath = fileLocator.MakeRelativePath(_fileLocator, _fileName);
            var lastWriteTime = _fileLocator.GetLastWriteTimeUtc(_fileName);

            await InitializeDifferencingInternalAsync(stream, this, fullPath, relativePath, lastWriteTime, cancellationToken).ConfigureAwait(false);

            return new DiskImageFile(fileLocator, path, stream, Ownership.Dispose);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal MappedStream DoOpenContent(SparseStream parent, Ownership ownsParent)
    {
        var theParent = parent;
        var theOwnership = ownsParent;

        if (parent == null)
        {
            theParent = new ZeroStream(Capacity);
            theOwnership = Ownership.Dispose;
        }

        var contentStream = new ContentStream(_logicalStream as SparseStream ?? SparseStream.FromStream(_logicalStream, Ownership.None),
            _fileStream.CanWrite, _batStream, _freeSpace, _metadata, Capacity, theParent, theOwnership);
        return new AligningStream(contentStream, Ownership.Dispose, (int)_metadata.LogicalSectorSize);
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
                if (_logicalStream != _fileStream && _logicalStream != null)
                {
                    _logicalStream.Dispose();
                }

                _logicalStream = null;

                if (_fileStream != null)
                {
                    if (_ownsStream == Ownership.Dispose)
                    {
                        _fileStream.Dispose();
                    }
                    else if (_fileStream.CanWrite)
                    {
                        _fileStream.Flush();
                    }
                }

                _fileStream = null;
            }
        }
        finally
        {
            base.Dispose(disposing);
        }
    }

    public override void Flush()
    {
        _logicalStream?.Flush();
        _fileStream?.Flush();
    }

    private static void InitializeFixedInternal(Stream stream, long capacity, Geometry? geometry)
    {
        geometry ??= Geometry.FromCapacity(capacity);

        var logicalSectorSize = geometry.Value.BytesPerSector;
        var physicalSectorSize = 4096;
        const uint blockSize = FileParameters.DefaultFixedBlockSize;
        var chunkRatio = 0x800000L * logicalSectorSize / blockSize;
        var dataBlocksCount = MathUtilities.Ceil(capacity, blockSize);
        var sectorBitmapBlocksCount = MathUtilities.Ceil(dataBlocksCount, chunkRatio);
        var totalBatEntriesFixed = dataBlocksCount + sectorBitmapBlocksCount;
        var fileHeader = new FileHeader { Creator = ".NET DiscUtils" };

        long fileEnd = capacity;

        var header1 = new VhdxHeader
        {
            SequenceNumber = 0,
            FileWriteGuid = Guid.NewGuid(),
            DataWriteGuid = Guid.NewGuid(),
            LogGuid = Guid.Empty,
            LogVersion = 0,
            Version = 1,
            LogLength = (uint)Sizes.OneMiB,
            LogOffset = (ulong)fileEnd
        };
        header1.CalcChecksum();

        fileEnd += header1.LogLength;

        var header2 = new VhdxHeader(header1)
        {
            SequenceNumber = 1
        };
        header2.CalcChecksum();

        var regionTable = new RegionTable();

        var batRegion = new RegionEntry
        {
            Guid = RegionEntry.BatGuid,
            FileOffset = fileEnd,
            Length = (uint)MathUtilities.RoundUp(totalBatEntriesFixed * 8, Sizes.OneMiB),
            Flags = RegionFlags.Required
        };
        regionTable.Regions.Add(batRegion.Guid, batRegion);

        fileEnd += batRegion.Length;

        var metadataRegion = new RegionEntry
        {
            Guid = RegionEntry.MetadataRegionGuid,
            FileOffset = fileEnd,
            Length = (uint)Sizes.OneMiB,
            Flags = RegionFlags.Required
        };
        regionTable.Regions.Add(metadataRegion.Guid, metadataRegion);

        fileEnd += metadataRegion.Length;

        stream.Position = 0;
        stream.WriteStruct(fileHeader);

        stream.Position = 64 * Sizes.OneKiB;
        stream.WriteStruct(header1);

        stream.Position = 128 * Sizes.OneKiB;
        stream.WriteStruct(header2);

        stream.Position = 192 * Sizes.OneKiB;
        stream.WriteStruct(regionTable);

        stream.Position = 256 * Sizes.OneKiB;
        stream.WriteStruct(regionTable);

        // Set stream to min size
        if (stream.Length < fileEnd)
        {
            stream.SetLength(fileEnd);
        }

        // Metadata
        var fileParams = new FileParameters
        {
            BlockSize = FileParameters.DefaultFixedBlockSize,
            Flags = FileParametersFlags.LeaveBlocksAllocated,
        };

        var metadataStream = new SubStream(stream, metadataRegion.FileOffset, metadataRegion.Length);

        _ = Metadata.Initialize(metadataStream, fileParams, (ulong)capacity,
            (uint)logicalSectorSize, (uint)physicalSectorSize, null);
    }

    private static async ValueTask InitializeFixedInternalAsync(Stream stream, long capacity, Geometry? geometry, CancellationToken cancellationToken)
    {
        geometry ??= Geometry.FromCapacity(capacity);

        var logicalSectorSize = geometry.Value.BytesPerSector;
        var physicalSectorSize = 4096;
        const uint blockSize = FileParameters.DefaultFixedBlockSize;
        var chunkRatio = 0x800000L * logicalSectorSize / blockSize;
        var dataBlocksCount = MathUtilities.Ceil(capacity, blockSize);
        var sectorBitmapBlocksCount = MathUtilities.Ceil(dataBlocksCount, chunkRatio);
        var totalBatEntriesFixed = dataBlocksCount + sectorBitmapBlocksCount;
        var fileHeader = new FileHeader { Creator = ".NET DiscUtils" };

        long fileEnd = capacity;

        var header1 = new VhdxHeader
        {
            SequenceNumber = 0,
            FileWriteGuid = Guid.NewGuid(),
            DataWriteGuid = Guid.NewGuid(),
            LogGuid = Guid.Empty,
            LogVersion = 0,
            Version = 1,
            LogLength = (uint)Sizes.OneMiB,
            LogOffset = (ulong)fileEnd
        };
        header1.CalcChecksum();

        fileEnd += header1.LogLength;

        var header2 = new VhdxHeader(header1)
        {
            SequenceNumber = 1
        };
        header2.CalcChecksum();

        var regionTable = new RegionTable();

        var batRegion = new RegionEntry
        {
            Guid = RegionEntry.BatGuid,
            FileOffset = fileEnd,
            Length = (uint)MathUtilities.RoundUp(totalBatEntriesFixed * 8, Sizes.OneMiB),
            Flags = RegionFlags.Required
        };
        regionTable.Regions.Add(batRegion.Guid, batRegion);

        fileEnd += batRegion.Length;

        var metadataRegion = new RegionEntry
        {
            Guid = RegionEntry.MetadataRegionGuid,
            FileOffset = fileEnd,
            Length = (uint)Sizes.OneMiB,
            Flags = RegionFlags.Required
        };
        regionTable.Regions.Add(metadataRegion.Guid, metadataRegion);

        fileEnd += metadataRegion.Length;

        stream.Position = 0;
        await stream.WriteStructAsync(fileHeader, cancellationToken).ConfigureAwait(false);

        stream.Position = 64 * Sizes.OneKiB;
        await stream.WriteStructAsync(header1, cancellationToken).ConfigureAwait(false);

        stream.Position = 128 * Sizes.OneKiB;
        await stream.WriteStructAsync(header2, cancellationToken).ConfigureAwait(false);

        stream.Position = 192 * Sizes.OneKiB;
        await stream.WriteStructAsync(regionTable, cancellationToken).ConfigureAwait(false);

        stream.Position = 256 * Sizes.OneKiB;
        await stream.WriteStructAsync(regionTable, cancellationToken).ConfigureAwait(false);

        // Set stream to min size
        if (stream.Length < fileEnd)
        {
            stream.SetLength(fileEnd);
        }

        // Metadata
        var fileParams = new FileParameters
        {
            BlockSize = FileParameters.DefaultFixedBlockSize,
            Flags = FileParametersFlags.LeaveBlocksAllocated,
        };

        var metadataStream = new SubStream(stream, metadataRegion.FileOffset, metadataRegion.Length);

        _ = await Metadata.InitializeAsync(metadataStream, fileParams, (ulong)capacity,
            (uint)logicalSectorSize, (uint)physicalSectorSize, parentLocator: null, cancellationToken).ConfigureAwait(false);
    }

    private static void InitializeDynamicInternal(Stream stream, long capacity, Geometry? geometry, long blockSize)
    {
        if (blockSize < Sizes.OneMiB || blockSize > Sizes.OneMiB * 256 || !MathUtilities.IsPowerOfTwo(blockSize))
        {
            throw new ArgumentOutOfRangeException(nameof(blockSize), blockSize,
                "BlockSize must be a power of 2 between 1MB and 256MB");
        }

        geometry ??= Geometry.FromCapacity(capacity);

        var logicalSectorSize = geometry.Value.BytesPerSector;
        var physicalSectorSize = 4096;
        var chunkRatio = 0x800000L * logicalSectorSize / blockSize;
        var dataBlocksCount = MathUtilities.Ceil(capacity, blockSize);
        var sectorBitmapBlocksCount = MathUtilities.Ceil(dataBlocksCount, chunkRatio);
        var totalBatEntriesDynamic = dataBlocksCount + (dataBlocksCount - 1) / chunkRatio;

        var fileHeader = new FileHeader { Creator = ".NET DiscUtils" };

        var fileEnd = Sizes.OneMiB;

        var header1 = new VhdxHeader
        {
            SequenceNumber = 0,
            FileWriteGuid = Guid.NewGuid(),
            DataWriteGuid = Guid.NewGuid(),
            LogGuid = Guid.Empty,
            LogVersion = 0,
            Version = 1,
            LogLength = (uint)Sizes.OneMiB,
            LogOffset = (ulong)fileEnd
        };
        header1.CalcChecksum();

        fileEnd += header1.LogLength;

        var header2 = new VhdxHeader(header1)
        {
            SequenceNumber = 1
        };
        header2.CalcChecksum();

        var regionTable = new RegionTable();

        var batRegion = new RegionEntry
        {
            Guid = RegionEntry.BatGuid,
            FileOffset = fileEnd,
            Length = (uint)MathUtilities.RoundUp(totalBatEntriesDynamic * 8, Sizes.OneMiB),
            Flags = RegionFlags.Required
        };
        regionTable.Regions.Add(batRegion.Guid, batRegion);

        fileEnd += batRegion.Length;

        var metadataRegion = new RegionEntry
        {
            Guid = RegionEntry.MetadataRegionGuid,
            FileOffset = fileEnd,
            Length = (uint)Sizes.OneMiB,
            Flags = RegionFlags.Required
        };
        regionTable.Regions.Add(metadataRegion.Guid, metadataRegion);

        fileEnd += metadataRegion.Length;

        stream.Position = 0;
        stream.WriteStruct(fileHeader);

        stream.Position = 64 * Sizes.OneKiB;
        stream.WriteStruct(header1);

        stream.Position = 128 * Sizes.OneKiB;
        stream.WriteStruct(header2);

        stream.Position = 192 * Sizes.OneKiB;
        stream.WriteStruct(regionTable);

        stream.Position = 256 * Sizes.OneKiB;
        stream.WriteStruct(regionTable);

        // Set stream to min size
        if (stream.Length < fileEnd)
        {
            stream.SetLength(fileEnd);
        }

        // Metadata
        var fileParams = new FileParameters
        {
            BlockSize = (uint)blockSize,
            Flags = FileParametersFlags.None,
        };

        var metadataStream = new SubStream(stream, metadataRegion.FileOffset, metadataRegion.Length);
        _ = Metadata.Initialize(metadataStream, fileParams, (ulong)capacity,
            (uint)logicalSectorSize, (uint)physicalSectorSize, null);
    }

    private static async ValueTask InitializeDynamicInternalAsync(Stream stream, long capacity, Geometry? geometry, long? blockSize, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!blockSize.HasValue)
        {
            blockSize = FileParameters.DefaultDynamicBlockSize;
        }
        else if (blockSize.Value < Sizes.OneMiB || blockSize.Value > Sizes.OneMiB * 256 || !MathUtilities.IsPowerOfTwo(blockSize.Value))
        {
            throw new ArgumentOutOfRangeException(nameof(blockSize), blockSize.Value,
                "BlockSize must be a power of 2 between 1MB and 256MB");
        }

        geometry ??= Geometry.FromCapacity(capacity);

        var logicalSectorSize = geometry.Value.BytesPerSector;
        var physicalSectorSize = 4096;
        var chunkRatio = 0x800000L * logicalSectorSize / blockSize.Value;
        var dataBlocksCount = MathUtilities.Ceil(capacity, blockSize.Value);
        var sectorBitmapBlocksCount = MathUtilities.Ceil(dataBlocksCount, chunkRatio);
        var totalBatEntriesDynamic = dataBlocksCount + (dataBlocksCount - 1) / chunkRatio;

        var fileHeader = new FileHeader { Creator = ".NET DiscUtils" };

        var fileEnd = Sizes.OneMiB;

        var header1 = new VhdxHeader
        {
            SequenceNumber = 0,
            FileWriteGuid = Guid.NewGuid(),
            DataWriteGuid = Guid.NewGuid(),
            LogGuid = Guid.Empty,
            LogVersion = 0,
            Version = 1,
            LogLength = (uint)Sizes.OneMiB,
            LogOffset = (ulong)fileEnd
        };
        header1.CalcChecksum();

        fileEnd += header1.LogLength;

        var header2 = new VhdxHeader(header1)
        {
            SequenceNumber = 1
        };
        header2.CalcChecksum();

        var regionTable = new RegionTable();

        var batRegion = new RegionEntry
        {
            Guid = RegionEntry.BatGuid,
            FileOffset = fileEnd,
            Length = (uint)MathUtilities.RoundUp(totalBatEntriesDynamic * 8, Sizes.OneMiB),
            Flags = RegionFlags.Required
        };
        regionTable.Regions.Add(batRegion.Guid, batRegion);

        fileEnd += batRegion.Length;

        var metadataRegion = new RegionEntry
        {
            Guid = RegionEntry.MetadataRegionGuid,
            FileOffset = fileEnd,
            Length = (uint)Sizes.OneMiB,
            Flags = RegionFlags.Required
        };
        regionTable.Regions.Add(metadataRegion.Guid, metadataRegion);

        fileEnd += metadataRegion.Length;

        cancellationToken.ThrowIfCancellationRequested();

        stream.Position = 0;
        await stream.WriteStructAsync(fileHeader, cancellationToken).ConfigureAwait(false);

        stream.Position = 64 * Sizes.OneKiB;
        await stream.WriteStructAsync(header1, cancellationToken).ConfigureAwait(false);

        stream.Position = 128 * Sizes.OneKiB;
        await stream.WriteStructAsync(header2, cancellationToken).ConfigureAwait(false);

        stream.Position = 192 * Sizes.OneKiB;
        await stream.WriteStructAsync(regionTable, cancellationToken).ConfigureAwait(false);

        stream.Position = 256 * Sizes.OneKiB;
        await stream.WriteStructAsync(regionTable, cancellationToken).ConfigureAwait(false);

        // Set stream to min size
        if (stream.Length < fileEnd)
        {
            stream.SetLength(fileEnd);
        }

        // Metadata
        var fileParams = new FileParameters
        {
            BlockSize = (uint)blockSize,
            Flags = FileParametersFlags.None,
        };

        var metadataStream = new SubStream(stream, metadataRegion.FileOffset, metadataRegion.Length);

        _ = await Metadata.InitializeAsync(metadataStream, fileParams, (ulong)capacity,
            (uint)logicalSectorSize, (uint)physicalSectorSize, parentLocator: null, cancellationToken).ConfigureAwait(false);
    }

    private static void InitializeDifferencingInternal(Stream stream, DiskImageFile parent,
                                                       string parentAbsolutePath, string parentRelativePath, DateTime parentModificationTimeUtc)
    {
        var logicalSectorSize = parent._metadata.LogicalSectorSize;
        var physicalSectorSize = parent._metadata.PhysicalSectorSize;

        var capacity = parent._metadata.DiskSize;

        uint blockSize = FileParameters.DefaultDifferencingBlockSize;

        if ((capacity & (blockSize - 1)) != 0)
        {
            blockSize = parent._metadata.FileParameters.BlockSize;
        }

        var chunkRatio = 0x800000L * logicalSectorSize / blockSize;
        var dataBlocksCount = MathUtilities.Ceil((long)capacity, blockSize);
        var sectorBitmapBlocksCount = MathUtilities.Ceil(dataBlocksCount, chunkRatio);
        var totalBatEntriesDynamic = dataBlocksCount + (dataBlocksCount - 1) / chunkRatio;

        var fileHeader = new FileHeader { Creator = ".NET DiscUtils" };

        var fileEnd = Sizes.OneMiB;

        var header1 = new VhdxHeader
        {
            SequenceNumber = 0,
            FileWriteGuid = Guid.NewGuid(),
            DataWriteGuid = Guid.NewGuid(),
            LogGuid = Guid.Empty,
            LogVersion = 0,
            Version = 1,
            LogLength = (uint)Sizes.OneMiB,
            LogOffset = (ulong)fileEnd
        };
        header1.CalcChecksum();

        fileEnd += header1.LogLength;

        var header2 = new VhdxHeader(header1)
        {
            SequenceNumber = 1
        };
        header2.CalcChecksum();

        var regionTable = new RegionTable();

        var batRegion = new RegionEntry
        {
            Guid = RegionEntry.BatGuid,
            FileOffset = fileEnd,
            Length = (uint)MathUtilities.RoundUp(totalBatEntriesDynamic * 8, Sizes.OneMiB),
            Flags = RegionFlags.Required
        };
        regionTable.Regions.Add(batRegion.Guid, batRegion);

        fileEnd += batRegion.Length;

        var metadataRegion = new RegionEntry
        {
            Guid = RegionEntry.MetadataRegionGuid,
            FileOffset = fileEnd,
            Length = (uint)Sizes.OneMiB,
            Flags = RegionFlags.Required
        };
        regionTable.Regions.Add(metadataRegion.Guid, metadataRegion);

        fileEnd += metadataRegion.Length;

        stream.Position = 0;
        stream.WriteStruct(fileHeader);

        stream.Position = 64 * Sizes.OneKiB;
        stream.WriteStruct(header1);

        stream.Position = 128 * Sizes.OneKiB;
        stream.WriteStruct(header2);

        stream.Position = 192 * Sizes.OneKiB;
        stream.WriteStruct(regionTable);

        stream.Position = 256 * Sizes.OneKiB;
        stream.WriteStruct(regionTable);

        // Set stream to min size
        if (stream.Length < fileEnd)
        {
            stream.SetLength(fileEnd);
        }

        // Metadata
        var fileParams = new FileParameters
        {
            BlockSize = blockSize,
            Flags = FileParametersFlags.HasParent,
        };
        var parentLocator = new ParentLocator(parent._header.DataWriteGuid.ToString("b"), parentRelativePath, parentAbsolutePath);

        var metadataStream = new SubStream(stream, metadataRegion.FileOffset, metadataRegion.Length);
        _ = Metadata.Initialize(metadataStream, fileParams, capacity,
            logicalSectorSize, physicalSectorSize, parentLocator);
    }

    private static async ValueTask InitializeDifferencingInternalAsync(Stream stream,
                                                                       DiskImageFile parent,
                                                                       string parentAbsolutePath,
                                                                       string parentRelativePath,
                                                                       DateTime parentModificationTimeUtc,
                                                                       CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var logicalSectorSize = parent._metadata.LogicalSectorSize;
        var physicalSectorSize = parent._metadata.PhysicalSectorSize;

        var capacity = parent._metadata.DiskSize;

        uint blockSize = FileParameters.DefaultDifferencingBlockSize;

        if ((capacity & (blockSize - 1)) != 0)
        {
            blockSize = parent._metadata.FileParameters.BlockSize;
        }

        var chunkRatio = 0x800000L * logicalSectorSize / blockSize;
        var dataBlocksCount = MathUtilities.Ceil((long)capacity, blockSize);
        var sectorBitmapBlocksCount = MathUtilities.Ceil(dataBlocksCount, chunkRatio);
        var totalBatEntriesDynamic = dataBlocksCount + (dataBlocksCount - 1) / chunkRatio;

        var fileHeader = new FileHeader { Creator = ".NET DiscUtils" };

        var fileEnd = Sizes.OneMiB;

        var header1 = new VhdxHeader
        {
            SequenceNumber = 0,
            FileWriteGuid = Guid.NewGuid(),
            DataWriteGuid = Guid.NewGuid(),
            LogGuid = Guid.Empty,
            LogVersion = 0,
            Version = 1,
            LogLength = (uint)Sizes.OneMiB,
            LogOffset = (ulong)fileEnd
        };
        header1.CalcChecksum();

        fileEnd += header1.LogLength;

        var header2 = new VhdxHeader(header1)
        {
            SequenceNumber = 1
        };
        header2.CalcChecksum();

        var regionTable = new RegionTable();

        var batRegion = new RegionEntry
        {
            Guid = RegionEntry.BatGuid,
            FileOffset = fileEnd,
            Length = (uint)MathUtilities.RoundUp(totalBatEntriesDynamic * 8, Sizes.OneMiB),
            Flags = RegionFlags.Required
        };

        regionTable.Regions.Add(batRegion.Guid, batRegion);

        fileEnd += batRegion.Length;

        var metadataRegion = new RegionEntry
        {
            Guid = RegionEntry.MetadataRegionGuid,
            FileOffset = fileEnd,
            Length = (uint)Sizes.OneMiB,
            Flags = RegionFlags.Required
        };

        regionTable.Regions.Add(metadataRegion.Guid, metadataRegion);

        fileEnd += metadataRegion.Length;

        cancellationToken.ThrowIfCancellationRequested();

        stream.Position = 0;
        await stream.WriteStructAsync(fileHeader, cancellationToken).ConfigureAwait(false);

        stream.Position = 64 * Sizes.OneKiB;
        await stream.WriteStructAsync(header1, cancellationToken).ConfigureAwait(false);

        stream.Position = 128 * Sizes.OneKiB;
        await stream.WriteStructAsync(header2, cancellationToken).ConfigureAwait(false);

        stream.Position = 192 * Sizes.OneKiB;
        await stream.WriteStructAsync(regionTable, cancellationToken).ConfigureAwait(false);

        stream.Position = 256 * Sizes.OneKiB;
        await stream.WriteStructAsync(regionTable, cancellationToken).ConfigureAwait(false);

        // Set stream to min size
        if (stream.Length < fileEnd)
        {
            stream.SetLength(fileEnd);
        }

        // Metadata
        var fileParams = new FileParameters
        {
            BlockSize = blockSize,
            Flags = FileParametersFlags.HasParent,
        };
        var parentLocator = new ParentLocator(parent._header.DataWriteGuid.ToString("b"), parentRelativePath, parentAbsolutePath);

        var metadataStream = new SubStream(stream, metadataRegion.FileOffset, metadataRegion.Length);

        await Metadata.InitializeAsync(metadataStream, fileParams, capacity,
            logicalSectorSize, physicalSectorSize, parentLocator, cancellationToken).ConfigureAwait(false);
    }

    private void Initialize()
    {
        if (_fileStream.Length < Sizes.OneMiB)
        {
            throw new IOException("Invalid VHDX file - truncated header section");
        }

        _fileStream.Position = 0;
        var fileHeader = _fileStream.ReadStruct<FileHeader>();
        if (!fileHeader.IsValid)
        {
            throw new IOException("Invalid VHDX file - file signature mismatch");
        }

        ReadHeaders();

        ValidateLogRegion();

        try
        {
            var fileWriteGuidUpdated = ReplayLog();

            _freeSpace = new FreeSpaceTable(_logicalStream.Length);
            _freeSpace.Reserve(0, Sizes.OneMiB);
            _freeSpace.Reserve((long)_header.LogOffset, _header.LogLength);

            ReadRegionTable();

            ReadMetadata();

            _batStream = OpenRegion(RegionTable.BatGuid);

            _freeSpace.Reserve(BatControlledFileExtents());

            // Indicate the file is open for modification if not already updated prior to log replay.
            if (_fileStream.CanWrite && !fileWriteGuidUpdated)
            {
                _header.FileWriteGuid = Guid.NewGuid();
                WriteHeader();
            }
        }
        catch
        {
            if (_logicalStream != null && !ReferenceEquals(_logicalStream, _fileStream))
            {
                _logicalStream.Dispose();
                _logicalStream = null;
            }

            throw;
        }
    }

    private List<StreamExtent> BatControlledFileExtents()
    {
        _batStream.Position = 0;
        var batData = _batStream.ReadExactly((int)_batStream.Length);
        uint blockSize = _metadata.FileParameters.BlockSize;
        long chunkSize = (1L << 23) * _metadata.LogicalSectorSize;
        int chunkRatio = (int)(chunkSize / blockSize);

        var extents = new List<StreamExtent>();
        for (var i = 0; i < batData.Length; i += 8)
        {
            var entry = EndianUtilities.ToUInt64LittleEndian(batData, i);
            var filePos = (long)((entry >> 20) & 0xFFFFFFFFFFF) * Sizes.OneMiB;
            if (filePos != 0)
            {
                if (i % ((chunkRatio + 1) * 8) == chunkRatio * 8)
                {
                    // This is a sector bitmap block (always 1MB in size)
                    extents.Add(new StreamExtent(filePos, Sizes.OneMiB));
                }
                else
                {
                    extents.Add(new StreamExtent(filePos, blockSize));
                }
            }
        }

        extents.Sort();

        return extents;
    }

    private void ReadMetadata()
    {
        var regionStream = OpenRegion(RegionTable.MetadataRegionGuid);
        _metadata = new Metadata(regionStream);
    }

    private void ValidateLogRegion()
    {
        var fileLength = (ulong)_fileStream.Length;

        if (_header.LogOffset % (ulong)Sizes.OneMiB != 0
            || _header.LogLength % (uint)Sizes.OneMiB != 0
            || _header.LogOffset > (ulong)long.MaxValue
            || _header.LogOffset > fileLength
            || _header.LogLength > fileLength - _header.LogOffset)
        {
            throw new IOException("Invalid VHDX file - invalid log region location or length");
        }

        if (_header.LogGuid != Guid.Empty)
        {
            if (_header.LogVersion != 0
                || _header.LogOffset < (ulong)Sizes.OneMiB
                || _header.LogLength < (uint)Sizes.OneMiB)
            {
                throw new IOException("Invalid VHDX file - invalid active log configuration");
            }
        }
        else if ((_header.LogLength != 0 || _header.LogOffset != 0)
                 && _header.LogOffset < (ulong)Sizes.OneMiB)
        {
            throw new IOException("Invalid VHDX file - log offset overlaps VHDX header section");
        }
    }

    private bool ReplayLog()
    {
        _logicalStream = _fileStream;

        // If log is empty, skip.
        if (_header.LogGuid == Guid.Empty)
        {
            return false;
        }

        var activeLogSequence = FindActiveLogSequence();

        if (activeLogSequence == null || activeLogSequence.Count == 0)
        {
            throw new IOException("Unable to replay VHDX log, suspected corrupt VHDX file");
        }

        var head = activeLogSequence.Head;
        if (head.FlushedFileOffset > (ulong)_logicalStream.Length)
        {
            throw new IOException("truncated VHDX file found while replaying log");
        }

        if (head.LastFileOffset < (ulong)Sizes.OneMiB
            || head.LastFileOffset % (ulong)Sizes.OneMiB != 0
            || head.LastFileOffset > (ulong)long.MaxValue)
        {
            throw new IOException("Invalid LastFileOffset in VHDX log");
        }

        var logStart = _header.LogOffset;
        var logEnd = _header.LogOffset + _header.LogLength;
        var hasDescriptorUpdates = false;

        foreach (var logEntry in activeLogSequence)
        {
            if (logEntry.LogGuid != _header.LogGuid)
            {
                throw new IOException("Invalid log entry in VHDX log, suspected corrupt VHDX file");
            }

            if (logEntry.IsEmpty)
            {
                continue;
            }

            hasDescriptorUpdates = true;
            var maxTargetEnd = Math.Max(
                (ulong)_logicalStream.Length,
                Math.Max(logEntry.LastFileOffset, head.LastFileOffset));

            foreach (var extent in logEntry.ModifiedExtents)
            {
                if (extent.Count == 0)
                {
                    continue;
                }

                var extentStart = extent.Offset;
                var extentEnd = extentStart + extent.Count;

                // Descriptors must not overwrite the file identifier / VHDX headers [0, 192 KiB)
                // or overlap the log region itself, nor exceed the logged file boundary.
                if (extentStart < (ulong)(192 * Sizes.OneKiB)
                    || extentEnd > maxTargetEnd
                    || (extentStart < logEnd && extentEnd > logStart))
                {
                    throw new IOException("Invalid descriptor target range in VHDX log");
                }
            }
        }

        var lastFileOffset = (long)head.LastFileOffset;
        var needsExtension = _logicalStream.Length < lastFileOffset;

        if (!_fileStream.CanWrite)
        {
            if (hasDescriptorUpdates || needsExtension)
            {
                var replayStream = new SnapshotStream(_fileStream, Ownership.None);
                replayStream.Snapshot();
                _logicalStream = replayStream;

                foreach (var logEntry in activeLogSequence)
                {
                    if (!logEntry.IsEmpty)
                    {
                        logEntry.Replay(_logicalStream);
                    }
                }

                if (_logicalStream.Length < lastFileOffset)
                {
                    _logicalStream.SetLength(lastFileOffset);
                }
            }

            return false;
        }

        // Per MS-VHDX sections 2.2.2 and 2.3.3, update FileWriteGuid before modifying the file
        // while preserving the active LogGuid until replay and durable flush succeed.
        _header.FileWriteGuid = Guid.NewGuid();
        WriteHeader();

        foreach (var logEntry in activeLogSequence)
        {
            if (!logEntry.IsEmpty)
            {
                logEntry.Replay(_logicalStream);
            }
        }

        if (_logicalStream.Length < lastFileOffset)
        {
            _logicalStream.SetLength(lastFileOffset);
        }

        FlushDurable(_logicalStream);

        _header.LogGuid = Guid.Empty;
        WriteHeader();
        return true;
    }

    private LogSequence FindActiveLogSequence()
    {
        if (_header.LogGuid == Guid.Empty
            || _header.LogLength == 0
            || _header.LogLength % Sizes.OneMiB != 0
            || _header.LogOffset < (ulong)Sizes.OneMiB
            || _header.LogOffset % (ulong)Sizes.OneMiB != 0
            || _header.LogOffset > (ulong)_fileStream.Length
            || _header.LogLength > (ulong)_fileStream.Length - _header.LogOffset)
        {
            return new LogSequence();
        }

        var readOnlyFileView = SparseStream.ReadOnly(SparseStream.FromStream(_fileStream, Ownership.None), Ownership.None);
        using var logStream =
            new CircularStream(new SubStream(readOnlyFileView, (long)_header.LogOffset, _header.LogLength),
                Ownership.Dispose);

        var logLength = logStream.Length;
        var validEntries = new Dictionary<long, LogEntry>();

        for (long offset = 0; offset < logLength;)
        {
            logStream.Position = offset;
            if (LogEntry.TryRead(logStream, _header.LogGuid, out var logEntry))
            {
                if (logEntry.LogGuid == _header.LogGuid)
                {
                    validEntries[offset] = logEntry;
                }

                offset += logEntry.EntryLength;
            }
            else
            {
                offset += LogEntry.LogSectorSize;
            }
        }

        var candidateActiveSequence = new LogSequence();

        foreach (var headCandidate in validEntries.Values)
        {
            if (candidateActiveSequence.Count > 0
                && headCandidate.SequenceNumber <= candidateActiveSequence.Head.SequenceNumber)
            {
                continue;
            }

            if (TryBuildSequenceToHead(validEntries, headCandidate, logLength, out var sequence))
            {
                candidateActiveSequence = sequence;
            }
        }

        return candidateActiveSequence;
    }

    private static bool TryBuildSequenceToHead(
        Dictionary<long, LogEntry> validEntries,
        LogEntry headCandidate,
        long logLength,
        out LogSequence sequence)
    {
        sequence = new LogSequence();
        long pos = headCandidate.Tail;
        long totalBytes = 0;

        while (validEntries.TryGetValue(pos, out var current))
        {
            if (sequence.Count > 0)
            {
                var prevSeq = sequence.Head.SequenceNumber;
                if (prevSeq == ulong.MaxValue || current.SequenceNumber != prevSeq + 1)
                {
                    return false;
                }
            }

            totalBytes += current.EntryLength;
            if (totalBytes > logLength)
            {
                return false;
            }

            sequence.Add(current);

            if (current.Position == headCandidate.Position)
            {
                return true;
            }

            pos = (current.Position + current.EntryLength) % logLength;
        }

        return false;
    }

    private void ReadRegionTable()
    {
        _logicalStream.Position = 192 * Sizes.OneKiB;
        _regionTable = _logicalStream.ReadStruct<RegionTable>();
        if (!_regionTable.IsValid)
        {
            _logicalStream.Position = 256 * Sizes.OneKiB;
            _regionTable = _logicalStream.ReadStruct<RegionTable>();
            if (!_regionTable.IsValid)
            {
                throw new IOException("Invalid VHDX file - no valid region tables found");
            }
        }

        foreach (var entry in _regionTable.Regions.Values)
        {
            if ((entry.Flags & RegionFlags.Required) != 0)
            {
                if (entry.Guid != RegionTable.BatGuid && entry.Guid != RegionTable.MetadataRegionGuid)
                {
                    throw new IOException("Invalid VHDX file - unrecognised required region");
                }
            }

            _freeSpace.Reserve(entry.FileOffset, entry.Length);
        }
    }

    private void ReadHeaders()
    {
        _activeHeader = 0;

        _fileStream.Position = 64 * Sizes.OneKiB;
        var vhdxHeader1 = _fileStream.ReadStruct<VhdxHeader>();
        if (vhdxHeader1.IsValid)
        {
            _header = vhdxHeader1;
            _activeHeader = 1;
        }

        _fileStream.Position = 128 * Sizes.OneKiB;
        var vhdxHeader2 = _fileStream.ReadStruct<VhdxHeader>();
        if (vhdxHeader2.IsValid && (_activeHeader == 0 || _header.SequenceNumber < vhdxHeader2.SequenceNumber))
        {
            _header = vhdxHeader2;
            _activeHeader = 2;
        }

        if (_activeHeader == 0)
        {
            throw new IOException("Invalid VHDX file - no valid VHDX headers found");
        }
    }

    private static void FlushDurable(Stream stream)
    {
        if (stream is SparseStream sparse)
        {
            sparse.Flush(flushToDisk: true);
        }
        else
        {
            // Do not dispose: a non-owning SparseWrapperStream issues an extra parameterless Flush() on Dispose.
            SparseStream.FromStream(stream, Ownership.None).Flush(flushToDisk: true);
        }
    }

    private void WriteHeader()
    {
        int firstTarget;
        long firstPos;
        int secondTarget;
        long secondPos;

        if (_activeHeader == 1)
        {
            firstTarget = 2;
            firstPos = 128 * Sizes.OneKiB;
            secondTarget = 1;
            secondPos = 64 * Sizes.OneKiB;
        }
        else
        {
            firstTarget = 1;
            firstPos = 64 * Sizes.OneKiB;
            secondTarget = 2;
            secondPos = 128 * Sizes.OneKiB;
        }

        var firstHeader = new VhdxHeader(_header)
        {
            SequenceNumber = checked(_header.SequenceNumber + 1)
        };
        firstHeader.CalcChecksum();

        _fileStream.Position = firstPos;
        _fileStream.WriteStruct(firstHeader);
        FlushDurable(_fileStream);

        _header = firstHeader;
        _activeHeader = firstTarget;

        var secondHeader = new VhdxHeader(_header)
        {
            SequenceNumber = checked(_header.SequenceNumber + 1)
        };
        secondHeader.CalcChecksum();

        _fileStream.Position = secondPos;
        _fileStream.WriteStruct(secondHeader);
        FlushDurable(_fileStream);

        _header = secondHeader;
        _activeHeader = secondTarget;
    }

    /// <summary>
    /// Gets the locations of the parent file.
    /// </summary>
    /// <param name="fileLocator">The file locator to use.</param>
    /// <returns>Array of candidate file locations.</returns>
    private IEnumerable<string> GetParentLocations(FileLocator fileLocator)
    {
        if (!NeedsParent)
        {
            throw new InvalidOperationException("Only differencing disks contain parent locations");
        }

        // Use working directory by default
        fileLocator ??= new LocalFileLocator(string.Empty, useAsync: false);

        var locator = _metadata.ParentLocator;

        if (locator.Entries.TryGetValue("relative_path", out var value))
        {
            yield return fileLocator.ResolveRelativePath(value.Replace('\\', Path.DirectorySeparatorChar));
        }

        if (locator.Entries.TryGetValue("volume_path", out value))
        {
            yield return value.Replace('\\', Path.DirectorySeparatorChar);
        }

        if (locator.Entries.TryGetValue("absolute_win32_path", out value))
        {
            yield return value.Replace('\\', Path.DirectorySeparatorChar);
        }
    }
}