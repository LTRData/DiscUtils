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
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using DiscUtils.Internal;
using DiscUtils.Streams;
using DiscUtils.Streams.Compatibility;
using DiscUtils.Vfs;

namespace DiscUtils.Ext;

internal sealed partial class VfsExtFileSystem : VfsReadOnlyFileSystem<DirEntry, File, Directory, Context>,
    IUnixFileSystem, IClusterBasedFileSystem
{
    private const int MaxStackInodeBytes = 1024;

    public override bool IsCaseSensitive => true;

    internal const IncompatibleFeatures SupportedIncompatibleFeatures =
        IncompatibleFeatures.FileType
        | IncompatibleFeatures.MultiMountProtection
        | IncompatibleFeatures.MetaBlockGroup
        | IncompatibleFeatures.FlexBlockGroups
        | IncompatibleFeatures.Extents
        | IncompatibleFeatures.NeedsRecovery
        | IncompatibleFeatures.SixtyFourBit
        | IncompatibleFeatures.EaInode
        | IncompatibleFeatures.ChecksumSeed
        | IncompatibleFeatures.LargeDirectory
        | IncompatibleFeatures.InlineData
        | IncompatibleFeatures.Casefold;

    private readonly List<BlockGroup> _blockGroups = [];
    private readonly GroupDescriptorLayout _layout;
    private readonly Encoding _volumeNameEncoding;
    private StreamExtent[] _reservedMetadata;
    private bool _groupReservationsDisjoint;
    private int _validatedBlockBitmapGroup = -1;
    private int _validatedInodeBitmapGroup = -1;
    private readonly Action<long, int> _validateMapping;

    public VfsExtFileSystem(Stream stream, FileSystemParameters parameters)
        : base(new ExtFileSystemOptions(parameters))
    {
        _validateMapping = ValidateMapping;
        _volumeNameEncoding = parameters?.FileNameEncoding;
        stream.Position = 1024;

        Span<byte> superblockData = stackalloc byte[1024];

        stream.ReadExactly(superblockData);

        var superblock = new SuperBlock();
        superblock.ReadFrom(superblockData);

        if (superblock.Magic != SuperBlock.Ext2Magic)
        {
            throw new IOException("Invalid superblock magic - probably not an Ext file system");
        }

        if ((superblock.IncompatibleFeatures & ~SupportedIncompatibleFeatures) != 0)
        {
            throw new IOException($"Incompatible ext features present: {superblock.IncompatibleFeatures & ~SupportedIncompatibleFeatures}");
        }

        Context = new Context
        {
            RawStream = stream,
            ReadInodeType = ReadInodeType,
            SuperBlock = superblock,
            Options = (ExtFileSystemOptions)Options
        };

        ValidateGeometry(superblock, stream.Length);
        superblock.ValidateStructure(superblockData);
        superblock.InitializeFileSizeLimits();
        TotalClusters = (long)superblock.TotalBlocks;

        var groups = MathUtilities.Ceil(TotalClusters - superblock.FirstDataBlock, superblock.BlocksPerGroup);
        if (groups > int.MaxValue || groups * superblock.InodesPerGroup != superblock.InodesCount)
        {
            throw new IOException("Invalid ext block group count");
        }

        _layout = new GroupDescriptorLayout(superblock, (int)groups);
        var free = ReadGroups((int)groups);
        var journalBlocks = GetInternalJournalBlocks();
        var overhead = CalculateOverhead(journalBlocks, free);
        if (overhead > TotalClusters || free > TotalClusters - overhead)
        {
            throw new IOException("Inconsistent ext metadata and free space counts");
        }

        Size = (TotalClusters - overhead) * superblock.BlockSize;
        AvailableSpace = free * superblock.BlockSize;
        var root = GetInode(2, InodeRole.Root);
        if (root.FileSize == 0)
        {
            throw new IOException("Zero directory size for ext root inode 2");
        }

        if ((superblock.CompatibleFeatures & CompatibleFeatures.OrphanFile) != 0)
        {
            // Validate stored metadata even when ORPHAN_PRESENT is clear. Neither the
            // slots nor the legacy s_last_orphan chain are replayed by this reader.
            var number = superblock.OrphanFileInode;
            if (number < 2 || number > superblock.InodesCount)
            {
                throw new IOException($"Invalid ext orphan inode number {number}");
            }

            OrphanFile.Validate(Context, GetInode(number, InodeRole.Orphan), number);
        }

        RootDirectory = new Directory(Context, 2, root);
    }

    private static void ValidateGeometry(SuperBlock sb, long length)
    {
        if (sb.LogBlockSize > 6 || sb.TotalBlocks <= sb.FirstDataBlock ||
            sb.TotalBlocks > (ulong)(length / sb.BlockSize) || sb.BlocksPerGroup == 0 ||
            sb.InodeSize < Inode.LegacySize || sb.InodeSize > sb.BlockSize || !MathUtilities.IsPowerOfTwo(sb.InodeSize) ||
            sb.InodesPerGroup == 0 || sb.InodesPerGroup > sb.BlockSize * 8 ||
            sb.InodesPerGroup % 8 != 0 || sb.InodesPerGroup % (sb.BlockSize / sb.InodeSize) != 0 ||
            sb.ReservedGDTBlocks > sb.BlockSize / 4)
        {
            throw new IOException("Invalid ext block or inode geometry");
        }

        if (sb.Has64Bit && (sb.DescriptorSize < 64 || sb.DescriptorSize > 1024 ||
            !MathUtilities.IsPowerOfTwo(sb.DescriptorSize)))
        {
            throw new IOException("Invalid ext group descriptor size");
        }

        // Both logs are relative to 1 KiB. Retain read-only support for clusters through 1 GiB
        // (log 20), including sizes above the Linux v7.3 mount limit of 256 MiB.
        if (sb.LogClusterSize < sb.LogBlockSize || sb.LogClusterSize > 20 ||
            (!sb.HasBigAlloc && sb.LogClusterSize != sb.LogBlockSize) ||
            sb.ClustersPerGroup > sb.BlockSize * 8 || sb.ClustersPerGroup % 8 != 0 ||
            sb.ClustersPerGroup * sb.BlocksPerCluster != sb.BlocksPerGroup)
        {
            throw new IOException("Invalid ext allocation cluster geometry");
        }

        if (sb.FirstDataBlock == 0 && sb.BlockSize == 1024 && sb.BlocksPerCluster == 1)
        {
            throw new IOException("Invalid ext first data block");
        }
    }

    private long ReadGroups(int count)
    {
        var sb = Context.SuperBlock;
        var stream = Context.RawStream;
        var blocksPerCluster = sb.BlocksPerCluster;
        var inodeBlocks = sb.InodeTableBlocks;

        var nextBlock = -1L;
        var buffer = new byte[sb.BlockSize];
        var descriptorSize = sb.GroupDescriptorSize;
        var descriptorsPerBlock = _layout.DescriptorsPerBlock;
        long free = 0;
        for (var i = 0; i < count; i++)
        {
            var offset = i % descriptorsPerBlock * descriptorSize;
            if (offset == 0)
            {
                var block = _layout.PrimaryBlock(i / descriptorsPerBlock);
                if (block != nextBlock)
                {
                    stream.Position = block * sb.BlockSize;
                }

                stream.ReadExactly(buffer, 0, buffer.Length);
                nextBlock = block + 1;
            }

            var descriptor = buffer.AsSpan(offset, descriptorSize);
            BlockGroup.ValidateChecksum(sb, i, descriptor);
            var group = sb.Has64Bit ? new BlockGroup64(descriptorSize) : new BlockGroup();
            group.ReadFrom(descriptor);
            var groupStart = _layout.GroupStart(i);
            var groupBlocks = Math.Min(sb.BlocksPerGroup, TotalClusters - groupStart);
            var freeBlocks = group.FreeBlocksCount * blocksPerCluster;
            if (freeBlocks > groupBlocks || group.InodeTableBlock <= 0 || group.InodeTableBlock > TotalClusters - inodeBlocks)
            {
                throw new IOException($"Invalid ext block group {i}");
            }

            free += freeBlocks;
            _blockGroups.Add(group);
        }

        // Finish validating every descriptor before trusting any table for inode reads.
        ValidateInodeTables(inodeBlocks);
        return free;
    }

    private void ValidateInodeTables(long length)
    {
        // Tables have equal lengths in filesystem blocks, even when two tables
        // share an allocation cluster. Usually group order is already physical order.
        var previous = _blockGroups[0].InodeTableBlock;
        for (var i = 1; i < _blockGroups.Count; i++)
        {
            var start = _blockGroups[i].InodeTableBlock;
            if (start < previous)
            {
                ValidateUnorderedInodeTables(length);
                return;
            }

            if ((start - previous) < length)
            {
                throw InodeTableOverlap(i - 1, i);
            }

            previous = start;
        }
    }

    private void ValidateUnorderedInodeTables(long length)
    {
        // A later table can overlap any earlier group. Sort all starts without
        // changing the group order used to translate inode numbers.
        var starts = new long[_blockGroups.Count];
        for (var i = 0; i < starts.Length; i++)
        {
            starts[i] = _blockGroups[i].InodeTableBlock;
        }

        Array.Sort(starts);
        for (var i = 1; i < starts.Length; i++)
        {
            if ((starts[i] - starts[i - 1]) < length)
            {
                // Recover the owners only on failure, including two equal starts.
                var left = starts[i - 1];
                var right = starts[i];
                bool Matches(BlockGroup group) => (group.InodeTableBlock == left) || (group.InodeTableBlock == right);
                var first = _blockGroups.FindIndex(Matches);
                throw InodeTableOverlap(first, _blockGroups.FindIndex(first + 1, Matches));
            }
        }
    }

    private static IOException InodeTableOverlap(int first, int second)
        => new($"Overlapping ext inode tables for groups {first} and {second}");

    private long GetInternalJournalBlocks()
    {
        var sb = Context.SuperBlock;
        if ((sb.CompatibleFeatures & CompatibleFeatures.HasJournal) == 0 || sb.JournalInode == 0)
        {
            return 0;
        }

        if (sb.JournalInode < 2 || sb.JournalInode > sb.InodesCount)
        {
            throw new IOException($"Invalid ext journal inode number {sb.JournalInode}");
        }

        var inode = GetInode(sb.JournalInode, InodeRole.Journal);
        if (inode.FileSize <= 0 || inode.FileSize % sb.BlockSize != 0 || inode.FileSize > TotalClusters * sb.BlockSize)
        {
            throw new IOException("Invalid ext internal journal size");
        }

        // Require the first mapping as before, without loading or interpreting JBD2 data.
        if (inode.GetContentBuffer(Context) is not IFileBuffer file || file.GetInitializedFirstBlock() is not long firstBlock)
        {
            throw new IOException("Invalid ext internal journal mapping");
        }

        if (_layout.IsInPhysicalPrefix(firstBlock))
        {
            throw new IOException("Invalid ext internal journal mapping in metadata prefix");
        }

        // Like Linux with noload, use the complete internal journal inode, including any fast commit area.
        return inode.FileSize / sb.BlockSize;
    }

    private long CalculateOverhead(long journalBlocks, long freeBlocks)
    {
        var sb = Context.SuperBlock;
        // Linux ext4_calculate_overhead counts two bitmaps and one inode table per group.
        var overhead = sb.FirstDataBlock + journalBlocks + _blockGroups.Count * (sb.InodeTableBlocks + 2);
        if (sb.HasBigAlloc)
        {
            // The cached cluster count already includes the internal journal. Discard values
            // that cannot cover even the primary metadata or conflict with the free count.
            var blocksPerCluster = sb.BlocksPerCluster;
            var cached = sb.OverheadClusters * blocksPerCluster;
            if (cached >= overhead + 1 + _layout.BlockCount && cached <= TotalClusters - freeBlocks)
            {
                return cached;
            }

            // Flex groups can place several groups' metadata in one allocation cluster.
            var metadata = MetadataExtents(forSpaceAccounting: true).OrderBy(static extent => extent.Start);
            var clusters = StreamExtent.BlockCount(StreamExtent.Union(metadata), blocksPerCluster);
            return (clusters + MathUtilities.Ceil(journalBlocks, blocksPerCluster)) * blocksPerCluster;
        }

        // Recompute ordinary ext overhead even when the cached value is nonzero, as Linux does.
        for (var i = 0; i < _blockGroups.Count; i++)
        {
            overhead += _layout.PrefixLength(i, forSpaceAccounting: true);
        }

        return overhead;
    }

    // A damaged record still occupies its declared block. Reject unusable
    // addresses before narrowing the unsigned field or calculating a byte offset.
    private long? MultiMountProtectionBlock
    {
        get
        {
            var sb = Context.SuperBlock;
            var block = sb.MultiMountProtectionBlock;
            return sb.HasMultiMountProtection && (block > sb.FirstDataBlock)
                && (block > (ulong)_layout.PhysicalStart(0)) && (block < sb.TotalBlocks)
                ? (long)block : null;
        }
    }

#nullable enable annotations
    internal ExtMultiMountProtectionInfo? GetMultiMountProtectionInfo()
    {
        var sb = Context.SuperBlock;
        if (!sb.HasMultiMountProtection)
        {
            return null;
        }

        if (MultiMountProtectionBlock is not long block || ContainsReservedMetadata(block, 1, excludeMmp: true))
        {
            throw new IOException($"Invalid ext MMP block location: {sb.MultiMountProtectionBlock}");
        }

        Span<byte> record = stackalloc byte[ExtMultiMountProtectionInfo.RecordSize];
        Context.RawStream.Position = checked(block * sb.BlockSize);
        Context.RawStream.ReadExactly(record);
        return new ExtMultiMountProtectionInfo(sb, block, record);
    }
#nullable restore annotations

    /// <summary>
    /// Enumerates group metadata ranges in filesystem blocks. The bigalloc space-accounting
    /// fallback uses group-relative overhead and excludes reserved descriptor table blocks.
    /// Allocation queries use the actual metadata reservations, including reserved descriptors.
    /// </summary>
    private IEnumerable<StreamExtent> MetadataExtents(bool forSpaceAccounting,
        int excludedBitmapGroup = -1, bool excludeMmp = false)
    {
        // MMP occupies one physical block but does not reduce statfs capacity.
        if (!forSpaceAccounting && !excludeMmp && MultiMountProtectionBlock is long block)
        {
            yield return new StreamExtent(block, 1);
        }

        var sb = Context.SuperBlock;
        for (var i = 0; i < _blockGroups.Count; i++)
        {
            var group = _blockGroups[i];
            if (forSpaceAccounting
                && (group.BlockBitmapBlock < 0 || group.BlockBitmapBlock >= TotalClusters
                    || group.InodeBitmapBlock < 0 || group.InodeBitmapBlock >= TotalClusters))
            {
                throw new IOException($"Invalid ext bitmap location in group {i}");
            }

            var length = _layout.PrefixLength(i, forSpaceAccounting);
            if (length != 0)
            {
                var start = forSpaceAccounting ? _layout.GroupStart(i) : _layout.PhysicalStart(i);
                yield return new StreamExtent(start, length);
            }

            // The caller checks the two bitmap addresses in the queried group against
            // each other. Its inode table and descriptor ranges still participate.
            if (i != excludedBitmapGroup)
            {
                yield return new StreamExtent(group.BlockBitmapBlock, 1);
                yield return new StreamExtent(group.InodeBitmapBlock, 1);
            }

            yield return new StreamExtent(group.InodeTableBlock, sb.InodeTableBlocks);
        }
    }

    public override string FriendlyName => "EXT-family";

    public override string VolumeLabel => Context.SuperBlock.GetVolumeName(_volumeNameEncoding);

    public UnixFileSystemInfo GetUnixFileInfo(string path) => GetUnixInfo(GetFile(path));

    private static UnixFileSystemInfo GetUnixInfo(File file)
    {
        var inode = file.Inode;

        return new UnixFileSystemInfo
        {
            FileType = inode.FileType,
            Permissions = (UnixFilePermissions)(inode.Mode & 0xfff),
            UserId = (inode.UserIdHigh << 16) | inode.UserIdLow,
            GroupId = (inode.GroupIdHigh << 16) | inode.GroupIdLow,
            Inode = file.InodeNumber,
            LinkCount = inode.LinksCount,
            DeviceId = inode.DeviceId
        };
    }

    internal IEnumerable<ExtDirectoryEntry> GetRawDirectoryEntries(IReadOnlyList<byte[]> components)
        => ((Directory)ResolveRaw(components, directoryRequired: true)).GetRawEntries();

    internal ExtFileMetadata GetRawFileInfo(IReadOnlyList<byte[]> components)
    {
        var file = ResolveRaw(components, directoryRequired: false);
        return new ExtFileMetadata(file, GetUnixInfo(file));
    }

    internal SparseStream OpenRawFile(IReadOnlyList<byte[]> components)
    {
        var file = ResolveRaw(components, directoryRequired: false);
        if (file is Directory)
        {
            throw new UnauthorizedAccessException("Cannot open an ext directory as a file");
        }

        if (file.Inode.FileType != UnixFileType.Regular)
        {
            throw new NotSupportedException("Cannot open special ext files");
        }

        return new BufferStream(file.FileContent, FileAccess.Read);
    }

    internal ExtFileMetadata GetFileInfoNoFollow(string path)
        => GetMetadata(Lookup(path, LookupPolicy.NoFollow).TargetEntry);

    internal ExtFileMetadata GetRawFileInfoNoFollow(IReadOnlyList<byte[]> components)
        => GetMetadata(Lookup(null, LookupPolicy.NoFollow, Snapshot(components)).TargetEntry);

    private ExtFileMetadata GetMetadata(DirEntry entry)
    {
        var file = entry.Record.Inode == RootDirectory.InodeNumber ? RootDirectory : GetFile(entry);
        if (file is Symlink link)
        {
            link.ValidateResidentTarget();
        }

        return new ExtFileMetadata(file, GetUnixInfo(file));
    }

    internal string ReadLink(string path)
        => GetLink(Lookup(path, LookupPolicy.NoFollow).TargetEntry).ReadLink();

    internal byte[] ReadRawLink(IReadOnlyList<byte[]> components)
        => GetLink(Lookup(null, LookupPolicy.NoFollow, Snapshot(components)).TargetEntry).ReadRawLink();

    private Symlink GetLink(DirEntry entry)
        => entry.IsSymlink && GetFile(entry) is Symlink link
            ? link
            : throw new IOException("Expected an ext symbolic link");

    private static byte[][] Snapshot(IReadOnlyList<byte[]> components)
    {
        if (components == null)
        {
            throw new ArgumentNullException(nameof(components));
        }

        // Snapshot all components before any lookup, including for enumerable results.
        var path = new byte[components.Count][];
        for (var i = 0; i < path.Length; i++)
        {
            var name = components[i];
            if (name == null || name.Length is 0 or > 255)
            {
                throw new ArgumentException($"Missing or invalid length for component {i}", nameof(components));
            }

            var bytes = path[i] = (byte[])name.Clone();
            if (bytes.AsSpan().IndexOfAny((byte)0, (byte)'/') >= 0
                || bytes.AsSpan().SequenceEqual("."u8) || bytes.AsSpan().SequenceEqual(".."u8))
            {
                throw new ArgumentException($"Invalid ext component {i}", nameof(components));
            }
        }

        return path;
    }

    private File ResolveRaw(IReadOnlyList<byte[]> components, bool directoryRequired)
    {
        var path = Snapshot(components);
        var directory = RootDirectory;
        var ancestors = new HashSet<uint> { directory.InodeNumber };
        for (var i = 0; i < path.Length; i++)
        {
            // Always establish reachability before consulting the shared inode cache.
            var entry = directory.GetRawEntry(path[i]);
            var needDirectory = directoryRequired || i < path.Length - 1;
            if (entry == null)
            {
                if (needDirectory)
                {
                    throw new DirectoryNotFoundException($"Missing ext directory at component {i}");
                }

                throw new FileNotFoundException($"Missing ext file at component {i}");
            }

            if (entry.IsSymlink)
            {
                throw new NotSupportedException("Raw ext lookup does not follow symbolic links");
            }

            if (!entry.IsDirectory)
            {
                if (needDirectory)
                {
                    throw new DirectoryNotFoundException($"Expected an ext directory at component {i}");
                }

                return GetFile(entry);
            }

            EnterDirectory(ancestors, entry.Record.Inode);
            directory = OpenDirectory(entry);
        }

        return directory;
    }

    public IEnumerable<StreamExtent> PathToExtents(string path)
    {
        var file = GetFile(path);
        return file.EnumerateAllocationExtents();
    }

    public IEnumerable<Range<long, long>> PathToClusters(string path)
    {
        var file = GetFile(path);
        return file.EnumerateAllocationClusters();
    }

    /// <inheritdoc/>
    protected override DirEntry GetDirectoryEntry(string path) => Lookup(path, LookupPolicy.RetainDangling).TargetEntry;

    /// <inheritdoc/>
    protected override (DirEntry TargetEntry, string TargetPath) ResolveSymlink(DirEntry entry, string path)
        => Lookup(path, LookupPolicy.Resolve);

    private enum LookupPolicy
    {
        RetainDangling,
        Resolve,
        NoFollow
    }

    // Keep the link budget across every component, including links inside another target.
    // Ordinary lookup retains a dangling final link for the VFS metadata APIs. Explicit
    // resolution instead needs a target and its path relative to the filesystem root.
    private (DirEntry TargetEntry, string TargetPath) Lookup(
        string path, LookupPolicy policy, byte[][] rawPath = null)
    {
        // A stored target uses its parent namespace. Caller-supplied raw suffixes
        // remain literal even after a nested or absolute target expansion.
        var pending = new Stack<(string Name, byte[] Bytes, bool Target)>();
        var parents = new Stack<DirEntry>();
        var ancestors = new HashSet<uint> { RootDirectory.InodeNumber };
        var linksLeft = 40; // Linux MAXSYMLINKS per lookup
        DirEntry dangling = null;
        if (rawPath == null)
        {
            if (path == null)
            {
                throw new ArgumentNullException(nameof(path));
            }

            // A trailing separator makes the preceding component intermediate.
            if (policy == LookupPolicy.NoFollow && path.Length != 0 && path[^1] is '/' or '\\')
            {
                pending.Push((".", null, false));
            }

            PushComponents(path);
        }
        else
        {
            for (var i = rawPath.Length - 1; i >= 0; i--)
            {
                pending.Push((null, rawPath[i], false));
            }
        }

        while (pending.Count != 0)
        {
            var (name, bytes, targetComponent) = pending.Pop();
            if (name == "." || (bytes != null && bytes.AsSpan().SequenceEqual("."u8)))
            {
                continue;
            }

            if (name == ".." || (bytes != null && bytes.AsSpan().SequenceEqual(".."u8)))
            {
                if (parents.Count != 0)
                {
                    ancestors.Remove(parents.Pop().Record.Inode);
                }

                continue;
            }

            var directory = parents.Count == 0 ? RootDirectory : OpenDirectory(parents.Peek());
            if (bytes is { Length: > 255 })
            {
                throw new IOException("Invalid ext symbolic link component length");
            }

            var entry = bytes == null ? directory.GetEntryByName(name) : directory.GetRawEntry(bytes, targetComponent);
            if (entry == null)
            {
                if (policy == LookupPolicy.NoFollow)
                {
                    throw pending.Count == 0
                        ? new FileNotFoundException("Missing ext file")
                        : new DirectoryNotFoundException("Missing ext directory");
                }

                return (dangling, path);
            }

            if (entry.IsSymlink)
            {
                if (policy == LookupPolicy.NoFollow && pending.Count == 0)
                {
                    return (entry, path);
                }

                if (linksLeft-- == 0)
                {
                    throw new IOException("Too many ext symbolic links");
                }

                if (policy == LookupPolicy.RetainDangling && pending.Count == 0)
                {
                    dangling ??= entry;
                }

                if (GetFile(entry) is not Symlink link || link.Inode.FileType != UnixFileType.Link)
                {
                    throw new IOException("Invalid ext symbolic link");
                }

                var absolute = bytes == null && (Context.SuperBlock.IncompatibleFeatures & IncompatibleFeatures.Casefold) == 0
                    ? PushComponents(link.TargetPath)
                    : PushRawComponents(link.ReadRawLink());
                if (absolute)
                {
                    parents.Clear();
                    ancestors.Clear();
                    ancestors.Add(RootDirectory.InodeNumber);
                }

                continue;
            }

            if (!entry.IsDirectory)
            {
                if (pending.Count != 0)
                {
                    if (policy == LookupPolicy.NoFollow)
                    {
                        throw new DirectoryNotFoundException("Expected an ext directory");
                    }

                    throw new IOException($"{name} is a file, not a directory");
                }

                parents.Push(entry);
                break;
            }

            EnterDirectory(ancestors, entry.Record.Inode);
            parents.Push(entry);
        }

        if (parents.Count != 0)
        {
            var resolved = policy != LookupPolicy.Resolve
                ? path
                : string.Join(Utilities.DirectorySeparatorString, parents.Reverse().Select(static item => item.FileName));
            return (parents.Peek(), resolved);
        }

        return (new DirEntry(new DirectoryRecord
        {
            Inode = RootDirectory.InodeNumber,
            Name = Utilities.DirectorySeparatorString
        }, static _ => UnixFileType.Directory), Utilities.DirectorySeparatorString);

        bool PushComponents(string value)
        {
            var parts = value.Split(Utilities.PathSeparators, StringSplitOptions.RemoveEmptyEntries);
            for (var i = parts.Length - 1; i >= 0; i--)
            {
                pending.Push((parts[i], null, false));
            }

            return value.Length != 0 && value[0] is '/' or '\\';
        }

        bool PushRawComponents(byte[] target)
        {
            // Split backwards to put the target before the still-pending suffix.
            var end = target.Length;
            for (var i = end - 1; i >= -1; i--)
            {
                if (i < 0 || target[i] == (byte)'/')
                {
                    if (end > i + 1)
                    {
                        pending.Push((null, target.AsSpan(i + 1, end - i - 1).ToArray(), true));
                    }

                    end = i;
                }
            }

            return target[0] == (byte)'/';
        }
    }

    private Directory OpenDirectory(DirEntry entry)
        => GetFile(entry) as Directory ?? throw new IOException("Invalid ext directory reference");

    private static void EnterDirectory(HashSet<uint> ancestors, uint inode)
    {
        if (!ancestors.Add(inode))
        {
            throw new IOException($"Ext directory cycle at inode {inode}");
        }
    }

    /// <inheritdoc/>
    public override IEnumerable<string> GetDirectories(string path, string searchPattern, SearchOption searchOption)
        => searchOption == SearchOption.AllDirectories
            ? SearchTree(path, searchPattern, true, false)
            : base.GetDirectories(path, searchPattern, searchOption);

    /// <inheritdoc/>
    public override IEnumerable<string> GetFiles(string path, string searchPattern, SearchOption searchOption)
        => searchOption == SearchOption.AllDirectories
            ? SearchTree(path, searchPattern, false, true)
            : base.GetFiles(path, searchPattern, searchOption);

    /// <inheritdoc/>
    public override IEnumerable<string> GetFileSystemEntries(string path, string searchPattern, SearchOption searchOption)
        => searchOption == SearchOption.AllDirectories
            ? SearchTree(path, searchPattern, true, true)
            : base.GetFileSystemEntries(path, searchPattern, searchOption);

    // Search follows links, so even a valid link to a parent can close a traversal cycle.
    // Remove each inode on ascent to allow sibling aliases to the same subtree.
    private IEnumerable<string> SearchTree(string path, string pattern, bool directories, bool files)
    {
        var filter = Utilities.ConvertWildcardsToRegEx(pattern, !IsCaseSensitive);
        var ancestors = new HashSet<uint>();
        var stack = new Stack<(Directory Parent, string Path, IEnumerator<DirEntry> Entries)>();
        try
        {
            Push(GetDirectory(path), IsRoot(path) ? Utilities.DirectorySeparatorString : path);
            while (stack.Count != 0)
            {
                var current = stack.Peek();
                if (!current.Entries.MoveNext())
                {
                    ancestors.Remove(current.Parent.InodeNumber);
                    stack.Pop().Entries.Dispose();
                    continue;
                }

                var child = current.Entries.Current;
                var fullPath = Utilities.CombinePaths(current.Path, FormatFileName(child.FileName));
                var entry = child.IsSymlink ? ResolveSymlink(child, fullPath).TargetEntry : child;
                if (entry == null)
                {
                    continue;
                }

                if ((entry.IsDirectory ? directories : files) && (filter == null || filter(child.SearchName)))
                {
                    yield return fullPath;
                }

                if (entry.IsDirectory)
                {
                    // A listed name may be returned before descent requires pathname access.
                    var resolved = current.Parent.GetEntryByName(child.FileName)
                        ?? throw new DirectoryNotFoundException($"No such directory: {fullPath}");
                    if (resolved.Record.Inode != child.Record.Inode)
                    {
                        throw new IOException($"Invalid ext directory identity for {fullPath}");
                    }

                    Push(OpenDirectory(entry), fullPath);
                }
            }
        }
        finally
        {
            while (stack.Count != 0)
            {
                stack.Pop().Entries.Dispose();
            }
        }

        void Push(Directory directory, string prefix)
        {
            EnterDirectory(ancestors, directory.InodeNumber);
            stack.Push((directory, prefix, directory.AllEntries.Values.GetEnumerator()));
        }
    }

    protected override File ConvertDirEntryToFile(DirEntry dirEntry)
    {
        var inode = GetInode(dirEntry.Record.Inode);
        if (inode.FileType == UnixFileType.Directory)
        {
            return new Directory(Context, dirEntry.Record.Inode, inode);
        }

        if (inode.FileType == UnixFileType.Link)
        {
            return new Symlink(Context, dirEntry.Record.Inode, inode);
        }

        return new File(Context, dirEntry.Record.Inode, inode);
    }

    private long GetInodeOffset(uint inodeNum, bool internalFile)
    {
        var superBlock = Context.SuperBlock;
        if (inodeNum == 0 || inodeNum > superBlock.InodesCount || (!internalFile && superBlock.IsSystemInode(inodeNum)))
        {
            throw new IOException("Invalid ext inode number");
        }

        var index = inodeNum - 1;

        var group = index / superBlock.InodesPerGroup;
        var groupOffset = index - group * superBlock.InodesPerGroup;
        var inodeBlockGroup = _blockGroups[(int)group];

        var inodesPerBlock = superBlock.BlockSize / superBlock.InodeSize;
        var block = groupOffset / inodesPerBlock;
        var blockOffset = groupOffset - block * inodesPerBlock;

        return ((inodeBlockGroup.InodeTableBlock + block) * (long)superBlock.BlockSize) +
               (blockOffset * superBlock.InodeSize);
    }

    // Name-only listing does not call this method. Type lookup verifies checksummed
    // inodes without parsing their extent trees or caching whole inode records.
    private UnixFileType ReadInodeType(uint inodeNum)
    {
        var superBlock = Context.SuperBlock;
        Context.RawStream.Position = GetInodeOffset(inodeNum, false);
        var length = superBlock.HasInodeChecksum ? superBlock.InodeSize : Inode.HeaderSize;
        byte[] rented = null;
        var data = length <= MaxStackInodeBytes
            ? stackalloc byte[length]
            : (rented = ArrayPool<byte>.Shared.Rent(length)).AsSpan(0, length);

        try
        {
            Context.RawStream.ReadExactly(data);
            if (superBlock.HasInodeChecksum)
            {
                Inode.ValidateMetadata(data, superBlock, inodeNum, out _);
            }

            return Inode.TypeFromMode(Inode.ReadHeader(data, superBlock, inodeNum).Mode);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            }
        }
    }

    // Only direct superblock references bypass namespace reservations.
    private enum InodeRole
    {
        Namespace,
        Root,
        Journal,
        Orphan,
        AttributeValue
    }

    private Inode GetInode(uint inodeNum, InodeRole role = InodeRole.Namespace)
        => GetInode(inodeNum, role, false, out _);

