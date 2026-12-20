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
using System.Collections.Generic;
using System.IO;
using DiscUtils.Streams;
using DiscUtils.Vfs;

namespace DiscUtils.Ext;

/// <summary>
/// Read-only access to ext file system.
/// </summary>
/// <remarks>
/// The reader exposes the stored filesystem without loading or replaying the journal.
/// Pending recovery can leave this view stale or inconsistent. Opening checks the internal
/// journal inode and its first mapping, but does not require readable or valid journal contents.
/// Successful opening does not establish that recovery is possible.
/// <see cref="DiscFileSystem.Size"/> excludes filesystem metadata and the internal journal.
/// <see cref="DiscFileSystem.AvailableSpace"/> includes free blocks reserved for privileged users.
/// </remarks>
public sealed class ExtFileSystem : VfsFileSystemFacade, IUnixFileSystem, IClusterBasedFileSystem
{
    /// <summary>Size in bytes of a filesystem block, the unit of ext allocation mappings.</summary>
    public long ClusterSize
        => GetRealFileSystem<VfsExtFileSystem>().ClusterSize;

    /// <summary>Total filesystem blocks, including metadata blocks.</summary>
    public long TotalClusters
        => GetRealFileSystem<VfsExtFileSystem>().TotalClusters;

    /// <inheritdoc />
    public int SectorSize
        => GetRealFileSystem<VfsExtFileSystem>().SectorSize;

    /// <summary>Total sectors spanned by the filesystem, including metadata.</summary>
    public long TotalSectors
        => GetRealFileSystem<VfsExtFileSystem>().TotalSectors;

    /// <summary>
    /// Initializes a new instance of the ExtFileSystem class.
    /// </summary>
    /// <param name="stream">The stream containing the ext file system.</param>
    public ExtFileSystem(Stream stream)
        : base(new VfsExtFileSystem(stream, null)) { }

    /// <summary>
    /// Initializes a new instance of the ExtFileSystem class.
    /// </summary>
    /// <param name="stream">The stream containing the ext file system.</param>
    /// <param name="parameters">Generic file system parameters. An explicit file name encoding also
    /// determines how the volume label is decoded.</param>
    public ExtFileSystem(Stream stream, FileSystemParameters parameters)
        : base(new VfsExtFileSystem(stream, parameters)) { }

    /// <summary>
    /// Retrieves Unix-specific information about a file or directory.
    /// </summary>
    /// <param name="path">Path to the file or directory.</param>
    /// <returns>Information about the owner, group, permissions and type of the
    /// file or directory.</returns>
    public UnixFileSystemInfo GetUnixFileInfo(string path) =>
        GetRealFileSystem<VfsExtFileSystem>().GetUnixFileInfo(path);

    /// <summary>
    /// Converts a file name to the extents containing its data.
    /// </summary>
    /// <param name="path">The path to inspect.</param>
    /// <returns>The file extents, as absolute byte positions in the underlying stream.</returns>
    /// <remarks>Use this method with caution - not all file systems will store all bytes
    /// directly in extents.  Files may be compressed, sparse or encrypted.  This method
    /// merely indicates where file data is stored, not what's stored.</remarks>
    public IEnumerable<StreamExtent> PathToExtents(string path)
        => GetRealFileSystem<VfsExtFileSystem>().PathToExtents(path);

    public long ClusterToOffset(long cluster)
        => GetRealFileSystem<VfsExtFileSystem>().ClusterToOffset(cluster);

    public long OffsetToCluster(long offset)
        => GetRealFileSystem<VfsExtFileSystem>().OffsetToCluster(offset);

    public IEnumerable<Range<long, long>> PathToClusters(string path)
        => GetRealFileSystem<VfsExtFileSystem>().PathToClusters(path);

    public long GetAllocatedClustersCount(string path)
        => GetRealFileSystem<VfsExtFileSystem>().GetAllocatedClustersCount(path);

    /// <summary>
    /// Queries allocation of a filesystem block using its allocation bitmap.
    /// On bigalloc volumes all blocks in the same allocation unit share the result.
    /// </summary>
    /// <param name="block">Filesystem block number, in the same units as <see cref="ClusterSize"/>.</param>
    /// <returns>True when the allocation unit is allocated or reserved for filesystem metadata.</returns>
    /// <remarks>
    /// Stored bitmaps are checked when read if the filesystem enables metadata checksums.
    /// Block bitmaps in uninitialized groups with verified group descriptors use known metadata reservations.
    /// The result describes on-disk allocation state without journal replay or file ownership.
    /// </remarks>
    /// <exception cref="System.ArgumentOutOfRangeException">The block is outside the filesystem.</exception>
    /// <exception cref="IOException">The bitmap or its requested metadata allocation is invalid.</exception>
    public bool IsBlockAllocated(long block) => GetRealFileSystem<VfsExtFileSystem>().IsBlockAllocated(block);

    /// <summary>Queries allocation of a numeric inode using its allocation bitmap.</summary>
    /// <param name="inodeNumber">A one-based inode number, as returned by <see cref="GetUnixFileInfo"/>.</param>
    /// <returns>True when the inode is marked allocated.</returns>
    /// <remarks>
    /// Stored bitmaps are checked when read if the filesystem enables metadata checksums.
    /// Inode bitmaps in uninitialized groups with verified group descriptors are treated as empty.
    /// The result describes allocation state independently of inode contents and directory links.
    /// </remarks>
    /// <exception cref="System.ArgumentOutOfRangeException">The inode number is outside the filesystem.</exception>
    /// <exception cref="IOException">The bitmap or its requested reserved inode allocation is invalid.</exception>
    public bool IsInodeAllocated(long inodeNumber) => GetRealFileSystem<VfsExtFileSystem>().IsInodeAllocated(inodeNumber);

    internal static bool Detect(Stream stream)
    {
        if (stream.Length < 2048)
        {
            return false;
        }

        stream.Position = 1024;
        Span<byte> superblockData = stackalloc byte[1024];
        stream.ReadExactly(superblockData);

        // Discovery identifies the format by magic. Opening validates the full superblock.
        return EndianUtilities.ToUInt16LittleEndian(superblockData[56..]) == SuperBlock.Ext2Magic;
    }
}
