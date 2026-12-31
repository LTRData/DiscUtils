using System.IO;
using System.Text.Json.Nodes;
using DiscUtils.Streams;

namespace CorpusTests.Ext4;

/// <summary>Logical byte coverage of the opened file, independent of physical allocation and reference hashes.</summary>
internal static class Ext4Sparse
{
    // Bound the size of one observation. A dense legacy file may emit many more data runs.
    private const int MaxHoles = 65_536;

    internal static JsonArray Holes(Observation into, SparseStream stream, long size)
    {
        if (size < 0 || stream.Length != size)
        {
            throw new InvalidDataException("Stream length disagrees with inode size");
        }

        var position = stream.Position;
        var holes = new JsonArray();
        var end = 0L;
        var remaining = 1024;
        foreach (var extent in stream.Extents)
        {
            if (extent.Start < end || extent.Length <= 0 || extent.Length > size - extent.Start)
            {
                throw new InvalidDataException($"Invalid logical extent at {extent.Start} of length {extent.Length} after {end} in {size} bytes");
            }

            AddGap(extent.Start);
            end = extent.Start + extent.Length;
            if (--remaining == 0)
            {
                into.Progress();
                remaining = 1024;
            }
        }

        AddGap(size);
        if (stream.Position != position || stream.Length != size)
        {
            throw new InvalidDataException("Mapping changed stream position or length");
        }

        return holes;

        void AddGap(long start)
        {
            if (start > end)
            {
                if (holes.Count == MaxHoles)
                {
                    into.Diagnostics?.Count("holeLimit");
                    throw new InvalidDataException($"Observation exceeds {MaxHoles} logical holes");
                }

                holes.Add(new JsonArray(end, start - end));
            }
        }
    }
}
