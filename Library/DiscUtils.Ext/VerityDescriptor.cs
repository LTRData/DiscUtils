using System;
using System.IO;
using DiscUtils.Streams;

namespace DiscUtils.Ext;

/// <summary>Validated v1 geometry and hash inputs retained independently of the descriptor buffer.</summary>
internal sealed class VerityDescriptor
{
    internal const int HeaderSize = 256;
    internal const int MaxSize = 16384;

    private VerityDescriptor(ReadOnlySpan<byte> descriptor, int digestSize, int blockSize, long[] levels)
    {
        BlockSize = blockSize;
        UnitSize = 1 << descriptor[2];
        Root = descriptor.Slice(16, digestSize).ToArray();
        Salt = descriptor.Slice(80, descriptor[3]).ToArray();
        Levels = levels;
    }

    internal int BlockSize { get; }
    internal int UnitSize { get; }
    internal ReadOnlyMemory<byte> Root { get; }
    internal ReadOnlyMemory<byte> Salt { get; }

    /// <summary>Logical byte offsets indexed from the leaf level upwards.</summary>
    internal ReadOnlyMemory<long> Levels { get; }

    internal static VerityDescriptor Validate(ReadOnlySpan<byte> descriptor, long fileSize, long blockSize,
        long start, long position)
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
        Span<long> counts = stackalloc long[8];
        var depth = 0;
        while (count > 1)
        {
            if (depth == counts.Length)
            {
                throw new NotSupportedException("Unsupported ext verity tree depth");
            }

            count = MathUtilities.Ceil(count, fanout);
            counts[depth++] = count;
            total = checked(total + count);
        }

        if (MathUtilities.RoundUp(checked(total * merkleBlockSize), blockSize) != position - start)
        {
            throw new IOException("Invalid ext verity tree geometry");
        }

        // The root level is stored first. Only the complete tree is rounded to a filesystem block.
        var levels = new long[depth];
        for (var i = depth - 1; i >= 0; i--)
        {
            levels[i] = start;
            start = checked(start + (counts[i] * merkleBlockSize));
        }

        return new VerityDescriptor(descriptor, digestSize, (int)blockSize, levels);
    }
}