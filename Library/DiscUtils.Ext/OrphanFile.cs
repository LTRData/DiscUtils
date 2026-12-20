using System;
using System.Buffers;
using System.IO;
using DiscUtils.Internal;
using DiscUtils.Streams;
using DiscUtils.Streams.Compatibility;

namespace DiscUtils.Ext;

/// <summary>Validate the stored orphan file without processing its recovery entries.</summary>
internal static class OrphanFile
{
    private const int MaxBlocks = 512;
    private const uint Magic = 0x0b10ca04;

    internal static void Validate(Context context, Inode inode, uint number)
    {
        // Linux uses the inode's block map even when its mode denotes a directory.
        if (inode.FileType is not (UnixFileType.Regular or UnixFileType.Directory))
        {
            throw new IOException($"Invalid ext orphan inode type for inode {number}");
        }

        var size = (int)context.SuperBlock.BlockSize;
        if (inode.FileSize > (long)MaxBlocks * size)
        {
            throw new IOException($"Invalid ext orphan file size for inode {number}");
        }

        // ext4_init_orphan_info checks the byte limit before ignoring a partial last block.
        var blocks = inode.FileSize / size;
        if (blocks == 0)
        {
            return;
        }

        if (inode.GetContentBuffer(context) is not IFileBuffer file)
        {
            throw new IOException($"Invalid ext orphan block map for inode {number}");
        }

        var buffer = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            var data = buffer.AsMemory(0, size);
            var logical = 0L;
            foreach (var run in file.ReadLogicalBlocks(0, data))
            {
                if (run.State == LogicalBlockState.Unmapped || run.PhysicalBlock is not long first)
                {
                    throw new IOException($"Invalid ext orphan file hole in inode {number} at block {logical}");
                }

                if (run.Count <= 0 || run.Count > blocks - logical)
                {
                    throw new IOException($"Invalid ext orphan block map for inode {number} at block {logical}");
                }

                for (var i = 0L; i < run.Count; i++, logical++)
                {
                    var physical = first + i;
                    if (run.State == LogicalBlockState.Unwritten)
                    {
                        // Only this metadata read uses stored bytes behind an unwritten mapping.
                        // Ordinary reads must still return zeros and directory reads reject it.
                        context.RawStream.Position = checked(physical * size);
                        context.RawStream.ReadExactly(data.Span);
                    }

                    if (EndianUtilities.ToUInt32LittleEndian(data.Span[^8..]) != Magic)
                    {
                        throw new IOException($"Invalid ext orphan block magic in inode {number} at block {logical}");
                    }

                    if (context.SuperBlock.HasMetadataChecksum && !ChecksumMatches(data.Span, inode.ChecksumSeed, physical))
                    {
                        throw new IOException($"Invalid ext orphan block checksum in inode {number} at block {logical}");
                    }
                }
            }

            if (logical != blocks)
            {
                throw new IOException($"Invalid ext orphan block map for inode {number} at block {logical}");
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // The CRC binds the slots to their physical filesystem block and excludes both tail words.
    private static bool ChecksumMatches(ReadOnlySpan<byte> data, uint seed, long physical)
    {
        Span<byte> address = stackalloc byte[sizeof(ulong)];
        EndianUtilities.WriteBytesLittleEndian((ulong)physical, address);
        var crc = Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, seed, address);
        crc = Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, crc, data[..^8]);
        return EndianUtilities.ToUInt32LittleEndian(data[^4..]) == crc;
    }
}
