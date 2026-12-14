using DiscUtils.Streams;
using System;
using System.IO;
using static DiscUtils.Streams.EndianUtilities;

namespace DiscUtils.Lvm;

/// <summary>Validates an offline, fully synchronized dm-raid mirror. No recovery or replay is attempted.</summary>
internal static class Raid1Metadata
{
    // Linux drivers/md/dm-raid.c, dm_raid_superblock with the 1.9.0 extensions.
    // The MD bitmap starts 4096 bytes into the separate metadata LV.
    private const int BitmapOffset = 4096;
    private const int BitmapHeaderSize = 256;

    internal static ulong ReadCleanGeneration(Stream metadata, int index, int count, ulong sectors, ulong regionSize)
    {
        Span<byte> header = stackalloc byte[PhysicalVolume.SECTOR_SIZE];
        metadata.ReadExactly(header);
        if (ToUInt32LittleEndian(header) != 0x64526d44 || ToUInt32LittleEndian(header[4..]) != 1 ||
            ToUInt32LittleEndian(header[144..]) != 0)
        {
            throw new IOException("Unrecognized dm-raid superblock or feature flags");
        }

        if (ToUInt32LittleEndian(header[8..]) != count || ToUInt32LittleEndian(header[12..]) != index ||
            ToUInt32LittleEndian(header[48..]) != 1 || ToUInt32LittleEndian(header[72..]) != 1 ||
            ToUInt64LittleEndian(header[88..]) != sectors || ToUInt64LittleEndian(header[112..]) != sectors ||
            !BufferUtilities.IsAllZeros(header[96..112])) // current and proposed data offsets
        {
            throw new IOException("Inconsistent dm-raid mirror geometry");
        }

        var events = ToUInt64LittleEndian(header[16..]);
        if (events == 0 || ToUInt64LittleEndian(header[24..]) != 0 || !BufferUtilities.IsAllZeros(header[120..144]) ||
            ToUInt64LittleEndian(header[32..]) != ulong.MaxValue || // recovery
            ToUInt64LittleEndian(header[40..]) != ulong.MaxValue || // resync
            ToUInt64LittleEndian(header[64..]) != ulong.MaxValue || // reshape
            !BufferUtilities.IsAllZeros(header[52..64]) || !BufferUtilities.IsAllZeros(header[76..88]))
        {
            throw new IOException("Failed, unsynchronized or reshaping dm-raid mirror");
        }

        CheckBitmap(metadata, events, sectors, regionSize);
        return events;
    }

    private static void CheckBitmap(Stream metadata, ulong events, ulong sectors, ulong regionSize)
    {
        // Match dm-raid's validate_region_size bounds before walking any bitmap bytes.
        if (regionSize == 0 || regionSize > sectors || regionSize < (sectors >> 21) ||
            regionSize > uint.MaxValue / PhysicalVolume.SECTOR_SIZE ||
            !MathUtilities.IsPowerOfTwo(regionSize))
        {
            throw new IOException("Invalid RAID1 region size");
        }

        var regions = (sectors - 1) / regionSize + 1;
        if (metadata.Length < BitmapOffset + BitmapHeaderSize + (long)((regions + 7) / 8))
        {
            throw new IOException("Truncated RAID1 bitmap");
        }

        // Linux drivers/md/md-bitmap.h, bitmap_super_t, little-endian v4 only.
        Span<byte> buffer = stackalloc byte[512];
        metadata.Position = BitmapOffset;
        metadata.ReadExactly(buffer[..BitmapHeaderSize]);
        if (ToUInt32LittleEndian(buffer) != 0x6d746962 || ToUInt32LittleEndian(buffer[4..]) != 4 ||
            ToUInt64LittleEndian(buffer[24..]) != events || ToUInt64LittleEndian(buffer[32..]) > events ||
            ToUInt64LittleEndian(buffer[40..]) != sectors || ToUInt32LittleEndian(buffer[48..]) != 0 ||
            ToUInt32LittleEndian(buffer[52..]) != regionSize * PhysicalVolume.SECTOR_SIZE)
        {
            throw new IOException("Stale or incompatible RAID1 bitmap");
        }

        // Only bits covering actual regions are meaningful. Padding bits may be set.
        while (regions > 0)
        {
            var bits = (int)Math.Min(regions, (ulong)buffer.Length * 8);
            metadata.ReadExactly(buffer[..((bits + 7) / 8)]);
            if (!BufferUtilities.IsAllZeros(buffer[..(bits / 8)]) ||
                (bits % 8 != 0 && (buffer[bits / 8] & ((1 << (bits % 8)) - 1)) != 0))
            {
                throw new IOException("RAID1 bitmap contains unsynchronized regions");
            }

            regions -= (ulong)bits;
        }
    }
}
