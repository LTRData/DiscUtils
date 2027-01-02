using System.Collections.Generic;

namespace DiscUtils;

/// <summary>
/// A file system that can say where each part of the content of a file is stored.
/// </summary>
public interface IFileExtentFileSystem : IFileSystem
{
    /// <summary>
    /// Lists where the content of a file is stored.
    /// </summary>
    /// <param name="path">The path of the file.</param>
    /// <returns>The ranges of the file, in the order of its content.</returns>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description>Ranges are in the order of <see cref="FileExtent.FileOffset" /> and do not overlap in the file.
    /// Two ranges may name the same bytes of the volume, since file systems can share them.</description></item>
    /// <item><description>Neighbouring ranges with the same flags that follow each other both in the file and in the
    /// volume are joined. Encoded ranges are only joined where the file system can tell that they are one encoded
    /// extent.</description></item>
    /// <item><description>Parts of the file that are not listed are holes, which read as zeros. A hole at the end is seen
    /// by comparing with the length of the file.</description></item>
    /// <item><description>Ranges end at the end of the file, not at the end of the last allocation unit. Space behind the
    /// end of the file is not listed.</description></item>
    /// <item><description>A file without stored content, such as an empty one, gives no ranges.</description></item>
    /// <item><description>A file can be read straight from the volume when its ranges cover all of it and every one has
    /// <see cref="FileExtent.CanReadDirectly" />.</description></item>
    /// </list>
    /// <para>
    /// The path is checked when the method is called. The ranges are worked out as the sequence is enumerated, so a caller
    /// can stop early. Damaged file system metadata can therefore throw an <see cref="System.IO.IOException" /> after some
    /// ranges have been returned. Implementations document what happens when the file system is changed during an
    /// enumeration.
    /// </para>
    /// <para>The ranges are meant for reading. Writing to them bypasses the file system.</para>
    /// </remarks>
    /// <exception cref="System.IO.FileNotFoundException">There is no file at <paramref name="path" />.</exception>
    /// <exception cref="System.IO.IOException">The path names a directory, or the file system is damaged.</exception>
    IEnumerable<FileExtent> GetFileExtents(string path);
}
