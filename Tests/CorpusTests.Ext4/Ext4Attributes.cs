using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using DiscUtils.Ext;
using LibraryTests.Corpus;

namespace CorpusTests.Ext4;

/// <summary>Observe Linux-style list and individual get operations without following the final link.</summary>
internal static class Ext4Attributes
{
    internal sealed record Key(byte Index, byte[] Suffix, string Display, string? Raw);

    internal static void Observe(ExtFileSystem fs, byte[][] path, Observation into, JsonObject line)
    {
        line["xattrs"] = null;
        IReadOnlyList<Key> keys = [];
        if (!into.Step("listxattr", line, () =>
        {
            var names = fs.GetRawExtendedAttributeNamesNoFollow(path);
            if (names.Count != 0)
            {
                keys = Visible(names.Select(a => (a.NameIndex, a.GetNameBytes())), into.Diagnostics);
            }
        }))
        {
            return;
        }

        var attributes = new JsonObject();
        line["xattrs"] = attributes;
        foreach (var key in keys)
        {
            // Keep the listed identity even when this particular get fails or is skipped on retry.
            var value = new JsonObject();
            if (key.Raw is not null)
            {
                value["name_raw"] = key.Raw;
                value["bytes"] = null;
                value["sha256"] = null;
            }

            var success = into.Step(Observation.AttributePrefix + key.Display, line, () =>
            {
                // Use normal body-before-block precedence, including for a duplicate in both stores.
                var bytes = fs.GetRawExtendedAttributeNoFollow(path, key.Index, key.Suffix)
                    ?? throw new InvalidDataException("Listed extended attribute was absent on lookup.");
                if (key.Index is 2 or 3)
                {
                    var (acl, error) = ExtAclProjection.Project(bytes, includeEmptyHeader: true);
                    bytes = acl ?? throw new InvalidDataException($"Cannot project stored ext ACL ({error}).");
                }

                var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
                value["bytes"] = bytes.Length;
                value["sha256"] = digest;
            });
            attributes[key.Display] = success || key.Raw is not null ? value : null;
        }
    }

    private static readonly IComparer<byte[]> ByteOrder = Comparer<byte[]>.Create((a, b) => a.AsSpan().SequenceCompareTo(b));

    // Mirror vmjob.xattr_keys. Reserve genuine UTF-8 spellings before assigning any replacement text.
    internal static IReadOnlyList<Key> Visible(IEnumerable<(byte Index, byte[] Suffix)> names, OperationDiagnostics? diagnostics)
    {
        var unique = new SortedDictionary<byte[], Key>(ByteOrder);
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (index, suffix) in names)
        {
            var prefix = index switch
            {
                0 => "",
                1 => "user.",
                2 when suffix.Length == 0 => "system.posix_acl_access",
                3 when suffix.Length == 0 => "system.posix_acl_default",
                4 => "trusted.",
                6 => "security.",
                7 when !suffix.AsSpan().SequenceEqual("data"u8) => "system.",
                8 when suffix.Length == 0 => "system.richacl",
                10 => "gnu.",
                _ => null
            };
            if (prefix is null)
            {
                diagnostics?.Count(index is 5 or 7 or 11 ? "hiddenAttribute" : "unsupportedAttribute");
                continue;
            }

            byte[] full = [.. Encoding.UTF8.GetBytes(prefix), .. suffix];
            if (unique.TryGetValue(full, out var existing))
            {
                if (existing.Index != index)
                {
                    throw new InvalidDataException("Distinct ext attribute identities have the same full name.");
                }

                diagnostics?.Count("duplicateAttribute");
                continue;
            }

            var display = Encoding.UTF8.GetString(full);
            var raw = Utf8.IsValid(full) ? null : Convert.ToHexStringLower(full);
            if (raw is null)
            {
                taken.Add(display);
            }

            unique.Add(full, new(index, suffix, display, raw));
        }

        var result = new List<Key>(unique.Count);
        foreach (var key in unique.Values)
        {
            var display = key.Display;
            if (key.Raw is not null)
            {
                while (!taken.Add(display))
                {
                    display += $" [{key.Raw}]";
                }
            }

            result.Add(key with { Display = display });
        }

        // UTF-8 byte order agrees with Unicode scalar order, including supplementary characters.
        return result.OrderBy(key => Encoding.UTF8.GetBytes(key.Display), ByteOrder).ToArray();
    }
}
