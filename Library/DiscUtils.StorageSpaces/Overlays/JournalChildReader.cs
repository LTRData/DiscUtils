#if !NET8_0_OR_GREATER
using DiscUtils.StorageSpaces.Compat;
#endif

namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>Reads byte ranges of a child space copy; a short read or an unreadable range is a failure, as a failed child I/O is in Windows.</summary>
internal static class JournalChildReader
{
    /// <summary>Reads <paramref name="buffer" />.Length bytes at <paramref name="offset" />; false when they are not all there.</summary>
    public static bool TryRead(Stream copy, ulong offset, Span<byte> buffer)
    {
        if (offset > long.MaxValue || (ulong)buffer.Length > (ulong)copy.Length || offset > (ulong)copy.Length - (ulong)buffer.Length)
        {
            return false;
        }

        try
        {
            if (copy is SpaceStream space)
            {
                return space.ReadAt(offset, buffer) == buffer.Length;
            }

            copy.Position = (long)offset;
            return copy.ReadAtLeast(buffer, buffer.Length, false) == buffer.Length;
        }
        catch (IOException)
        {
            // SpaceStream throws when no copy of a column is readable; Windows fails that I/O.
            return false;
        }
    }
}