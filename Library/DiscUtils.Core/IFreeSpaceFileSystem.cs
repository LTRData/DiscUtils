using System.Collections.Generic;
using DiscUtils.Streams;

namespace DiscUtils;

/// <summary>
/// A file system that records which parts of its volume are free.
/// </summary>
public interface IFreeSpaceFileSystem : IFileSystem
{
    /// <summary>
    /// Lists the ranges of the volume that the file system marks free.
    /// </summary>
    /// <returns>The free ranges, as positions in the stream that the file system is opened on, in ascending order,
    /// without overlap and with neighbours joined.</returns>
    /// <remarks>
    /// Only space that the file system itself records as free is listed. Bad and reserved units, metadata areas, unused
    /// bytes behind the end of a file in its last allocation unit, and space outside the allocation units are not. A free
    /// range can still hold data of deleted files.
    /// <para>
    /// The sequence is worked out as it is enumerated. Implementations document what happens when the file system is
    /// changed during an enumeration.
    /// </para>
    /// </remarks>
    IEnumerable<StreamExtent> GetFreeExtents();
}
