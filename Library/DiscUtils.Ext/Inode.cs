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

internal struct Inode
{
    internal const int LegacySize = 128;
    internal const int DirectBlockCount = 12;
    internal const int HeaderSize = 36;

    /// <summary>CRC-32C state derived from the filesystem metadata seed, inode number and generation.</summary>
    public uint ChecksumSeed { get; }

    internal uint AttributeHash { get; }

    public DateTime AccessTimeUtc;
    public DateTime ChangeTimeUtc;
    public DateTime? BirthTimeUtc;
    public uint DeletionTime;

    /// <summary>Physical attribute block, or zero when only inode storage is available.</summary>
    internal long AttributeBlock { get; }

    public uint DeviceId { get; }
    public uint[] DirectBlocks;
    public uint DoubleIndirectBlock;

    public ExtentBlock Extents;

    // Set only for namespace extent trees. Internal readers have their own mapping policies.
    internal Action<long, int> ValidateExtent;
    // Logical file/link bytes, or the complete parent word and both directory regions.
    internal byte[] ResidentData { get; }
    private readonly bool _incompleteInlineData;
    public long FileSize;
    public uint FileVersion;
    public InodeFlags Flags;
    public uint FragAddress;
    public byte Fragment;
    public byte FragmentSize;
    public ushort GroupIdHigh;
    public ushort GroupIdLow;
    public uint IndirectBlock;
    public ushort LinksCount;
    public ushort Mode;
    public DateTime ModificationTimeUtc;
    public uint TripleIndirectBlock;
    public ushort UserIdHigh;
    public ushort UserIdLow;

    public UnixFileType FileType => TypeFromMode(Mode);

    internal static UnixFileType TypeFromMode(ushort mode) => (UnixFileType)(mode >> 12);

    internal bool IsSpecial => FileType is UnixFileType.Character or UnixFileType.Block or UnixFileType.Fifo or UnixFileType.Socket;

    /// <summary>Check the same fixed fields for lazy classification and full inode reads.</summary>
    internal static (ushort Mode, ushort Links, InodeFlags Flags) ReadHeader(ReadOnlySpan<byte> buffer,
        SuperBlock superBlock, uint inodeNumber, uint attributeOwner = 0)
    {
        var mode = EndianUtilities.ToUInt16LittleEndian(buffer);
        var type = TypeFromMode(mode);
        var links = EndianUtilities.ToUInt16LittleEndian(buffer[26..]);
        var flags = (InodeFlags)EndianUtilities.ToUInt32LittleEndian(buffer[32..]);
        if (type is not (UnixFileType.Regular or UnixFileType.Directory or UnixFileType.Link
            or UnixFileType.Character or UnixFileType.Block or UnixFileType.Fifo or UnixFileType.Socket))
        {
            throw new IOException($"Invalid ext mode for inode {inodeNumber}");
        }

        if (links == 0)
        {
            throw new IOException($"Invalid ext link count for inode {inodeNumber}");
        }

        if ((attributeOwner != 0) && ((flags & InodeFlags.EaInode) == 0))
        {
            throw InodeAttributes.InvalidValue(attributeOwner, inodeNumber, "missing EA_INODE flag");
        }

        if ((attributeOwner == 0) && ((flags & InodeFlags.EaInode) != 0))
        {
            // EA value inodes repurpose the three legacy timestamps for attribute metadata.
            throw new IOException($"Invalid ext attribute value inode role for inode {inodeNumber}");
        }

        if (((flags & InodeFlags.InlineData) != 0 && (flags & InodeFlags.ExtentsUsed) != 0)
            || ((flags & InodeFlags.Casefold) != 0 && (superBlock.IncompatibleFeatures & IncompatibleFeatures.Casefold) == 0)
            || (type == UnixFileType.Link && (flags & (InodeFlags.ImmutableFile | InodeFlags.AppendOnly)) != 0))
        {
            throw new IOException($"Invalid ext flags for inode {inodeNumber}");
        }

        if ((flags & InodeFlags.IndexedDirectory) != 0 && superBlock.HasMetadataChecksum
            && (superBlock.CompatibleFeatures & CompatibleFeatures.DirectoryIndex) == 0)
        {
            throw new IOException($"Invalid ext directory index flag in inode {inodeNumber} without DIR_INDEX");
        }

        return (mode, links, flags);
    }

