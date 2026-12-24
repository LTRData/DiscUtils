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
/// Volumes advertising ENCRYPT cannot be opened. Even if that feature was cleared,
/// an inode marked encrypted cannot supply directory names, regular file contents
/// or symbolic link targets. Resolving a path through such a directory or link
/// raises <see cref="NotSupportedException"/>. Directly accessible inode metadata,
/// physical allocation and stored attributes remain available independently.
/// <para/>
/// On unencrypted ext4 CASEFOLD volumes, ordinary pathname lookup uses Unicode 12.1
/// case folding and canonical decomposition only in directories marked for folding.
/// Enumeration preserves displayed spelling. Search patterns match that spelling
/// case-sensitively. Raw path components always require exact stored bytes.
/// Strict folded directories reject malformed UTF-8 components even when raw
/// enumeration can return their bytes. Stored symbolic link targets use each
/// target directory's matching rules, including when traversed by a raw API.
/// <para/>
/// The reader exposes the stored filesystem without loading or replaying the journal.
/// Pending recovery can leave this view stale or inconsistent. Opening checks the internal
/// journal inode and its first mapping, but does not require readable or valid journal contents.
/// Successful opening does not establish that recovery is possible.
/// Opening an fs-verity regular file checks its descriptor and expected tree layout.
/// Reads verify requested Merkle units against the recorded root and check EOF padding when
/// accessing the final filesystem block. On failure a verified prefix may have been copied to
/// the destination. Signatures are not checked and no authenticity guarantee is provided.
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

    /// <summary>Lists immediate stored names after validating the complete directory, without loading child inodes.</summary>
    /// <param name="components">Root-relative byte components in order. An empty list denotes the root.</param>
    /// <returns>A repeatable listing in directory order, excluding dot and dot-dot.</returns>
    /// <remarks>Each component is a literal name of 1–255 bytes. Backslash and wildcards are ordinary bytes.
    /// Matching requires the original bytes even in folded directories. Do not use these names directly as host paths.</remarks>
    /// <exception cref="ArgumentNullException">The list is null.</exception>
    /// <exception cref="ArgumentException">A component is null, empty, too long, dot, dot-dot, contains NUL or slash,
    /// or is invalid UTF-8 in a strict folded directory.</exception>
    /// <exception cref="DirectoryNotFoundException">The directory or an ancestor is missing or is not a directory.</exception>
    /// <exception cref="NotSupportedException">The path requires following a symbolic link
    /// or reading encrypted directory names.</exception>
    /// <exception cref="IOException">Required filesystem metadata could not be read or validated.</exception>
    public IEnumerable<ExtDirectoryEntry> GetRawDirectoryEntries(IReadOnlyList<byte[]> components)
        => GetRealFileSystem<VfsExtFileSystem>().GetRawDirectoryEntries(components);

    /// <summary>Reads inode metadata using exact stored filename bytes.</summary>
    /// <param name="components">Root-relative byte components in order. An empty list denotes the root.</param>
    /// <returns>A detached metadata snapshot.</returns>
    /// <remarks>Each component is a literal name of 1–255 bytes. Backslash and wildcards are ordinary bytes.
    /// Matching requires the original bytes even in folded directories. Do not use these names directly as host paths.</remarks>
    /// <exception cref="ArgumentNullException">The list is null.</exception>
    /// <exception cref="ArgumentException">A component is null, empty, too long, dot, dot-dot, contains NUL or slash,
    /// or is invalid UTF-8 in a strict folded directory.</exception>
    /// <exception cref="DirectoryNotFoundException">A parent is missing or is not a directory.</exception>
    /// <exception cref="FileNotFoundException">The final name is missing.</exception>
    /// <exception cref="NotSupportedException">The path requires following a symbolic link
    /// or reading encrypted directory names.</exception>
    /// <exception cref="IOException">Required filesystem metadata could not be read or validated.</exception>
    public ExtFileMetadata GetRawFileInfo(IReadOnlyList<byte[]> components)
        => GetRealFileSystem<VfsExtFileSystem>().GetRawFileInfo(components);

