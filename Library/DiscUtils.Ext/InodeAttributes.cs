using DiscUtils.Internal;
using DiscUtils.Streams;
using DiscUtils.Streams.Compatibility;
using System;
using System.Collections.Generic;
using System.IO;

#nullable enable

namespace DiscUtils.Ext;

/// <summary>Validates inode-body attributes and reads a complete external attribute block.</summary>
internal sealed class InodeAttributes
{
    private const int EntrySize = 16;
    private const int Alignment = 4;
    private const uint Magic = 0xea020000;
    private const int HeaderSize = 32;

    private InodeAttributes((byte Index, ReadOnlyMemory<byte> Name, ReadOnlyMemory<byte> Value)[] entries)
    {
        Entries = entries;
    }

    /// <summary>Raw entries in storage order, backed by the owned storage.</summary>
    internal IReadOnlyList<(byte Index, ReadOnlyMemory<byte> Name, ReadOnlyMemory<byte> Value)> Entries { get; }

    /// <summary>Returns null for a missing key and an empty slice for a present empty value.</summary>
    internal ReadOnlyMemory<byte>? Find(byte index, ReadOnlySpan<byte> name)
    {
        foreach (var entry in Entries)
        {
            if ((entry.Index == index) && entry.Name.Span.SequenceEqual(name))
            {
                return entry.Value;
            }
        }

        return null;
    }

    /// <summary>Read only on demand, after full inode and physical pointer validation.</summary>
    internal static InodeAttributes? ReadExternal(Context context, uint inodeNumber, long block)
    {
        if (block == 0)
        {
            return null;
        }

        var sb = context.SuperBlock;
        var buffer = new byte[sb.BlockSize];
        context.RawStream.Position = checked(block * sb.BlockSize);
        context.RawStream.ReadExactly(buffer.AsSpan());
        ReadOnlySpan<byte> data = buffer;
        if ((EndianUtilities.ToUInt32LittleEndian(data) != Magic)
            || (EndianUtilities.ToUInt32LittleEndian(data[8..]) != 1))
        {
            throw Invalid(inodeNumber, $"invalid header in block {block}");
        }

        if (sb.HasMetadataChecksum && !ChecksumMatches(data, sb.ChecksumSeed, block))
        {
            throw Invalid(inodeNumber, $"invalid checksum in block {block}");
        }

        if (EndianUtilities.ToUInt32LittleEndian(data[4..]) is 0 or > 1024
            || (EndianUtilities.ToUInt32LittleEndian(data[20..]) != 0)
            || (EndianUtilities.ToUInt32LittleEndian(data[24..]) != 0)
            || (EndianUtilities.ToUInt32LittleEndian(data[28..]) != 0))
        {
            throw Invalid(inodeNumber, $"invalid reference count or reserved fields in block {block}");
        }

        // h_hash and e_hash guide deduplication. Neither authenticates the stored bytes.
        return ValidateTable(data, inodeNumber, external: true, buffer);
    }

