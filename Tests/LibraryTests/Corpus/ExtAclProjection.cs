using System;
using System.Buffers.Binary;

namespace LibraryTests.Corpus;

/// <summary>Expand stored ext ACL bytes for the Linux fixture observer.</summary>
internal static class ExtAclProjection
{
    // Fixture identity mapping only. Linux expands compact ext ACLs to fixed-width UAPI entries.
    internal static (byte[]? Value, string? Error) Project(ReadOnlySpan<byte> stored, bool includeEmptyHeader)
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
        if (body.IsEmpty && !includeEmptyHeader)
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
