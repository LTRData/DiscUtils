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
using System.Text;
using DiscUtils.Internal;
using DiscUtils.Streams;

namespace DiscUtils.Ext;

internal class SuperBlock : IByteArraySerializable
{
    public const ushort Ext2Magic = 0xEF53;

    /// <summary>
    /// Original revision with a fixed inode layout.
    /// </summary>
    public const uint OldRevision = 0;

    private const uint FirstNonReservedInode = 11;

    public uint BackupGroup1;
    public uint BackupGroup2;
    public ushort BlockGroupNumber;
    public uint BlocksCount;
    public uint BlocksCountHigh;
    public uint BlocksPerGroup;
    public uint CheckInterval;
    public CompatibleFeatures CompatibleFeatures;
    public uint CompressionAlgorithmUsageBitmap;
    public uint CreatorOS;
    public byte DefaultHashVersion;
    public uint DefaultMountOptions;
    public ushort DefaultReservedBlockGid;
    public ushort DefaultReservedBlockUid;
    public ushort DescriptorSize;
    public byte DirPreallocateBlockCount;
    public uint ReservedGDTBlocks;
    public ushort Errors;
    public uint FirstDataBlock;

    public uint FirstInode;
    public uint FirstMetablockBlockGroup;
    public uint Flags;

    internal ushort EncodingFlags { get; private set; }
    public uint ClustersPerGroup;
    public uint FreeBlocksCount;
    public uint FreeBlocksCountHigh;
    public uint FreeInodesCount;
    public uint[] HashSeed;
    public IncompatibleFeatures IncompatibleFeatures;

    public uint InodesCount;
    public ushort InodeSize;
    public uint InodesPerGroup;
    public uint[] JournalBackup;
    public uint JournalDevice;
    public uint JournalInode;

    public Guid JournalSuperBlockUniqueId;
    public uint LastCheckTime;
    public string LastMountPoint;
    public uint LastOrphan;
    public uint LogBlockSize;
    public uint LogClusterSize;
    public byte LogGroupsPerFlex;
    public uint OverheadClusters;
    public ushort Magic;
    public ushort MaxMountCount;
    public ushort MinimumExtraInodeSize;
    public ushort MinorRevisionLevel;
    public uint MkfsTime;
    public ushort MountCount;
    public uint MountTime;
    public ulong MultiMountProtectionBlock;
    public ushort MultiMountProtectionInterval;

    public byte PreallocateBlockCount;
    public ushort RaidStride;
    public uint RaidStripeWidth;
    public ReadOnlyCompatibleFeatures ReadOnlyCompatibleFeatures;
    public uint ReservedBlocksCount;
    public uint ReservedBlocksCountHigh;
    public uint RevisionLevel;
    public ushort State;
    public Guid UniqueId;
    private uint _userQuotaInode;
    private uint _groupQuotaInode;
    private uint _projectQuotaInode;
    internal uint OrphanFileInode { get; private set; }
    private byte[] _volumeName = [];
    public ushort WantExtraInodeSize;
    public uint WriteTime;

    /// <summary>The uncomplemented CRC-32C seed for metadata other than the superblock.</summary>
    public uint ChecksumSeed { get; private set; }

    /// <summary>Internal files can also occupy ordinary inode numbers on converted volumes.</summary>
    internal bool IsSystemInode(uint number)
        => ((number < FirstInode) && (number != 2)) || number == _userQuotaInode || number == _groupQuotaInode
            || number == _projectQuotaInode || number == OrphanFileInode;

