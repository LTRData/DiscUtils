using System;
using System.IO;
using DiscUtils.Streams;

namespace DiscUtils.Ext;

/// <summary>Placement of primary and backup group descriptor blocks on a validated volume.</summary>
internal readonly struct GroupDescriptorLayout
{
    private readonly SuperBlock _sb;
    private readonly int _classicBlocks;

    public GroupDescriptorLayout(SuperBlock sb, int groups)
    {
        _sb = sb;
        DescriptorsPerBlock = (int)sb.BlockSize / sb.GroupDescriptorSize;
        BlockCount = MathUtilities.Ceil(groups, DescriptorsPerBlock);
        _classicBlocks = BlockCount;
        if ((sb.IncompatibleFeatures & IncompatibleFeatures.MetaBlockGroup) != 0)
        {
            // s_first_meta_bg counts descriptor blocks, not individual block groups.
            if (sb.FirstMetablockBlockGroup > BlockCount)
            {
                throw new IOException("Invalid ext first meta block group");
            }

            _classicBlocks = (int)sb.FirstMetablockBlockGroup;
            // The first classic prefix is maximal. Distributed prefixes need at most
            // two blocks, and every full group has at least eight. Only the last
            // group can be short. Check it even when it contains only a backup.
            ValidatePrefix(0);
            ValidatePrefix(groups - 1);
        }
        else if (PhysicalStart(0) + 1 + BlockCount > (long)sb.TotalBlocks)
        {
            throw new IOException("Ext group descriptor table exceeds the filesystem");
        }
    }

    public int DescriptorsPerBlock { get; }

    public int BlockCount { get; }

    private void ValidatePrefix(int group)
    {
        var start = PhysicalStart(group);
        var groupEnd = Math.Min((long)_sb.TotalBlocks, GroupStart(group) + _sb.BlocksPerGroup);
        if ((start < GroupStart(group)) || (PrefixLength(group, forSpaceAccounting: false) > groupEnd - start))
        {
            throw new IOException($"Invalid ext metadata prefix for group {group}");
        }
    }

    public long PrimaryBlock(int index)
    {
        if (index < _classicBlocks)
        {
            return PhysicalStart(0) + 1 + index;
        }

        var group = index * DescriptorsPerBlock;
        return PhysicalStart(group) + (_sb.HasSuperblock(group) ? 1 : 0);
    }

    public long GroupStart(int group) => _sb.FirstDataBlock + ((long)group * _sb.BlocksPerGroup);

    // The primary superblock is at byte 1024 even on 1 KiB bigalloc with first_data_block = 0.
    public long PhysicalStart(int group) => group == 0 ? 1024 / _sb.BlockSize : GroupStart(group);

    // The mapping has already been range-checked. Only the containing group's
    // fixed prefix is relevant, even when bitmap placement is flexible.
    public bool IsInPhysicalPrefix(long block)
    {
        var group = checked((int)((block - _sb.FirstDataBlock) / _sb.BlocksPerGroup));
        var offset = block - PhysicalStart(group);
        return offset >= 0 && offset < PrefixLength(group, forSpaceAccounting: false);
    }

    // Ordinary statfs charges reserved blocks at every superblock. Bigalloc
    // counts only clusters covering the super and GDT. Physical reservations
    // include the reserved blocks only before the layout transition.
    public long PrefixLength(int group, bool forSpaceAccounting)
    {
        var hasSuperblock = _sb.HasSuperblock(group);
        var classic = (_classicBlocks == BlockCount) || (group / DescriptorsPerBlock < _classicBlocks);
        var includeReserved = forSpaceAccounting ? !_sb.HasBigAlloc : classic;
        var reserved = hasSuperblock && includeReserved ? _sb.ReservedGDTBlocks : 0;
        if (classic)
        {
            return hasSuperblock ? 1L + _classicBlocks + reserved : 0;
        }

        // A short final metagroup does not move the nominal last replica.
        var slot = group % DescriptorsPerBlock;
        var descriptors = (slot < 2) || (slot == DescriptorsPerBlock - 1) ? 1 : 0;
        return (hasSuperblock ? 1L : 0L) + descriptors + reserved;
    }
}