#nullable enable annotations
    private Inode GetInode(uint inodeNum, InodeRole role, bool capture, out InodeAttributes? body,
        uint attributeOwner = 0)
#nullable restore annotations
    {
        var superBlock = Context.SuperBlock;
        if ((role == InodeRole.AttributeValue) && ((attributeOwner == 0) || !superBlock.IsAttributeInodeNumber(inodeNum)))
        {
            throw new IOException("Invalid ext attribute inode number");
        }

        Context.RawStream.Position = GetInodeOffset(inodeNum, role is InodeRole.Root or InodeRole.Journal or InodeRole.Orphan);
        var length = superBlock.InodeSize;
        byte[] rented = null;
        var inodeData = length <= MaxStackInodeBytes
            ? stackalloc byte[length]
            : (rented = ArrayPool<byte>.Shared.Rent(length)).AsSpan(0, length);

        Inode inode;
        try
        {
            Context.RawStream.ReadExactly(inodeData);
            // The decoder copies retained inline data and captured attributes before returning.
            inode = new Inode(inodeData, superBlock, inodeNum, capture, out body, attributeOwner);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            }
        }

        if ((role == InodeRole.Root && inode.FileType != UnixFileType.Directory)
            || (role == InodeRole.Journal && inode.FileType != UnixFileType.Regular))
        {
            throw new IOException($"Invalid ext type for inode {inodeNum}");
        }

        if ((inode.AttributeBlock != 0) && IsReservedAttributeBlock(inode.AttributeBlock))
        {
            throw new IOException($"Reserved ext attribute block pointer for inode {inodeNum}: {inode.AttributeBlock}");
        }

        if (role is InodeRole.Namespace or InodeRole.Root)
        {
            // The decoder has already checked all twelve direct addresses numerically.
            // Check even unused direct slots here, but select indirect roots lazily.
            if (inode.DirectBlocks is not null)
            {
                foreach (var block in inode.DirectBlocks)
                {
                    if (block != 0)
                    {
                        ValidateMapping(block, 1);
                    }
                }
            }

            inode.ValidateMapping = _validateMapping;
        }

        inode.Extents.ValidateEntries(superBlock, ReadOnlySpan<long>.Empty, inode.ValidateMapping);
        // Internal readers consume mapped blocks directly, outside namespace open checks.
        if ((role is InodeRole.Journal or InodeRole.Orphan or InodeRole.AttributeValue)
            && (inode.Flags & InodeFlags.Encrypted) != 0)
        {
            throw new IOException($"Invalid ext encrypted internal inode {inodeNum}");
        }

        return inode;
    }

    // Many inodes can share a block. Index the static reservations once on first use,
    // without reading allocation bitmaps or excluding the owner's group.
    private bool IsReservedAttributeBlock(long block)
        => block == MultiMountProtectionBlock || OverlapsMetadata(block, 1);

    private void ValidateMapping(long block, int count)
    {
        if (OverlapsMetadata(block, count))
        {
            throw new IOException($"Invalid ext mapping overlaps reserved metadata at block {block} (length {count})");
        }
    }

    // Flex groups often interleave three contiguous runs (two bitmaps and the inode
    // table). Joining exact neighbors reduces sort input without assuming placement.
    private static IEnumerable<StreamExtent> CompactReservations(IEnumerable<StreamExtent> ranges)
    {
        var pending = new StreamExtent[3];
        var count = 0;
        var next = 0;
        foreach (var range in ranges)
        {
            if (range.Start < 0)
            {
                continue;
            }

            var joined = false;
            for (var i = 0; i < count; i++)
            {
                var previous = pending[i];
                if (range.Start == checked(previous.Start + previous.Length))
                {
                    pending[i] = new StreamExtent(previous.Start, checked(previous.Length + range.Length));
                    joined = true;
                    break;
                }
            }

            if (joined)
            {
                continue;
            }

            if (count == pending.Length)
            {
                yield return pending[next];
            }
            else
            {
                count++;
            }

            pending[next] = range;
            if (++next == pending.Length)
            {
                next = 0;
            }
        }

        for (var i = 0; i < count; i++)
        {
            yield return pending[i];
        }
    }

    private StreamExtent[] BuildReservationIndex()
    {
        // Sampling only revisits resident descriptors. Always restart at group zero
        // and sort the full result, including late, overlapping or reversed claims.
        const int sampleSize = 64;
        var ranges = MetadataExtents(forSpaceAccounting: false, excludeMmp: true);
        var compact = (_blockGroups.Count >= 256)
            && (CompactReservations(ranges.Take(sampleSize)).Count() <= sampleSize / 2);
        if (compact)
        {
            return BuildCompactedReservationIndex(CompactReservations(ranges).OrderBy(static extent => extent.Start));
        }

        return StreamExtent.Union(ranges.Where(static extent => extent.Start >= 0).OrderBy(static extent => extent.Start)).ToArray();
    }

    private StreamExtent[] BuildCompactedReservationIndex(IEnumerable<StreamExtent> sorted)
    {
        // Compaction joins only adjacent ranges, preserving overlaps. Observe
        // the complete sorted input before Union loses that information.
        var disjoint = false;
        IEnumerable<StreamExtent> CheckReservations()
        {
            var previous = default(StreamExtent);
            var valid = true;
            foreach (var range in sorted)
            {
                if (((range.Start - previous.Start) < previous.Length)
                    || (range.Length <= 0) || (range.Length > (TotalClusters - range.Start)))
                {
                    valid = false;
                }

                previous = range;
                yield return range;
            }

            disjoint = valid;
        }

        var index = StreamExtent.Union(CheckReservations()).ToArray();
        _groupReservationsDisjoint = disjoint;
        return index;
    }

    private bool OverlapsMetadata(long block, int count)
    {
        _reservedMetadata ??= BuildReservationIndex();

        // Find the first reservation ending after the start. The claim may span
        // an entire reservation without either endpoint falling inside it.
        var low = 0;
        var high = _reservedMetadata.Length;
        while (low < high)
        {
            var middle = low + ((high - low) / 2);
            var range = _reservedMetadata[middle];
            if (block - range.Start >= range.Length)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return (low < _reservedMetadata.Length) && (_reservedMetadata[low].Start < checked(block + count));
    }

    internal bool IsBlockAllocated(long block)
    {
        if (block < 0 || block >= TotalClusters)
        {
            throw new ArgumentOutOfRangeException(nameof(block));
        }

        var sb = Context.SuperBlock;
        if (block < sb.FirstDataBlock)
        {
            return true; // Reserved prefix before the first block group.
        }

        var relativeBlock = block - sb.FirstDataBlock;
        var groupNumber = (int)(relativeBlock / sb.BlocksPerGroup);
        var clusterIndex = (int)((relativeBlock % sb.BlocksPerGroup) / sb.BlocksPerCluster);
        var allocated = ReadAllocationBit(groupNumber, clusterIndex, inodeBitmap: false);
        if (allocated == true)
        {
            return true;
        }

        var clusterStart = _layout.GroupStart(groupNumber) + (clusterIndex * sb.BlocksPerCluster);
        // The published union covers every owner but excludes MMP. Keep the
        // original scan when no file mapping has needed the index yet.
        var length = Math.Min(sb.BlocksPerCluster, TotalClusters - clusterStart);
        var metadata = _reservedMetadata == null
            ? ContainsReservedMetadata(clusterStart, length)
            : OverlapsMetadata(clusterStart, checked((int)length))
                || (MultiMountProtectionBlock is long mmp && (mmp >= clusterStart) && (mmp < clusterStart + length));
        if (allocated == false && metadata)
        {
            throw new IOException($"Invalid ext block bitmap allocation for block {block}");
        }

        return metadata; // Uninitialized groups have only the known metadata reservations.
    }

    internal bool IsInodeAllocated(long inodeNumber)
    {
        var sb = Context.SuperBlock;
        if (inodeNumber <= 0 || inodeNumber > sb.InodesCount)
        {
            throw new ArgumentOutOfRangeException(nameof(inodeNumber));
        }

        var index = inodeNumber - 1;
        var groupNumber = (int)(index / sb.InodesPerGroup);
        var allocated = ReadAllocationBit(groupNumber, (int)(index % sb.InodesPerGroup), inodeBitmap: true);
        if (allocated != true && inodeNumber < sb.FirstInode)
        {
            throw new IOException($"Invalid ext inode bitmap allocation for reserved inode {inodeNumber}");
        }

        return allocated == true;
    }

    /// <summary>
    /// Reads the bitmap prefix describing a complete nominal group and checks its checksum when enabled.
    /// A null result denotes a trusted uninitialized bitmap, whose stored bytes are unused.
    /// </summary>
    private bool? ReadAllocationBit(int groupNumber, int bit, bool inodeBitmap)
    {
        var sb = Context.SuperBlock;
        var group = _blockGroups[groupNumber];
        var block = inodeBitmap ? group.InodeBitmapBlock : group.BlockBitmapBlock;
        var kind = inodeBitmap ? "inode" : "block";

        // Only the location depends entirely on the mounted descriptors. Always
        // read and verify initialized bitmap contents again, even after success.
        ref var validatedGroup = ref (inodeBitmap ? ref _validatedInodeBitmapGroup : ref _validatedBlockBitmapGroup);
        if (validatedGroup != groupNumber)
        {
            var flex = (sb.IncompatibleFeatures & IncompatibleFeatures.FlexBlockGroups) != 0;
            var groupStart = _layout.GroupStart(groupNumber);
            // A bitmap occupies one physical block. Distinct metadata blocks may share
            // a bigalloc cluster, and flex_bg may place them outside their owning group.
            if (block <= sb.FirstDataBlock || block >= TotalClusters
                || (!flex && (block < groupStart || block >= groupStart + sb.BlocksPerGroup))
                || group.InodeBitmapBlock == group.BlockBitmapBlock
                || BitmapLocationConflicts(block, groupNumber))
            {
                throw new IOException($"Invalid ext {kind} bitmap location in group {groupNumber}");
            }

            validatedGroup = groupNumber;
        }

        var uninitialized = inodeBitmap ? BlockGroupFlags.InodeUninitialized : BlockGroupFlags.BlockUninitialized;
        if (sb.HasGroupDescriptorChecksum && (group.Flags & uninitialized) != 0)
        {
            if (groupNumber == 0)
            {
                throw new IOException($"Invalid ext uninitialized {kind} bitmap in group 0");
            }

            return null;
        }

        // Even the last, partial group uses the nominal number of bits for its checksum.
        var bits = inodeBitmap ? sb.InodesPerGroup : sb.ClustersPerGroup;
        var bitmap = new byte[bits / 8];
        var stream = Context.RawStream;
        stream.Position = block * sb.BlockSize;
        stream.ReadExactly(bitmap, 0, bitmap.Length);
        if (sb.HasMetadataChecksum)
        {
            var storedChecksum = inodeBitmap ? group.InodeBitmapChecksum : group.BlockBitmapChecksum;
            var checksum = Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, sb.ChecksumSeed, bitmap);
            if (group.Size == BlockGroup.DescriptorSize)
            {
                checksum &= ushort.MaxValue;
            }

            if (checksum != storedChecksum)
            {
                throw new IOException($"Invalid ext {kind} bitmap checksum for group {groupNumber}");
            }
        }

        return (bitmap[bit >> 3] & (1 << (bit & 7))) != 0;
    }

    private bool BitmapLocationConflicts(long block, int groupNumber)
    {
        // Each bitmap contributed its own block to the index. If no claims
        // overlap, only MMP was excluded and still needs testing.
        return (_reservedMetadata != null) && _groupReservationsDisjoint
            ? block == MultiMountProtectionBlock
            : ContainsReservedMetadata(block, 1, excludedBitmapGroup: groupNumber);
    }

    /// <summary>
    /// Finds metadata reservations overlapping a physical block range, including flex-group
    /// metadata owned by other groups and descriptor tables that cross group boundaries.
    /// </summary>
    private bool ContainsReservedMetadata(long start, long length, int excludedBitmapGroup = -1, bool excludeMmp = false)
    {
        var end = Math.Min(TotalClusters, start + length);
        foreach (var extent in MetadataExtents(forSpaceAccounting: false, excludedBitmapGroup, excludeMmp))
        {
            if (extent.Start >= 0 && extent.Start < end && extent.Start + extent.Length > start)
            {
                return true;
            }
        }

        return false;
    }

    public long ClusterToOffset(long cluster) => cluster * ClusterSize;

    public long OffsetToCluster(long offset) => offset / ClusterSize;

    public long GetAllocatedClustersCount(string path) => PathToClusters(path).Sum(static range => range.Count);

    /// <summary>Data capacity in bytes, excluding filesystem metadata and the internal journal.</summary>
    public override long Size { get; }

    /// <inheritdoc />
    public override long UsedSpace => Size - AvailableSpace;

    /// <summary>Total free bytes, including blocks reserved for privileged users.</summary>
    public override long AvailableSpace { get; }

    // DiscUtils cluster indices for ext are filesystem block numbers, including metadata blocks.
    public long ClusterSize => Context.SuperBlock.BlockSize;

    public long TotalClusters { get; }

    public int SectorSize => 512;

    public long TotalSectors => TotalClusters * (ClusterSize / SectorSize);
}