using System;

namespace DiscUtils;

/// <summary>
/// Says how the bytes of a <see cref="FileExtent" /> in the volume relate to the content of the file.
/// </summary>
[Flags]
public enum FileExtentFlags
{
    /// <summary>
    /// The bytes in the volume are the content.
    /// </summary>
    None = 0,

    /// <summary>
    /// The place of the range in the volume cannot be told. <see cref="FileExtent.VolumeOffset" /> and
    /// <see cref="FileExtent.StoredLength" /> are 0 and have no meaning. The range is listed so that it is not taken for
    /// a hole.
    /// </summary>
    Unknown = 1,

    /// <summary>
    /// The space is allocated but was never written. The content of the range is zeros, whatever the volume holds there.
    /// An example is the part of an NTFS stream behind its valid data length.
    /// </summary>
    Unwritten = 2,

    /// <summary>
    /// The content is made from the stored bytes and is not equal to them, for instance because they are compressed or
    /// encrypted. <see cref="FileExtent.VolumeOffset" /> and <see cref="FileExtent.StoredLength" /> describe the stored
    /// bytes, <see cref="FileExtent.DecodedOffset" /> says where the range starts in what they decode to.
    /// The flags do not say which encoding is used.
    /// </summary>
    Encoded = 4,

    /// <summary>
    /// The bytes are inside a metadata record instead of space of their own, as with resident NTFS attributes.
    /// On its own, this flag does not prevent reading the range directly. A file system that changes some of the stored
    /// bytes of a record, as NTFS does with its update sequence array, also sets <see cref="Encoded" /> on a range that
    /// covers a changed byte.
    /// </summary>
    Inline = 8,

    /// <summary>
    /// Other files, or other parts of the same file, use the same bytes of the volume. The flag is set only where the
    /// file system format records this, so a range without it can still be shared.
    /// </summary>
    Shared = 16,

    /// <summary>
    /// A further stored piece of the encoded extent that the range before it belongs to, used when the stored bytes of
    /// one encoded extent lie in several places. <see cref="FileExtent.Length" /> is 0,
    /// <see cref="FileExtent.FileOffset" /> is where the range with a length before it ends, and
    /// <see cref="FileExtent.DecodedOffset" /> repeats that of that range. The pieces follow each other in the order their
    /// bytes are decoded. <see cref="Encoded" /> is also set.
    /// </summary>
    Continuation = 32
}