    /// <summary>
    /// Checks the complete inode record and returns its metadata checksum seed without parsing its payload.
    /// </summary>
    internal static uint ValidateMetadata(ReadOnlySpan<byte> buffer, SuperBlock superBlock, uint inodeNumber, out int extraSize)
    {
        if (buffer.Length != superBlock.InodeSize || buffer.Length < LegacySize || buffer.Length == LegacySize + 1)
        {
            throw new IOException("Truncated ext inode");
        }

        extraSize = buffer.Length == LegacySize ? 0 : EndianUtilities.ToUInt16LittleEndian(buffer[LegacySize..]);
        if (extraSize > buffer.Length - LegacySize || (extraSize % 4) != 0)
        {
            throw new IOException("Invalid ext inode extra size");
        }

        if (!superBlock.HasMetadataChecksum)
        {
            return 0;
        }

        Span<byte> number = stackalloc byte[sizeof(uint)];
        EndianUtilities.WriteBytesLittleEndian(inodeNumber, number);
        var seed = Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, superBlock.ChecksumSeed, number);
        seed = Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, seed, buffer.Slice(100, sizeof(uint)));
        if (!superBlock.HasInodeChecksum)
        {
            return seed;
        }

        const int ChecksumLowOffset = 124;
        const int ChecksumHighOffset = 130;
        var hasHigh = extraSize >= 4;
        uint storedChecksum = EndianUtilities.ToUInt16LittleEndian(buffer[ChecksumLowOffset..]);
        Span<byte> zeroChecksum = stackalloc byte[sizeof(ushort)];
        zeroChecksum.Clear();
        var crc = Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, seed, buffer[..ChecksumLowOffset]);
        crc = Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, crc, zeroChecksum);
        if (hasHigh)
        {
            storedChecksum |= (uint)EndianUtilities.ToUInt16LittleEndian(buffer[ChecksumHighOffset..]) << 16;
            crc = Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, crc, buffer[(ChecksumLowOffset + sizeof(ushort))..ChecksumHighOffset]);
            crc = Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, crc, zeroChecksum);
            crc = Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, crc, buffer[(ChecksumHighOffset + sizeof(ushort))..]);
        }
        else
        {
            // High checksum bytes outside the declared extra fields participate as ordinary data.
            crc = Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, crc, buffer[(ChecksumLowOffset + sizeof(ushort))..]);
            crc &= ushort.MaxValue;
        }

        if (crc != storedChecksum)
        {
            throw new IOException($"Invalid ext inode checksum for inode {inodeNumber}");
        }

        return seed;
    }

    public Inode(ReadOnlySpan<byte> buffer, SuperBlock superBlock, uint inodeNumber)
        : this(buffer, superBlock, inodeNumber, false, out _)
    {
    }

#nullable enable annotations
    internal Inode(ReadOnlySpan<byte> buffer, SuperBlock superBlock, uint inodeNumber, bool capture,
        out InodeAttributes? attributes, uint attributeOwner = 0)