    /// <summary>Check dynamic superblock fields after validating geometry and before reading any group.</summary>
    internal void ValidateStructure(ReadOnlySpan<byte> header)
    {
        if ((IncompatibleFeatures & IncompatibleFeatures.Casefold) != 0)
        {
            if (EndianUtilities.ToUInt16LittleEndian(header[0x27c..]) != 1)
            {
                throw new IOException("Invalid ext casefold encoding");
            }

            EncodingFlags = EndianUtilities.ToUInt16LittleEndian(header[0x27e..]);
        }

        if ((IncompatibleFeatures & IncompatibleFeatures.FlexBlockGroups) != 0 && LogGroupsPerFlex >= 32)
        {
            throw new IOException("Invalid ext flex group exponent");
        }

        if (HasEaInode && CreatorOS == 1)
        {
            throw new IOException("Invalid ext EA_INODE feature for Hurd");
        }

        // Linux stores s_first_ino in a signed int. A prefix covering the entire volume
        // still permits the root and internal files, so do not cap it at InodesCount.
        if (FirstInode is < FirstNonReservedInode or > int.MaxValue)
        {
            throw new IOException("Invalid ext first inode");
        }

        if ((InodeSize > Inode.LegacySize)
            && ((ReadOnlyCompatibleFeatures & ReadOnlyCompatibleFeatures.ExtraInodeSize) != 0))
        {
            // These are independent bounds. Only individual i_extra_isize values require alignment.
            var capacity = InodeSize - Inode.LegacySize;
            if (WantExtraInodeSize > capacity)
            {
                throw new IOException("Invalid ext wanted extra inode size");
            }

            if (MinimumExtraInodeSize > capacity)
            {
                throw new IOException("Invalid ext minimum extra inode size");
            }
        }

        // Versions 0–5 are legal defaults even without DIR_INDEX. Each Htree has its own version.
        if (DefaultHashVersion > 5)
        {
            throw new IOException("Invalid ext default hash version");
        }

        // Linux copies s_mount_opts into a 64-byte buffer before parsing. Check only
        // that the terminator fits. The reader does not interpret native mount options.
        if (header.Slice(0x200, 64).IndexOf((byte)0) < 0)
        {
            throw new IOException("Invalid ext stored mount options");
        }
    }

    internal long MaxExtentBytes { get; private set; }
    internal long MaxIndirectBytes { get; private set; }

    /// <summary>Compute Linux ext4_max_size and ext4_max_bitmap_size once after validating geometry.</summary>
    internal void InitializeFileSizeLimits()
    {
        var huge = (ReadOnlyCompatibleFeatures & ReadOnlyCompatibleFeatures.HugeFile) != 0;
        var budget = huge ? (1L << 48) - 1 : uint.MaxValue / (BlockSize / 512);
        MaxExtentBytes = Math.Min(uint.MaxValue, budget) * BlockSize;

        // A full indirect tree needs one single, one double and one triple root, plus their children.
        var n = (long)BlockSize / sizeof(uint);
        var data = Inode.DirectBlockCount + n + n * n + n * n * n;
        var metadata = 3 + 2 * n + n * n;
        if (data + metadata > budget)
        {
            // Linux charges the indirect overhead at the sector budget, including partial branches.
            var remaining = budget - Inode.DirectBlockCount - n;
            if (remaining < n * n)
            {
                metadata = 2 + MathUtilities.Ceil(remaining, n);
            }
            else
            {
                remaining -= n * n;
                metadata = 3 + n + MathUtilities.Ceil(remaining, n) + MathUtilities.Ceil(remaining, n * n);
            }

            data = budget - metadata;
        }

        MaxIndirectBytes = data * BlockSize;
    }

    public bool HasMetadataChecksum => (ReadOnlyCompatibleFeatures & ReadOnlyCompatibleFeatures.MetadataChecksum) != 0;

    public bool HasGroupDescriptorChecksum => HasMetadataChecksum
        || (ReadOnlyCompatibleFeatures & ReadOnlyCompatibleFeatures.GdtChecksum) != 0;

    // The low inode checksum occupies Linux-specific OS-dependent fields.
    public bool HasEaInode => (IncompatibleFeatures & IncompatibleFeatures.EaInode) != 0;

