using DiscUtils.Internal;
using System;
using System.Collections.Generic;
using System.IO;

#nullable enable

namespace DiscUtils.Ext;

internal sealed partial class VfsExtFileSystem
{
    private readonly object _attributeMount = new();

    internal IReadOnlyList<ExtExtendedAttributeInfo> ListAttributeNames(string? path, IReadOnlyList<byte[]>? components)
    {
        var file = AttributeOwner(path, components, out var body);
        var result = new List<ExtExtendedAttributeInfo>();
        Add(body, false);
        Add(file.ReadExternalAttributes(), true);
        return result.AsReadOnly();

        void Add(InodeAttributes? attributes, bool external)
        {
            if (attributes != null)
            {
                foreach (var entry in attributes.Entries)
                {
                    result.Add(new ExtExtendedAttributeInfo(_attributeMount, file.InodeNumber, external, entry));
                }
            }
        }
    }

    internal IReadOnlyList<ExtExtendedAttribute> ListAttributes(string? path, IReadOnlyList<byte[]>? components)
    {
        var names = ListAttributeNames(path, components);
        // Preflight distinct allocations before any payload I/O. The same bytes may
        // serve many entries, but each name has its own hash to check.
        Dictionary<uint, (int Size, byte[]? Data, uint Hash)>? values = null;
        long total = 0;
        foreach (var entry in names)
        {
            if (entry.ValueInodeNumber is uint target)
            {
                values ??= [];
                if (values.TryGetValue(target, out var previous))
                {
                    if (entry.ValueLength != previous.Size)
                    {
                        throw InvalidValue(entry, "inconsistent lengths");
                    }
                }
                else
                {
                    total += entry.ValueLength;
                    values.Add(target, (entry.ValueLength, null, 0));
                }
            }
        }

        if (total > InodeAttributes.MaximumValueSize)
        {
            throw new NotSupportedException("More than 16 MiB of ext attribute values. List names and call GetExtendedAttribute for each descriptor.");
        }

        var result = new List<ExtExtendedAttribute>(names.Count);
        foreach (var entry in names)
        {
            var value = entry.LocalValue;
            if (entry.ValueInodeNumber is uint target && values != null)
            {
                var cached = values[target];
                if (cached.Data == null)
                {
                    var bytes = ReadAttributeValue(entry, target, out var hash);
                    cached = (entry.ValueLength, bytes, hash);
                    values[target] = cached;
                }

                VerifyEntry(entry, cached.Hash);
                value = cached.Data;
            }

            result.Add(new ExtExtendedAttribute(entry.NameIndex, entry.Name, value, entry.IsExternal));
        }

        return result.AsReadOnly();
    }

    internal byte[] GetAttribute(ExtExtendedAttributeInfo attribute)
    {
        if (attribute == null)
        {
            throw new ArgumentNullException(nameof(attribute));
        }

        if (attribute.Mount != _attributeMount)
        {
            throw new ArgumentException("Expected an attribute from this filesystem", nameof(attribute));
        }

        if (attribute.ValueInodeNumber is not uint target)
        {
            return attribute.LocalValue.ToArray();
        }

        var bytes = ReadAttributeValue(attribute, target, out var hash);
        VerifyEntry(attribute, hash);
        return bytes;
    }

    private byte[] ReadAttributeValue(ExtExtendedAttributeInfo entry, uint target, out uint hash)
    {
        if (entry.Owner == target)
        {
            throw InvalidValue(entry, "self-reference");
        }

        // Value inodes use ordinary number reservations, never the system-file bypass.
        var inode = GetInode(target, InodeRole.AttributeValue, false, out _, entry.Owner);
        if (inode.FileSize != entry.ValueLength)
        {
            throw InvalidValue(entry, "size mismatch");
        }

        var buffer = inode.GetMappedBuffer(Context, ValidateBlock);
        var bytes = new byte[entry.ValueLength];
        var block = new byte[Context.SuperBlock.BlockSize];
        var position = 0;
        foreach (var run in buffer.ReadLogicalBlocks(0, block, includePartial: true))
        {
            if ((run.State != LogicalBlockState.Initialized) || (position >= bytes.Length))
            {
                throw InvalidValue(entry, "invalid mapping");
            }

            var count = Math.Min(block.Length, bytes.Length - position);
            block.AsSpan(0, count).CopyTo(bytes.AsSpan(position));
            position += count;
        }

        hash = Crc32LittleEndian.ComputeRaw(Crc32Algorithm.Castagnoli, Context.SuperBlock.ChecksumSeed, bytes);
        if ((position != bytes.Length) || (hash != inode.AttributeHash))
        {
            throw InvalidValue(entry, "incomplete value or invalid checksum");
        }

        return bytes;

        void ValidateBlock(long address)
        {
            if (IsReservedAttributeBlock(address))
            {
                throw InvalidValue(entry, "reserved block");
            }
        }
    }

    private static void VerifyEntry(ExtExtendedAttributeInfo entry, uint hash)
    {
        // ext4 hashes the literal suffix and one little-endian checksum word.
        // Old writers promoted signed char instead of unsigned char.
        if ((EntryHash(entry.Name.Span, hash, false) != entry.Hash)
            && (EntryHash(entry.Name.Span, hash, true) != entry.Hash))
        {
            throw InvalidValue(entry, "invalid entry hash");
        }
    }

    private static uint EntryHash(ReadOnlySpan<byte> name, uint hash, bool signed)
    {
        var result = 0U;
        foreach (var b in name)
        {
            result = ((result << 5) | (result >> 27)) ^ (signed ? unchecked((uint)(sbyte)b) : b);
        }

        return ((result << 16) | (result >> 16)) ^ hash;
    }

    private static IOException InvalidValue(ExtExtendedAttributeInfo entry, string reason)
        => InodeAttributes.InvalidValue(entry.Owner, entry.ValueInodeNumber.GetValueOrDefault(), reason);

    internal byte[]? GetAttribute(string? path, IReadOnlyList<byte[]>? components, byte index, byte[] name)
    {
        if (name == null)
        {
            throw new ArgumentNullException(nameof(name));
        }

        if (name.Length > byte.MaxValue || Array.IndexOf(name, (byte)0) >= 0)
        {
            throw new ArgumentException("Expected at most 255 non-NUL bytes", nameof(name));
        }

        var key = (byte[])name.Clone();
        var file = AttributeOwner(path, components, out var body);
        var entry = body?.Find(index, key);
        var external = !entry.HasValue;
        entry ??= file.ReadExternalAttributes()?.Find(index, key);
        return entry.HasValue
            ? GetAttribute(new ExtExtendedAttributeInfo(_attributeMount, file.InodeNumber, external, entry.Value))
            : null;
    }

    // Always resolve the path before reading the owner. Cached files retain no attribute bytes.
    private File AttributeOwner(string? path, IReadOnlyList<byte[]>? components, out InodeAttributes? body)
    {
        var entry = Lookup(path, LookupPolicy.NoFollow, path == null ? Snapshot(components) : null).TargetEntry;
        var number = entry.Record.Inode;
        var role = number == RootDirectory.InodeNumber ? InodeRole.Root : InodeRole.Namespace;
        return new File(Context, number, GetInode(number, role, true, out body));
    }
}