#nullable enable annotations
    private bool _disposed;

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        _disposed = true;
        base.Dispose(disposing);
    }

    private VfsExtFileSystem OpenFileSystem
        => _disposed ? throw new ObjectDisposedException(nameof(ExtFileSystem)) : GetRealFileSystem<VfsExtFileSystem>();

    /// <summary>Reads the stored multiple mount protection record without acquiring or updating it.</summary>
    /// <returns>An independent snapshot, or null if the filesystem does not advertise MMP.</returns>
    /// <remarks>
    /// Reads the record afresh on each call. This operation checks its location against static group
    /// metadata, its magic and any required checksum. Allocation is checked separately by
    /// <see cref="IsBlockAllocated"/>. No sequence value establishes that the filesystem is safe to write.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">This filesystem has been disposed.</exception>
    /// <exception cref="IOException">The record could not be located, read or validated.</exception>
    public ExtMultiMountProtectionInfo? GetMultiMountProtectionInfo()
        => OpenFileSystem.GetMultiMountProtectionInfo();

    /// <summary>Reads one exact stored occurrence without resolving its path or following duplicate keys.</summary>
    /// <param name="attribute">A descriptor returned by <see cref="GetExtendedAttributeNamesNoFollow"/>
    /// or <see cref="GetRawExtendedAttributeNamesNoFollow"/> on this instance.</param>
    /// <returns>A copy of the stored bytes, including any untranslated ACL, possibly empty.</returns>
    /// <exception cref="ArgumentNullException">The descriptor is null.</exception>
    /// <exception cref="ArgumentException">The descriptor belongs to another instance.</exception>
    /// <exception cref="ObjectDisposedException">This filesystem has been disposed.</exception>
    /// <exception cref="IOException">The selected value is invalid or unreadable.</exception>
    public byte[] GetExtendedAttribute(ExtExtendedAttributeInfo attribute)
        => OpenFileSystem.GetAttribute(attribute);

    /// <summary>Lists stored ext attribute names without reading value inodes or following a final symbolic link.</summary>
    /// <param name="path">Filesystem path. A trailing separator requires directory resolution.</param>
    /// <returns>A read-only snapshot in storage order, inode first. Retrieve each occurrence with <see cref="GetExtendedAttribute"/>.</returns>
    /// <remarks>Intermediate links are followed. Includes privileged data without permission checks or ACL translation.</remarks>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="DirectoryNotFoundException">A parent directory could not be resolved.</exception>
    /// <exception cref="FileNotFoundException">The final entry is missing.</exception>
    /// <exception cref="IOException">Required metadata is invalid or unreadable.</exception>
    /// <exception cref="ObjectDisposedException">This filesystem has been disposed.</exception>
    public IReadOnlyList<ExtExtendedAttributeInfo> GetExtendedAttributeNamesNoFollow(string path)
        => OpenFileSystem.ListAttributeNames(path ?? throw new ArgumentNullException(nameof(path)), null);

    /// <summary>Lists stored ext attribute names without reading value inodes or following a final symbolic link.</summary>
    /// <param name="components">Literal root-relative filename bytes as in <see cref="GetRawFileInfoNoFollow"/>. Empty denotes root.</param>
    /// <returns>A read-only snapshot in storage order, inode first. Retrieve each occurrence with <see cref="GetExtendedAttribute"/>.</returns>
    /// <remarks>Intermediate links are followed. Includes privileged data without permission checks or ACL translation.</remarks>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="ArgumentException">Invalid path component.</exception>
    /// <exception cref="DirectoryNotFoundException">A parent directory could not be resolved.</exception>
    /// <exception cref="FileNotFoundException">The final entry is missing.</exception>
    /// <exception cref="IOException">Required metadata is invalid or unreadable.</exception>
    /// <exception cref="ObjectDisposedException">This filesystem has been disposed.</exception>
    public IReadOnlyList<ExtExtendedAttributeInfo> GetRawExtendedAttributeNamesNoFollow(IReadOnlyList<byte[]> components)
        => OpenFileSystem.ListAttributeNames(null, components);

    /// <summary>Lists stored ext attributes without following a final symbolic link.</summary>
    /// <param name="path">Filesystem path. A trailing separator requires directory resolution.</param>
    /// <returns>A read-only snapshot in storage order, inode first. A key present in both stores occurs twice.</returns>
    /// <remarks>Intermediate links are followed. Includes privileged data without permission checks or ACL translation.</remarks>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="DirectoryNotFoundException">A parent directory could not be resolved.</exception>
    /// <exception cref="FileNotFoundException">The final entry is missing.</exception>
    /// <exception cref="IOException">Required metadata is invalid or unreadable.</exception>
    /// <exception cref="NotSupportedException">Distinct value inodes exceed 16 MiB in total.
    /// Enumerate names and call <see cref="GetExtendedAttribute"/> on each descriptor to retrieve every occurrence.</exception>
    public IReadOnlyList<ExtExtendedAttribute> GetExtendedAttributesNoFollow(string path)
        => GetRealFileSystem<VfsExtFileSystem>().ListAttributes(path ?? throw new ArgumentNullException(nameof(path)), null);

    /// <summary>Reads a stored ext attribute without following a final symbolic link.</summary>
    /// <param name="path">Filesystem path. A trailing separator requires directory resolution.</param>
    /// <param name="nameIndex">Stored namespace index.</param>
    /// <param name="name">Literal suffix of 0–255 bytes without a namespace prefix or NUL.</param>
    /// <returns>A copy of the value, possibly empty, or null for a missing key. An inode entry takes precedence.</returns>
    /// <remarks>Intermediate links are followed. Includes privileged data without permission checks or ACL translation.</remarks>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="ArgumentException">Invalid attribute suffix.</exception>
    /// <exception cref="DirectoryNotFoundException">A parent directory could not be resolved.</exception>
    /// <exception cref="FileNotFoundException">The final entry is missing.</exception>
    /// <exception cref="IOException">Required metadata is invalid or unreadable.</exception>
    public byte[]? GetExtendedAttributeNoFollow(string path, byte nameIndex, byte[] name)
        => GetRealFileSystem<VfsExtFileSystem>().GetAttribute(path ?? throw new ArgumentNullException(nameof(path)), null, nameIndex, name);

    /// <summary>Lists stored ext attributes without following a final symbolic link.</summary>
    /// <param name="components">Literal root-relative filename bytes as in <see cref="GetRawFileInfoNoFollow"/>. Empty denotes root.</param>
    /// <returns>A read-only snapshot in storage order, inode first. A key present in both stores occurs twice.</returns>
    /// <remarks>Intermediate links are followed. Includes privileged data without permission checks or ACL translation.</remarks>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="ArgumentException">Invalid path component.</exception>
    /// <exception cref="DirectoryNotFoundException">A parent directory could not be resolved.</exception>
    /// <exception cref="FileNotFoundException">The final entry is missing.</exception>
    /// <exception cref="IOException">Required metadata is invalid or unreadable.</exception>
    /// <exception cref="NotSupportedException">Distinct value inodes exceed 16 MiB in total.
    /// Enumerate names and call <see cref="GetExtendedAttribute"/> on each descriptor to retrieve every occurrence.</exception>
    public IReadOnlyList<ExtExtendedAttribute> GetRawExtendedAttributesNoFollow(IReadOnlyList<byte[]> components)
        => GetRealFileSystem<VfsExtFileSystem>().ListAttributes(null, components);

    /// <summary>Reads a stored ext attribute without following a final symbolic link.</summary>
    /// <param name="components">Literal root-relative filename bytes as in <see cref="GetRawFileInfoNoFollow"/>. Empty denotes root.</param>
    /// <param name="nameIndex">Stored namespace index.</param>
    /// <param name="name">Literal suffix of 0–255 bytes without a namespace prefix or NUL.</param>
    /// <returns>A copy of the value, possibly empty, or null for a missing key. An inode entry takes precedence.</returns>
    /// <remarks>Intermediate links are followed. Includes privileged data without permission checks or ACL translation.</remarks>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="ArgumentException">Invalid path component or attribute suffix.</exception>
    /// <exception cref="DirectoryNotFoundException">A parent directory could not be resolved.</exception>
    /// <exception cref="FileNotFoundException">The final entry is missing.</exception>
    /// <exception cref="IOException">Required metadata is invalid or unreadable.</exception>
    public byte[]? GetRawExtendedAttributeNoFollow(IReadOnlyList<byte[]> components, byte nameIndex, byte[] name)
        => GetRealFileSystem<VfsExtFileSystem>().GetAttribute(null, components, nameIndex, name);