#nullable restore annotations
    {
        ChecksumSeed = ValidateMetadata(buffer, superBlock, inodeNumber, out var extraSize);

        (Mode, LinksCount, Flags) = ReadHeader(buffer, superBlock, inodeNumber, attributeOwner);

        // Bytes beyond the declared fields can hold inline attributes, even in a large inode.
        var fields = buffer[..(LegacySize + extraSize)];
        attributes = null;
        (int Offset, int Size)? inlineData = null;

        AttributeBlock = EndianUtilities.ToUInt32LittleEndian(buffer[104..]);
        if (superBlock.Has64Bit)
        {
            AttributeBlock |= (long)EndianUtilities.ToUInt16LittleEndian(buffer[118..]) << 32;
        }

        if (!FileBuffer.IsValidBlock(superBlock, (ulong)AttributeBlock))
        {
            throw new IOException($"Invalid ext attribute block pointer for inode {inodeNumber}: {AttributeBlock}");
        }

        if (attributeOwner != 0)
        {
            // EA_INODE stores a checksum in atime and a 64-bit reference count in
            // ctime and osd1. Neither word is a timestamp or a generation number.
            var references = ((ulong)EndianUtilities.ToUInt32LittleEndian(buffer[12..]) << 32)
                | EndianUtilities.ToUInt32LittleEndian(buffer[36..]);
            if (!superBlock.HasEaInode || (FileType != UnixFileType.Regular) || (LinksCount != 1)
                || (references == 0) || ((Flags & InodeFlags.InlineData) != 0) || (AttributeBlock != 0)
                || ((extraSize != 0) && InodeAttributes.HasMagic(buffer[fields.Length..])))
            {
                throw InodeAttributes.InvalidValue(attributeOwner, inodeNumber, "invalid value inode");
            }

            AttributeHash = EndianUtilities.ToUInt32LittleEndian(buffer[8..]);
        }
        else
        {
            if (extraSize != 0)
            {
                attributes = InodeAttributes.Validate(buffer[fields.Length..], inodeNumber, superBlock, capture, out inlineData);
            }

            AccessTimeUtc = ReadTime(fields, 8, 140);
            ChangeTimeUtc = ReadTime(fields, 12, 132);
            ModificationTimeUtc = ReadTime(fields, 16, 136);
            BirthTimeUtc = fields.Length >= 148 ? ReadTime(fields, 144, 148) : null;

            UserIdLow = EndianUtilities.ToUInt16LittleEndian(buffer[2..]);
            DeletionTime = EndianUtilities.ToUInt32LittleEndian(buffer[20..]);
            GroupIdLow = EndianUtilities.ToUInt16LittleEndian(buffer[24..]);
            UserIdHigh = EndianUtilities.ToUInt16LittleEndian(buffer[120..]);
            GroupIdHigh = EndianUtilities.ToUInt16LittleEndian(buffer[122..]);
        }

        FileSize = EndianUtilities.ToUInt32LittleEndian(buffer[4..]);

        // With LARGEDIR Linux interprets i_size_high for all inode types.
        if (superBlock.HasLargeDirectory || FileType == UnixFileType.Regular)
        {
            FileSize |= (long)EndianUtilities.ToUInt32LittleEndian(buffer[108..]) << 32;
        }

        var extents = (Flags & InodeFlags.ExtentsUsed) != 0;
        if (FileSize < 0 || FileSize > (extents ? superBlock.MaxExtentBytes : superBlock.MaxIndirectBytes))
        {
            throw new IOException($"Invalid ext file size for inode {inodeNumber}");
        }

        FileVersion = EndianUtilities.ToUInt32LittleEndian(buffer[100..]);
        FragAddress = EndianUtilities.ToUInt32LittleEndian(buffer[112..]);
        Fragment = buffer[116];
        FragmentSize = buffer[117];

        // Special files never have a block map, even with EXTENTS_FL or a nonzero size.
        if (IsSpecial)
        {
            if (FileType is UnixFileType.Character or UnixFileType.Block)
            {
                var oldDevice = EndianUtilities.ToUInt32LittleEndian(buffer[40..]);
                DeviceId = oldDevice != 0 ? oldDevice : EndianUtilities.ToUInt32LittleEndian(buffer[44..]);
            }

            return;
        }

        var link = FileType == UnixFileType.Link;
        if (link && ((FileSize <= 0) || (FileSize >= superBlock.BlockSize)))
        {
            throw new IOException("Invalid ext symbolic link");
        }

        if ((Flags & InodeFlags.InlineData) != 0)
        {
            if ((Flags & InodeFlags.Encrypted) != 0)
            {
                throw new NotSupportedException("Encrypted ext inline data is unsupported");
            }

            var directory = FileType == UnixFileType.Directory;
            var body = buffer[fields.Length..];
            if (inlineData is not { } tail)
            {
                if (link)
                {
                    throw new IOException("Missing ext inline symbolic link data");
                }

                // A truncated empty file can retain the flag and an empty body
                // table after removal of system.data. There are no bytes to infer.
                if (!directory && (FileSize == 0) && (AttributeBlock == 0) && (extraSize != 0)
                    && (body.Length >= 8) && InodeAttributes.HasMagic(body)
                    && (EndianUtilities.ToUInt32LittleEndian(body[4..]) == 0)
                    && (EndianUtilities.ToUInt32LittleEndian(buffer[28..]) == 0)
                    && (EndianUtilities.ToUInt16LittleEndian(buffer[116..]) == 0)
                    && BufferUtilities.IsAllZeros(buffer.Slice(40, 60)))
                {
                    ResidentData = [];
                }
                else if (superBlock.HasInlineData)
                {
                    throw new IOException("Missing ext inline data attribute");
                }

                return;
            }

            // The local attribute bounds directory records independently of i_size.
            var capacity = 60 + tail.Size;
            if (!directory && (FileSize > capacity))
            {
                if (link)
                {
                    throw new IOException("Invalid ext inline symbolic link length");
                }

                // Keep stat and independent attributes available. Do not invent
                // a zero-filled suffix or return a partial file.
                _incompleteInlineData = true;
                return;
            }

            // With EA_INODE, Linux still classifies short links as fast.
            if (link && superBlock.HasEaInode && (FileSize < 60) && (buffer[40 + (int)FileSize] != 0))
            {
                throw new IOException("Invalid ext fast symbolic link");
            }

            var size = directory ? capacity : (int)FileSize;
            ResidentData = new byte[size];
            buffer.Slice(40, Math.Min(size, 60)).CopyTo(ResidentData);
            if (size > 60)
            {
                body.Slice(sizeof(uint) + tail.Offset, size - 60).CopyTo(ResidentData.AsSpan(60));
            }

            return;
        }

        if (link && IsFastSymlink(buffer, superBlock))
        {
            // Linux checks fast links before the extents flag. The target and its terminator
            // must both fit in the 60-byte i_block field.
            if (FileSize >= 60 || buffer[40 + (int)FileSize] != 0)
            {
                throw new IOException("Invalid ext fast symbolic link");
            }

            ResidentData = buffer.Slice(40, (int)FileSize).ToArray();
        }
        else if (extents)
        {
            // i_block ends at i_generation, even in a large inode.
            Extents = EndianUtilities.ToStruct<ExtentBlock>(buffer.Slice(40, 60));
        }
        else
        {
            DirectBlocks = new uint[DirectBlockCount];
            for (var i = 0; i < DirectBlocks.Length; ++i)
            {
                DirectBlocks[i] = EndianUtilities.ToUInt32LittleEndian(buffer[(40 + i * 4)..]);
                FileBuffer.ValidateBlock(superBlock, DirectBlocks[i]);
            }

            IndirectBlock = EndianUtilities.ToUInt32LittleEndian(buffer[88..]);
            DoubleIndirectBlock = EndianUtilities.ToUInt32LittleEndian(buffer[92..]);
            TripleIndirectBlock = EndianUtilities.ToUInt32LittleEndian(buffer[96..]);
        }
    }

    private static DateTime ReadTime(ReadOnlySpan<byte> fields, int secondsOffset, int extraOffset)
    {
        var extra = fields.Length >= extraOffset + 4 ? EndianUtilities.ToUInt32LittleEndian(fields[extraOffset..]) : 0U;
        var nanoseconds = extra >> 2;

        // The low word is signed. Epoch bits add whole 2^32-second periods.
        var seconds = EndianUtilities.ToInt32LittleEndian(fields[secondsOffset..]) + ((long)(extra & 3) << 32);
        // AddTicks also carries a noncanonical fraction of a second or more without losing the inode.
        return DateTimeOffset.FromUnixTimeSeconds(seconds).AddTicks(nanoseconds / 100).UtcDateTime;
    }

    private readonly bool IsFastSymlink(ReadOnlySpan<byte> buffer, SuperBlock superBlock)
    {
        // EA value allocations can also contribute to i_blocks.
        if (superBlock.HasEaInode)
        {
            return FileSize < 60;
        }

        // An external attribute block charges one allocation cluster to i_blocks.
        // Compare in the stored units to avoid overflowing a large block count.
        var hugeFile = (superBlock.ReadOnlyCompatibleFeatures & ReadOnlyCompatibleFeatures.HugeFile) != 0;
        long blocks = EndianUtilities.ToUInt32LittleEndian(buffer[28..]);
        if (hugeFile)
        {
            blocks |= (long)EndianUtilities.ToUInt16LittleEndian(buffer[116..]) << 32;
        }

        var unitsPerBlock = hugeFile && (Flags & InodeFlags.HugeFile) != 0 ? 1 : superBlock.BlockSize / 512;
        var attributeUnits = AttributeBlock == 0 ? 0 : superBlock.BlocksPerCluster * unitsPerBlock;
        if (blocks < attributeUnits)
        {
            throw new IOException("Invalid ext symbolic link attribute allocation");
        }

        return blocks == attributeUnits;
    }

    internal IFileBuffer GetMappedBuffer(Context context, Action<long> validateBlock = null)
        => (Flags & InodeFlags.ExtentsUsed) != 0
            ? new ExtentsFileBuffer(context, this, validateBlock)
            : new FileBuffer(context, this, validateBlock);

    public IBuffer GetContentBuffer(Context context)
    {
        if (IsSpecial)
        {
            if (FileSize != 0)
            {
                throw new NotSupportedException("Cannot read special file contents from an ext image");
            }

            return new StreamBuffer(new MemoryStream(Array.Empty<byte>(), false), Ownership.Dispose);
        }

        if (ResidentData != null)
        {
            if (FileType == UnixFileType.Directory)
            {
                throw new IOException("Cannot open an inline directory as a file");
            }

            return new ResidentFileBuffer(ResidentData);
        }

        if (_incompleteInlineData)
        {
            throw new IOException("Ext file size exceeds inline storage");
        }

        if ((Flags & InodeFlags.InlineData) != 0)
        {
            throw new NotSupportedException("Inline ext file contents are unsupported");
        }

        return GetMappedBuffer(context);
    }
}