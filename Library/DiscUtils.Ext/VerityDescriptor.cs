using System;
using System.IO;
using DiscUtils.Streams;

namespace DiscUtils.Ext;

/// <summary>Structural checks for the kernel's stored v1 descriptor. The root and signature
/// are opaque. The calculated span establishes placement only, without reading the tree.</summary>
internal static class VerityDescriptor
{
    internal const int HeaderSize = 256;
    internal const int MaxSize = 16384;

    internal static void Validate(ReadOnlySpan<byte> descriptor, long fileSize, long blockSize, long treeSpan)
    {
        if (descriptor[0] != 1)
        {
            throw new IOException("Invalid ext verity descriptor version");
        }

        // Unlike the user-facing digest input, the on-disk descriptor stores sig_size at 4.
        if ((descriptor[3] > 32) || !BufferUtilities.IsAllZeros(descriptor[112..HeaderSize])
            || (EndianUtilities.ToUInt32LittleEndian(descriptor[4..]) > (descriptor.Length - HeaderSize)))
        {
            throw new IOException("Invalid ext verity descriptor fields");
        }

        if (EndianUtilities.ToUInt64LittleEndian(descriptor[8..]) != (ulong)fileSize)
        {
            throw new IOException("Invalid ext verity data size");
        }

        var digestSize = descriptor[1] switch
        {
            1 => 32,
            2 => 64,
            0 => throw new IOException("Invalid ext verity hash algorithm"),
            _ => throw new NotSupportedException("Unsupported ext verity hash algorithm")
        };

        var log = descriptor[2];
        if ((log is < 10 or > 16) || ((1L << log) > blockSize))
        {
            throw new IOException("Invalid ext verity block size");
        }

        // Both sizes are powers of two. Even the smallest fanout is 16. The owner
        // is bounded by the ext4 logical address space, independently of host pages.
        var merkleBlockSize = 1L << log;
        var fanout = merkleBlockSize / digestSize;
        var count = MathUtilities.Ceil(fileSize, merkleBlockSize);
        var total = 0L;
        for (var level = 0; count > 1; level++)
        {
            if (level == 8)
            {
                throw new NotSupportedException("Unsupported ext verity tree depth");
            }

            count = MathUtilities.Ceil(count, fanout);
            total = checked(total + count);
        }

        if (MathUtilities.RoundUp(checked(total * merkleBlockSize), blockSize) != treeSpan)
        {
            throw new IOException("Invalid ext verity tree geometry");
        }
    }
}