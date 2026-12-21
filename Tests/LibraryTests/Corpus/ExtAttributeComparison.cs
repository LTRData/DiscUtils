using DiscUtils.Ext;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using static LibraryTests.Corpus.CorpusNames;
using Row = System.Collections.Generic.Dictionary<string, object?>;

namespace LibraryTests.Corpus;

/// <summary>Compare the fixture's Linux observations with independent offline list and get calls.</summary>
internal sealed class ExtAttributeComparison(CorpusReport report, CorpusSession session, string path,
    string name, byte[][]? components, long owner)
{
    private const string GetPrefix = "getxattr:";
    private const string ValueField = "xattr-value";
    private const string ListError = "error.listxattr";
    private static readonly UTF8Encoding Strict = new(false, true);
    private static readonly (byte Index, string Prefix)[] Namespaces =
        [(1, "user."), (4, "trusted."), (6, "security."), (10, "gnu."),
         (2, "system.posix_acl_access"), (3, "system.posix_acl_default")];

    internal static bool IsOperation(string key)
        => key == "listxattr" || key.StartsWith(GetPrefix, StringComparison.Ordinal);

    // Check the view before reachability. A null value describes a failed get, never an empty value.
    internal static void Account(CorpusReport report, object? reference, Row? errors)
    {
        if (reference is not (null or Row))
        {
            throw new InvalidDataException("Invalid xattrs map");
        }

        var map = reference as Row;
        if (errors != null)
        {
            foreach (var error in errors)
            {
                if (!IsOperation(error.Key))
                {
                    continue;
                }

                var consistent = error.Key == "listxattr"
                    ? map == null
                    : map != null && map.TryGetValue(error.Key[GetPrefix.Length..], out var value) && value == null;
                if (!consistent || error.Value is not string { Length: > 0 })
                {
                    throw new InvalidDataException("Inconsistent xattr operation error");
                }
            }
        }

        if (map == null)
        {
            return;
        }

        foreach (var item in map)
        {
            if (item.Value == null && errors?.ContainsKey(GetPrefix + item.Key) == true)
            {
                continue;
            }

            if (item.Value is not Row row || !row.TryGetValue("bytes", out var size) || size is not long length || length < 0
                || !row.TryGetValue("sha256", out var hash) || hash is not string { Length: 64 } digest
                || !digest.All(Uri.IsHexDigit))
            {
                throw new InvalidDataException("Invalid xattr value observation");
            }

            report.Field(ValueField).Available++;
        }
    }

    private static bool IsAcl(byte index) => index is 2 or 3;

    private static (byte Index, byte[] Suffix)? Key(string text)
    {
        if (text.IndexOf('\ufffd') >= 0 || text.IndexOf('\0') >= 0)
        {
            return null;
        }

        foreach (var (index, prefix) in Namespaces)
        {
            if (text.StartsWith(prefix, StringComparison.Ordinal) && (!IsAcl(index) || text == prefix))
            {
                try
                {
                    var suffix = Strict.GetBytes(text[prefix.Length..]);
                    if (suffix.Length <= byte.MaxValue)
                    {
                        return (index, suffix);
                    }
                }
                catch (EncoderFallbackException)
                {
                    return null;
                }
            }
        }

        return null;
    }

    internal void Check(Row? map, Row? errors)
    {
        var refusal = map == null ? (string?)errors?["listxattr"] : null;
        if (session.Run(path, refusal == null ? "xattrs" : ListError,
            fs => List((ExtFileSystem)fs, refusal), out var listing))
        {
            if (map != null)
            {
                CompareNames(map, listing.Entries);
            }
            else if (refusal is "EUCLEAN" or "EBADMSG")
            {
                report.Compare(ListError, path, listing.Error != null, "expected invalid attribute storage");
                report.Note("xattr-list", path, listing.Error ?? "returned entries");
            }
            else
            {
                report.Note("unobserved", path, $"listxattr policy {refusal}");
            }
        }

        if (map == null)
        {
            return;
        }

        foreach (var item in map)
        {
            if (Key(item.Key) is not { } key)
            {
                report.Note("unobserved", path, $"unrepresentable getxattr {item.Key}");
                continue;
            }

            var error = item.Value == null ? (string?)errors?[GetPrefix + item.Key] : null;
            var field = error == null ? ValueField : "error." + GetPrefix + item.Key;
            var identity = $"{key.Index}/{Hex(key.Suffix)}";
            if (session.Run(path, field, fs => Get((ExtFileSystem)fs, key.Index, key.Suffix, error), out var result))
            {
                if (error is "EUCLEAN" or "EBADMSG")
                {
                    report.Compare(field, path, result.Error != null, $"{identity} expected invalid attribute value");
                    report.Note("xattr-get", path, $"{identity} {result.Error ?? "returned without error"}");
                }
                else
                {
                    CompareValue(field, identity, key.Index, result.Value, item.Value as Row, error);
                }
            }
            else
            {
                report.Note("xattr-get", path, $"{identity} unavailable");
            }
        }
    }

    private (byte[]? Value, string? Error) Get(ExtFileSystem fs, byte index, byte[] suffix, string? error)
    {
        try
        {
            return (components == null ? fs.GetExtendedAttributeNoFollow(name, index, suffix)
                : fs.GetRawExtendedAttributeNoFollow(components, index, suffix), null);
        }
        catch (IOException ex) when ((error is "EUCLEAN" or "EBADMSG")
            && ex.Message.StartsWith($"Invalid ext attribute value for inode {owner}, target ", StringComparison.Ordinal))
        {
            return (null, ex.Message);
        }
    }

    // Only the requested owner's attribute validation can satisfy a reference list refusal.
    // Generic I/O exceptions, missing components and timeouts remain session failures.
    private (IReadOnlyList<ExtExtendedAttributeInfo> Entries, string? Error) List(ExtFileSystem fs, string? refusal)
    {
        try
        {
            return (components == null ? fs.GetExtendedAttributeNamesNoFollow(name)
                : fs.GetRawExtendedAttributeNamesNoFollow(components), null);
        }
        catch (IOException ex) when ((refusal is "EUCLEAN" or "EBADMSG")
            && ex.Message.StartsWith($"Invalid ext inode attribute for inode {owner}: ", StringComparison.Ordinal))
        {
            return ([], ex.Message);
        }
    }

    private void CompareNames(Row map, IReadOnlyList<ExtExtendedAttributeInfo> entries)
    {
        // The views establish ordinary user names. Omitted privileged keys have no visibility oracle.
        var partial = map.Keys.Any(static key => Key(key) == null);
        var visible = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var bytes = entry.GetNameBytes();
            var index = entry.NameIndex;
            var prefix = Namespaces.FirstOrDefault(pair => pair.Index == index).Prefix;
            if (prefix == null || (IsAcl(index) && bytes.Length != 0))
            {
                report.Note("xattr-hidden", path, $"{index}/{Hex(bytes)}");
                continue;
            }

            string text;
            try
            {
                text = prefix + Strict.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                partial = true;
                continue;
            }

            if (text.IndexOf('\ufffd') >= 0 || ((index is 4 or 6) && !map.ContainsKey(text)))
            {
                partial = true;
            }
            else if (!visible.Add(text))
            {
                report.Note("xattr-shadow", path, $"{index}/{Hex(bytes)} multiplicity unavailable");
            }
        }

        if (partial)
        {
            report.Note("unobserved", path, "partial xattr namespace or lossy name");
            if (visible.Any(key => !map.ContainsKey(key)) || map.Keys.Any(key => Key(key) != null && !visible.Contains(key)))
            {
                report.Fail("xattrs", path, "different observable xattr names");
            }
        }
        else
        {
            report.Compare("xattrs", path, visible.SetEquals(map.Keys), "different xattr names");
        }
    }

    private void CompareValue(string field, string identity, byte index, byte[]? stored, Row? expected, string? error)
    {
        var acl = IsAcl(index);
        var value = stored;
        var outcome = stored == null ? "ENODATA" : null;
        if (acl && stored != null)
        {
            (value, outcome) = ProjectAcl(stored);
        }

        var source = acl ? "acl" : "direct";
        report.Note("xattr-get", path, $"{identity} {source} stored={stored?.Length.ToString() ?? "missing"} projected={outcome ?? "value"}");
        if (expected != null)
        {
            if (value == null)
            {
                report.Fail(field, path, $"{identity} missing or invalid value");
                return;
            }

            using var sha = SHA256.Create();
            var length = (long)expected["bytes"]!;
            var digest = (string)expected["sha256"]!;
            var equal = value.Length == length && Hex(sha.ComputeHash(value)).Equals(digest, StringComparison.OrdinalIgnoreCase);
            report.Compare(field, path, equal, $"{identity} {(value.Length != length ? "length" : "digest")} mismatch");
        }
        else if (error == "ENODATA" || (acl && error == "EINVAL"))
        {
            report.Compare(field, path, outcome == error, $"{identity} expected {error}, observed {outcome ?? "value"}");
        }
        else
        {
            report.Note("unobserved", path, $"{identity} VFS policy {error}");
        }
    }

    // Fixture identity mapping only. Linux expands compact ext ACLs to fixed-width UAPI entries.
    internal static (byte[]? Value, string? Error) ProjectAcl(ReadOnlySpan<byte> stored)
    {
        if (stored.IsEmpty)
        {
            return (null, "ENODATA");
        }

        if (stored.Length < 4 || BinaryPrimitives.ReadUInt32LittleEndian(stored) != 1)
        {
            return (null, "EINVAL");
        }

        var body = stored[4..];
        if (body.IsEmpty)
        {
            return (null, "ENODATA");
        }

        if (body.Length % 4 != 0 || (body.Length > 16 && body.Length % 8 != 0))
        {
            return (null, "EINVAL");
        }

        var count = body.Length <= 16 ? body.Length / 4 : 4 + ((body.Length - 16) / 8);
        var result = new byte[checked(4 + (8 * count))];
        BinaryPrimitives.WriteUInt32LittleEndian(result, 2);
        for (var i = 0; i < count; i++)
        {
            var tag = body.Length < 4 ? 0 : BinaryPrimitives.ReadUInt16LittleEndian(body);
            if (tag is not (1 or 2 or 4 or 8 or 16 or 32))
            {
                return (null, "EINVAL");
            }

            var named = tag is 2 or 8;
            var size = named ? 8 : 4;
            if (body.Length < size)
            {
                return (null, "EINVAL");
            }

            var target = result.AsSpan(4 + (8 * i), 8);
            target[4..].Fill(byte.MaxValue);
            body[..size].CopyTo(target);
            body = body[size..];
        }

        return body.IsEmpty ? (result, null) : (null, "EINVAL");
    }
}