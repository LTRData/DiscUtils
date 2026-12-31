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
using DiscUtils.Internal;
using DiscUtils.Streams;

namespace DiscUtils.Ext;

[Flags]
internal enum BlockGroupFlags : ushort
{
    InodeUninitialized = 0x1,
    BlockUninitialized = 0x2
}

internal class BlockGroup64 : BlockGroup
{
    private int _descriptorSize;

    public ushort FreeInodesCountHigh;
    public ushort UsedDirsCountHigh;

    public BlockGroup64(int descriptorSize)
    {
        _descriptorSize = descriptorSize;
    }

    public override int Size => _descriptorSize;

    public override int ReadFrom(ReadOnlySpan<byte> buffer)
    {
        base.ReadFrom(buffer);

        BlockBitmapBlock |= (long)EndianUtilities.ToUInt32LittleEndian(buffer[0x20..]) << 32;
        InodeBitmapBlock |= (long)EndianUtilities.ToUInt32LittleEndian(buffer[0x24..]) << 32;
        InodeTableBlock |= (long)EndianUtilities.ToUInt32LittleEndian(buffer[0x28..]) << 32;
        FreeBlocksCount |= (uint)EndianUtilities.ToUInt16LittleEndian(buffer[0x2C..]) << 16;
        FreeInodesCountHigh = EndianUtilities.ToUInt16LittleEndian(buffer[0x2E..]);
        UsedDirsCountHigh = EndianUtilities.ToUInt16LittleEndian(buffer[0x30..]);
        BlockBitmapChecksum |= (uint)EndianUtilities.ToUInt16LittleEndian(buffer[0x38..]) << 16;
        InodeBitmapChecksum |= (uint)EndianUtilities.ToUInt16LittleEndian(buffer[0x3a..]) << 16;

        return _descriptorSize;
    }
}

internal class BlockGroup : IByteArraySerializable
{
    public const int DescriptorSize = 32;

    public long BlockBitmapBlock;
    public uint FreeBlocksCount;
    public ushort FreeInodesCount;
    public long InodeBitmapBlock;
    public long InodeTableBlock;
    public ushort UsedDirsCount;
    public BlockGroupFlags Flags;
    public uint BlockBitmapChecksum;
    public uint InodeBitmapChecksum;

    public virtual int Size => DescriptorSize;

    /// <summary>Validates an entire descriptor using its absolute group number before its metadata addresses are read.</summary>
    internal static void ValidateChecksum(SuperBlock superblock, int groupNumber, ReadOnlySpan<byte> descriptor)
    {
        if (!superblock.HasGroupDescriptorChecksum)
        {
            return;
        }

        const int ChecksumOffset = 0x1e;
        var prefix = descriptor[..ChecksumOffset];
        var suffix = descriptor[(ChecksumOffset + sizeof(ushort))..];
        var storedChecksum = EndianUtilities.ToUInt16LittleEndian(descriptor[ChecksumOffset..]);
        Span<byte> group = stackalloc byte[sizeof(uint)];
        EndianUtilities.WriteBytesLittleEndian((uint)groupNumber, group);

        ushort expectedChecksum;
        if (superblock.HasMetadataChecksum)
        {
            // metadata_csum takes precedence; the checksum field participates as two zero bytes.
            Span<byte> zeroChecksum = stackalloc byte[sizeof(ushort)];
            zeroChecksum.Clear();
            var crc = Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, superblock.ChecksumSeed, group);
            crc = Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, crc, prefix);
            crc = Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, crc, zeroChecksum);
            crc = Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, crc, suffix);
            expectedChecksum = unchecked((ushort)crc);
        }
        else
        {
            // Legacy gdt_csum uses CRC-16 over the raw UUID and skips the checksum field.
            Span<byte> uuid = stackalloc byte[16];
            EndianUtilities.WriteBytesLittleEndian(superblock.UniqueId, uuid);
            var crc = Crc16LittleEndian.ComputeRaw(ushort.MaxValue, uuid);
            crc = Crc16LittleEndian.ComputeRaw(crc, group);
            crc = Crc16LittleEndian.ComputeRaw(crc, prefix);
            expectedChecksum = Crc16LittleEndian.ComputeRaw(crc, suffix);
        }

        if (storedChecksum != expectedChecksum)
        {
            throw new IOException($"Invalid ext group descriptor checksum for group {groupNumber}");
        }
    }

    public virtual int ReadFrom(ReadOnlySpan<byte> buffer)
    {
        BlockBitmapBlock = EndianUtilities.ToUInt32LittleEndian(buffer);
        InodeBitmapBlock = EndianUtilities.ToUInt32LittleEndian(buffer[4..]);
        InodeTableBlock = EndianUtilities.ToUInt32LittleEndian(buffer[8..]);
        FreeBlocksCount = EndianUtilities.ToUInt16LittleEndian(buffer[12..]);
        FreeInodesCount = EndianUtilities.ToUInt16LittleEndian(buffer[14..]);
        UsedDirsCount = EndianUtilities.ToUInt16LittleEndian(buffer[16..]);
        Flags = (BlockGroupFlags)EndianUtilities.ToUInt16LittleEndian(buffer[0x12..]);
        BlockBitmapChecksum = EndianUtilities.ToUInt16LittleEndian(buffer[0x18..]);
        InodeBitmapChecksum = EndianUtilities.ToUInt16LittleEndian(buffer[0x1a..]);

        return DescriptorSize;
    }

    void IByteArraySerializable.WriteTo(Span<byte> buffer)
    {
        throw new NotImplementedException();
    }
}