    // Shared and unshared blocks both use the physical address and a zero checksum field.
    private static bool ChecksumMatches(ReadOnlySpan<byte> data, uint seed, long block)
    {
        Span<byte> address = stackalloc byte[sizeof(ulong)];
        EndianUtilities.WriteBytesLittleEndian((ulong)block, address);
        var crc = Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, seed, address);
        crc = Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, crc, data[..16]);
        Span<byte> zero = stackalloc byte[sizeof(uint)];
        zero.Clear();
        crc = Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, crc, zero);
        crc = Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, crc, data[20..]);
        return EndianUtilities.ToUInt32LittleEndian(data[16..]) == crc;
    }

    /// <summary>The caller has already checked the complete inode and its declared extra size.</summary>
    internal static InodeAttributes? Validate(ReadOnlySpan<byte> body, uint inodeNumber, bool capture = false)
    {
        if ((body.Length < 8) || (EndianUtilities.ToUInt32LittleEndian(body) != Magic))
        {
            return null;
        }

        // All offsets are relative to the first entry, after the four-byte magic.
        var entries = body[sizeof(uint)..];
        return ValidateTable(entries, inodeNumber, external: false, capture ? entries.ToArray() : null);
    }

    // The span starts at the value origin. Only external storage includes a header
    // in this coordinate system. Ownership is independent of the layout.
    private static InodeAttributes? ValidateTable(ReadOnlySpan<byte> entries, uint inodeNumber,
        bool external, byte[]? storage)
    {
        var first = external ? HeaderSize : 0;
        var count = 0;
        var end = first;
        while (EndianUtilities.ToUInt32LittleEndian(entries[end..]) != 0)
        {
            var entry = entries[end..];
            var length = RecordLength(entry[0]);
            // Each padded entry must leave room for at least the terminating zero word.
            if (length > entry.Length - sizeof(uint))
            {
                throw Invalid(inodeNumber, "truncated entry or missing terminator");
            }

            if (entry.Slice(EntrySize, entry[0]).IndexOf((byte)0) >= 0)
            {
                throw Invalid(inodeNumber, "NUL in name");
            }

            end += length;
            count++;
        }

        var tableEnd = end + sizeof(uint);
        var descriptors = count > 1 ? new (byte[] Key, int Offset, int Size)[count] : null;
        var result = storage is null ? null : new (byte, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>)[count];
        var position = first;
        ReadOnlySpan<byte> previous = default;
        for (var i = 0; i < count; i++)
        {
            var entry = entries[position..];
            // EA_INODE volumes are not admitted.
            if (EndianUtilities.ToUInt32LittleEndian(entry[4..]) != 0)
            {
                throw Invalid(inodeNumber, "unexpected value inode");
            }

            var offset = EndianUtilities.ToUInt16LittleEndian(entry[2..]);
            var size = EndianUtilities.ToUInt32LittleEndian(entry[8..]);
            if (size != 0)
            {
                // Both the record end and a valid offset are aligned, so bounding the
                // exact length also bounds the padded value. Never round an untrusted uint.
                if ((offset < tableEnd) || ((offset % Alignment) != 0) || (size > entries.Length - offset))
                {
                    throw Invalid(inodeNumber, "invalid value range");
                }
            }

            if (result is not null && storage is not null)
            {
                if (external && (i != 0) && (CompareKeys(previous, entry) >= 0))
                {
                    throw Invalid(inodeNumber, "unordered or duplicate external name");
                }

                previous = entry;
                result[i] = (entry[1], storage.AsMemory(position + EntrySize, entry[0]),
                    size == 0 ? ReadOnlyMemory<byte>.Empty : storage.AsMemory(offset, (int)size));
            }

            if (descriptors is not null)
            {
                // Only unsorted inode bodies need a separate duplicate-key check.
                byte[] key = [];
                if (!external)
                {
                    key = new byte[1 + entry[0]];
                    key[0] = entry[1];
                    entry.Slice(EntrySize, entry[0]).CopyTo(key.AsSpan(1));
                }

                descriptors[i] = (key, offset, (int)size);
            }

            position += RecordLength(entry[0]);
        }

        if (descriptors != null)
        {
            if (!external)
            {
                CheckDistinctEntries(descriptors, inodeNumber);
            }

            CheckRanges(descriptors, inodeNumber);
        }

        return result is null ? null : new InodeAttributes(result);
    }

    // The name length takes precedence over the unsigned suffix bytes.
    private static int CompareKeys(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        var order = left[1].CompareTo(right[1]);
        if (order == 0)
        {
            order = left[0].CompareTo(right[0]);
        }

        return order != 0 ? order : left.Slice(EntrySize, left[0]).SequenceCompareTo(right.Slice(EntrySize, right[0]));
    }

    private static int RecordLength(byte nameLength) => MathUtilities.RoundUp(EntrySize + nameLength, Alignment);

    // Inode entries need not be sorted. Bound the work on large records without
    // changing on-disk order or retaining attribute buffers on cached inodes.
    private static void CheckDistinctEntries((byte[] Key, int Offset, int Size)[] entries, uint inodeNumber)
    {
        Array.Sort(entries, static (a, b) => a.Key.AsSpan().SequenceCompareTo(b.Key));
        for (var i = 1; i < entries.Length; i++)
        {
            if (entries[i - 1].Key.AsSpan().SequenceEqual(entries[i].Key))
            {
                throw Invalid(inodeNumber, "duplicate name");
            }
        }
    }

    private static void CheckRanges((byte[] Key, int Offset, int Size)[] entries, uint inodeNumber)
    {
        Array.Sort(entries, static (a, b) => a.Offset.CompareTo(b.Offset));
        var start = 0;
        var end = 0;
        foreach (var (_, offset, size) in entries)
        {
            if (size == 0)
            {
                continue;
            }

            // Distinct keys can share exactly the same stored value.
            if ((offset < end) && ((offset != start) || (offset + size != end)))
            {
                throw Invalid(inodeNumber, "overlapping values");
            }

            start = offset;
            end = offset + size;
        }
    }

    private static IOException Invalid(uint inodeNumber, string reason)
        => new($"Invalid ext inode attribute for inode {inodeNumber}: {reason}");
}