    public bool HasLargeDirectory => (IncompatibleFeatures & IncompatibleFeatures.LargeDirectory) != 0;

    public bool HasInlineData => (IncompatibleFeatures & IncompatibleFeatures.InlineData) != 0;

    internal bool IsAttributeInodeNumber(uint number)
        => (number >= FirstInode) && (number <= InodesCount) && (number != JournalInode) && !IsSystemInode(number);

    public bool HasInodeChecksum => HasMetadataChecksum && CreatorOS == 0;

    public bool Has64Bit => (IncompatibleFeatures & IncompatibleFeatures.SixtyFourBit) != 0;

    public bool HasMultiMountProtection => (IncompatibleFeatures & IncompatibleFeatures.MultiMountProtection) != 0;

    public bool HasBigAlloc => (ReadOnlyCompatibleFeatures & ReadOnlyCompatibleFeatures.BigAlloc) != 0;

    public ulong TotalBlocks => Has64Bit ? ((ulong)BlocksCountHigh << 32) | BlocksCount : BlocksCount;

    public long BlocksPerCluster => HasBigAlloc ? 1L << (int)(LogClusterSize - LogBlockSize) : 1;

    public long InodeTableBlocks => MathUtilities.Ceil((long)InodesPerGroup * InodeSize, BlockSize);

    public int GroupDescriptorSize => Has64Bit ? DescriptorSize : BlockGroup.DescriptorSize;

    public uint BlockSize => (uint)(1024 << (int)LogBlockSize);

    public int Size => 1024;

    // ext4_bg_has_super in Linux fs/ext4/balloc.c. The primary superblock is always present.
    public bool HasSuperblock(int group)
    {
        if (group == 0)
        {
            return true;
        }

        if ((CompatibleFeatures & CompatibleFeatures.SparseSuperblock2) != 0)
        {
            return group == BackupGroup1 || group == BackupGroup2;
        }

        return (ReadOnlyCompatibleFeatures & ReadOnlyCompatibleFeatures.SparseSuperblock) == 0 ||
            group == 1 || IsPower(group, 3) || IsPower(group, 5) || IsPower(group, 7);

        static bool IsPower(int value, int factor)
        {
            while (value > 1 && value % factor == 0)
            {
                value /= factor;
            }

            return value == 1;
        }
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    // The label is a fixed-width byte string without an on-disk character-set identifier.
    // Preserve the full field so an explicit encoding can override the default policy.
    public string GetVolumeName(Encoding encoding)
    {
        var count = Array.IndexOf(_volumeName, (byte)0);
        if (count < 0)
        {
            count = _volumeName.Length;
        }

        if (encoding != null)
        {
            return encoding.GetString(_volumeName, 0, count);
        }

        try
        {
            return StrictUtf8.GetString(_volumeName, 0, count);
        }
        catch (DecoderFallbackException)
        {
            return EncodingUtilities.GetLatin1Encoding().GetString(_volumeName, 0, count);
        }
    }

    public int ReadFrom(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < Size)
        {
            throw new IOException("Invalid ext superblock size");
        }

        ChecksumSeed = 0;
        Magic = EndianUtilities.ToUInt16LittleEndian(buffer[56..]);
        if (Magic != Ext2Magic)
        {
            return Size;
        }

        CompatibleFeatures = (CompatibleFeatures)EndianUtilities.ToUInt32LittleEndian(buffer[92..]);
        IncompatibleFeatures = (IncompatibleFeatures)EndianUtilities.ToUInt32LittleEndian(buffer[96..]);
        ReadOnlyCompatibleFeatures =
            (ReadOnlyCompatibleFeatures)EndianUtilities.ToUInt32LittleEndian(buffer[100..]);

        // The superblock checksum uses an all-ones initial state and includes the raw UUID.
        // Validate the fixed-size header before interpreting its geometry or other metadata.
        if (HasMetadataChecksum)
        {
            if (buffer[0x175] != 1)
            {
                throw new IOException("Invalid ext superblock checksum type");
            }

            var storedChecksum = EndianUtilities.ToUInt32LittleEndian(buffer[0x3fc..]);
            if (Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, uint.MaxValue, buffer[..0x3fc]) != storedChecksum)
            {
                throw new IOException("Invalid ext superblock checksum");
            }
        }

