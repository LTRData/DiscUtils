using DiscUtils.Streams;
using System;
using System.IO;

namespace DiscUtils.Ext;

/// <summary>Validates the optional extended attribute table within a single inode record.</summary>
internal static class InodeAttributes
{
    private const int EntrySize = 16;
    private const int Alignment = 4;
    private const uint Magic = 0xea020000;

    /// <summary>The caller has already checked the complete inode and its declared extra size.</summary>
    internal static void Validate(ReadOnlySpan<byte> body, uint inodeNumber)
    {
        if ((body.Length < 8) || (EndianUtilities.ToUInt32LittleEndian(body) != Magic))
        {
            return;
        }

        // All offsets are relative to the first entry, after the four-byte magic.
        var entries = body[sizeof(uint)..];
        var count = 0;
        var end = 0;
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
        var position = 0;
        for (var i = 0; i < count; i++)
        {
            var entry = entries[position..];
            // EA_INODE volumes are not admitted. Local e_hash is not verified by Linux
            // during inode loading and may be nonzero on images from other writers.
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

            if (descriptors != null)
            {
                // Prefix the literal suffix with its namespace byte, including for ACLs.
                var key = new byte[1 + entry[0]];
                key[0] = entry[1];
                entry.Slice(EntrySize, entry[0]).CopyTo(key.AsSpan(1));
                descriptors[i] = (key, offset, (int)size);
            }

            position += RecordLength(entry[0]);
        }

        if (descriptors != null)
        {
            CheckDistinctEntries(descriptors, inodeNumber);
        }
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