#nullable restore annotations

    /// <summary>Opens a regular file for reading using exact stored filename bytes.</summary>
    /// <param name="components">Root-relative byte components in order. An empty list denotes the root.</param>
    /// <returns>An independent stream. Dispose it before disposing the filesystem.</returns>
    /// <remarks>Each component is a literal name of 1–255 bytes. Backslash and wildcards are ordinary bytes.
    /// Matching requires the original bytes even in folded directories. Do not use these names directly as host paths.
    /// For fs-verity files open validates descriptor layout. Reads verify requested units against the
    /// stored root and may copy a verified prefix before throwing <see cref="IOException"/>.
    /// This does not verify signatures or establish authenticity.</remarks>
    /// <exception cref="ArgumentNullException">The list is null.</exception>
    /// <exception cref="ArgumentException">A component is null, empty, too long, dot, dot-dot, contains NUL or slash,
    /// or is invalid UTF-8 in a strict folded directory.</exception>
    /// <exception cref="DirectoryNotFoundException">A parent is missing or is not a directory.</exception>
    /// <exception cref="FileNotFoundException">The final name is missing.</exception>
    /// <exception cref="UnauthorizedAccessException">The path denotes a directory.</exception>
    /// <exception cref="NotSupportedException">The path requires following a symbolic link, opening a special file,
    /// reading encrypted names or content, or using an unsupported fs-verity algorithm or layout.</exception>
    /// <exception cref="IOException">Required filesystem metadata could not be read or validated.</exception>
    public SparseStream OpenRawFile(IReadOnlyList<byte[]> components)
        => GetRealFileSystem<VfsExtFileSystem>().OpenRawFile(components);

    /// <summary>Gets metadata for the final entry without following a final symbolic link.</summary>
    /// <param name="path">A filesystem path. Empty denotes the root. A trailing separator requires a directory.</param>
    /// <returns>Detached metadata for the named inode, including its own length in bytes.</returns>
    /// <remarks>Follows up to 40 intermediate symbolic links.
    /// A dangling final link does not require an accessible referent.</remarks>
    /// <exception cref="ArgumentNullException">The path is null.</exception>
    /// <exception cref="DirectoryNotFoundException">A required directory is missing or is not a directory.</exception>
    /// <exception cref="FileNotFoundException">The final name is missing.</exception>
    /// <exception cref="NotSupportedException">The operation requires encrypted directory names or link targets.</exception>
    /// <exception cref="IOException">Required metadata is invalid or unreadable, or a traversal limit was exceeded.</exception>
    public ExtFileMetadata GetFileInfoNoFollow(string path)
        => GetRealFileSystem<VfsExtFileSystem>().GetFileInfoNoFollow(path);

    /// <summary>Gets metadata for the final entry without following a final symbolic link.</summary>
    /// <param name="components">Exact root-relative byte components. An empty list denotes the root.</param>
    /// <returns>Detached metadata for the named inode, including its own length in bytes.</returns>
    /// <remarks>Follows up to 40 intermediate symbolic links, interpreting only slash as a separator in targets.
    /// A dangling final link does not require an accessible referent.</remarks>
    /// <exception cref="ArgumentNullException">The component list is null.</exception>
    /// <exception cref="ArgumentException">A component is null, empty, longer than 255 bytes, dot, dot-dot, contains NUL or slash,
    /// or is invalid UTF-8 in a strict folded directory.</exception>
    /// <exception cref="DirectoryNotFoundException">A required directory is missing or is not a directory.</exception>
    /// <exception cref="FileNotFoundException">The final name is missing.</exception>
    /// <exception cref="NotSupportedException">The operation requires encrypted directory names or link targets.</exception>
    /// <exception cref="IOException">Required metadata is invalid or unreadable, or a traversal limit was exceeded.</exception>
    public ExtFileMetadata GetRawFileInfoNoFollow(IReadOnlyList<byte[]> components)
        => GetRealFileSystem<VfsExtFileSystem>().GetRawFileInfoNoFollow(components);

    /// <summary>Reads the decoded text of a symbolic link without resolving its target.</summary>
    /// <param name="path">A filesystem path. Empty denotes the root. A trailing separator requires a directory.</param>
    /// <returns>The target decoded with the configured filename encoding, preserving stored separators.</returns>
    /// <remarks>Follows up to 40 intermediate symbolic links.
    /// Treat the target as untrusted data. Do not resolve it on the host.</remarks>
    /// <exception cref="ArgumentNullException">The path is null.</exception>
    /// <exception cref="DirectoryNotFoundException">A required directory is missing or is not a directory.</exception>
    /// <exception cref="FileNotFoundException">The final name is missing.</exception>
    /// <exception cref="NotSupportedException">The operation requires encrypted directory names or link targets.</exception>
    /// <exception cref="IOException">The entry is not a symbolic link, the target is invalid, or required data is unreadable.</exception>
    public string ReadLink(string path)
        => GetRealFileSystem<VfsExtFileSystem>().ReadLink(path);

    /// <summary>Reads the exact bytes of a symbolic link without resolving its target.</summary>
    /// <param name="components">Exact root-relative byte components. An empty list denotes the root.</param>
    /// <returns>A fresh byte array without a terminating NUL.</returns>
    /// <remarks>Follows up to 40 intermediate symbolic links, interpreting only slash as a separator in targets.
    /// Treat the target as untrusted data. Do not resolve it on the host.</remarks>
    /// <exception cref="ArgumentNullException">The component list is null.</exception>
    /// <exception cref="ArgumentException">A component is null, empty, longer than 255 bytes, dot, dot-dot, contains NUL or slash,
    /// or is invalid UTF-8 in a strict folded directory.</exception>
    /// <exception cref="DirectoryNotFoundException">A required directory is missing or is not a directory.</exception>
    /// <exception cref="FileNotFoundException">The final name is missing.</exception>
    /// <exception cref="NotSupportedException">The operation requires encrypted directory names or link targets.</exception>
    /// <exception cref="IOException">The entry is not a symbolic link, the target is invalid, or required data is unreadable.</exception>
    public byte[] ReadRawLink(IReadOnlyList<byte[]> components)
        => GetRealFileSystem<VfsExtFileSystem>().ReadRawLink(components);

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