        if ((IncompatibleFeatures & IncompatibleFeatures.ChecksumSeed) != 0)
        {
            ChecksumSeed = EndianUtilities.ToUInt32LittleEndian(buffer[0x270..]);
        }
        else if (HasMetadataChecksum || HasEaInode)
        {
            ChecksumSeed = Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, uint.MaxValue, buffer.Slice(104, 16));
        }

        InodesCount = EndianUtilities.ToUInt32LittleEndian(buffer);
        BlocksCount = EndianUtilities.ToUInt32LittleEndian(buffer[4..]);
        ReservedBlocksCount = EndianUtilities.ToUInt32LittleEndian(buffer[8..]);
        FreeBlocksCount = EndianUtilities.ToUInt32LittleEndian(buffer[12..]);
        FreeInodesCount = EndianUtilities.ToUInt32LittleEndian(buffer[16..]);
        FirstDataBlock = EndianUtilities.ToUInt32LittleEndian(buffer[20..]);
        LogBlockSize = EndianUtilities.ToUInt32LittleEndian(buffer[24..]);
        LogClusterSize = EndianUtilities.ToUInt32LittleEndian(buffer[28..]);
        BlocksPerGroup = EndianUtilities.ToUInt32LittleEndian(buffer[32..]);
        ClustersPerGroup = EndianUtilities.ToUInt32LittleEndian(buffer[36..]);
        InodesPerGroup = EndianUtilities.ToUInt32LittleEndian(buffer[40..]);
        MountTime = EndianUtilities.ToUInt32LittleEndian(buffer[44..]);
        WriteTime = EndianUtilities.ToUInt32LittleEndian(buffer[48..]);
        MountCount = EndianUtilities.ToUInt16LittleEndian(buffer[52..]);
        MaxMountCount = EndianUtilities.ToUInt16LittleEndian(buffer[54..]);
        State = EndianUtilities.ToUInt16LittleEndian(buffer[58..]);
        Errors = EndianUtilities.ToUInt16LittleEndian(buffer[60..]);
        MinorRevisionLevel = EndianUtilities.ToUInt16LittleEndian(buffer[62..]);
        LastCheckTime = EndianUtilities.ToUInt32LittleEndian(buffer[64..]);
        CheckInterval = EndianUtilities.ToUInt32LittleEndian(buffer[68..]);
        CreatorOS = EndianUtilities.ToUInt32LittleEndian(buffer[72..]);
        RevisionLevel = EndianUtilities.ToUInt32LittleEndian(buffer[76..]);
        DefaultReservedBlockUid = EndianUtilities.ToUInt16LittleEndian(buffer[80..]);
        DefaultReservedBlockGid = EndianUtilities.ToUInt16LittleEndian(buffer[82..]);

        // Revision zero fixes both values even when the dynamic fields contain
        // other numbers. Advertised features still require the usual checks.
        if (RevisionLevel == OldRevision)
        {
            FirstInode = FirstNonReservedInode;
            InodeSize = Inode.LegacySize;
        }
        else
        {
            FirstInode = EndianUtilities.ToUInt32LittleEndian(buffer[84..]);
            InodeSize = EndianUtilities.ToUInt16LittleEndian(buffer[88..]);
        }

        BlockGroupNumber = EndianUtilities.ToUInt16LittleEndian(buffer[90..]);
        UniqueId = EndianUtilities.ToGuidLittleEndian(buffer[104..]);
        _volumeName = buffer.Slice(120, 16).ToArray();
        LastMountPoint = EndianUtilities.BytesToZString(buffer.Slice(136, 64));
        CompressionAlgorithmUsageBitmap = EndianUtilities.ToUInt32LittleEndian(buffer[200..]);

        PreallocateBlockCount = buffer[204];
        DirPreallocateBlockCount = buffer[205];
        ReservedGDTBlocks = EndianUtilities.ToUInt16LittleEndian(buffer[206..]);

        JournalSuperBlockUniqueId = EndianUtilities.ToGuidLittleEndian(buffer[208..]);
        JournalInode = EndianUtilities.ToUInt32LittleEndian(buffer[224..]);
        JournalDevice = EndianUtilities.ToUInt32LittleEndian(buffer[228..]);
        LastOrphan = EndianUtilities.ToUInt32LittleEndian(buffer[232..]);
        _userQuotaInode = EndianUtilities.ToUInt32LittleEndian(buffer[0x240..]);
        _groupQuotaInode = EndianUtilities.ToUInt32LittleEndian(buffer[0x244..]);
        _projectQuotaInode = EndianUtilities.ToUInt32LittleEndian(buffer[0x26c..]);
        OrphanFileInode = EndianUtilities.ToUInt32LittleEndian(buffer[0x280..]);
        HashSeed = new uint[4];
        HashSeed[0] = EndianUtilities.ToUInt32LittleEndian(buffer[236..]);
        HashSeed[1] = EndianUtilities.ToUInt32LittleEndian(buffer[240..]);
        HashSeed[2] = EndianUtilities.ToUInt32LittleEndian(buffer[244..]);
        HashSeed[3] = EndianUtilities.ToUInt32LittleEndian(buffer[248..]);
        DefaultHashVersion = buffer[252];
        DescriptorSize = EndianUtilities.ToUInt16LittleEndian(buffer[254..]);
        DefaultMountOptions = EndianUtilities.ToUInt32LittleEndian(buffer[256..]);
        FirstMetablockBlockGroup = EndianUtilities.ToUInt32LittleEndian(buffer[260..]);
        MkfsTime = EndianUtilities.ToUInt32LittleEndian(buffer[264..]);

        JournalBackup = new uint[17];
        for (var i = 0; i < 17; ++i)
        {
            JournalBackup[i] = EndianUtilities.ToUInt32LittleEndian(buffer[(268 + 4 * i)..]);
        }

        BlocksCountHigh = EndianUtilities.ToUInt32LittleEndian(buffer[336..]);
        ReservedBlocksCountHigh = EndianUtilities.ToUInt32LittleEndian(buffer[340..]);
        FreeBlocksCountHigh = EndianUtilities.ToUInt32LittleEndian(buffer[344..]);
        MinimumExtraInodeSize = EndianUtilities.ToUInt16LittleEndian(buffer[348..]);
        WantExtraInodeSize = EndianUtilities.ToUInt16LittleEndian(buffer[350..]);
        Flags = EndianUtilities.ToUInt32LittleEndian(buffer[352..]);
        RaidStride = EndianUtilities.ToUInt16LittleEndian(buffer[356..]);
        MultiMountProtectionInterval = EndianUtilities.ToUInt16LittleEndian(buffer[358..]);
        MultiMountProtectionBlock = EndianUtilities.ToUInt64LittleEndian(buffer[360..]);
        RaidStripeWidth = EndianUtilities.ToUInt32LittleEndian(buffer[368..]);
        LogGroupsPerFlex = buffer[372];

        OverheadClusters = EndianUtilities.ToUInt32LittleEndian(buffer[584..]);
        BackupGroup1 = EndianUtilities.ToUInt32LittleEndian(buffer[588..]);
        BackupGroup2 = EndianUtilities.ToUInt32LittleEndian(buffer[592..]);

        return 1024;
    }

    void IByteArraySerializable.WriteTo(Span<byte> buffer)
    {
        throw new NotImplementedException();
    }
}