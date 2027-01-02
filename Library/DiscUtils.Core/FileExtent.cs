namespace DiscUtils;

/// <summary>
/// A range of the content of a file and the place in the volume it is stored.
/// </summary>
/// <param name="FileOffset">Where the range starts in the content of the file.</param>
/// <param name="Length">How many bytes of the content it covers. 0 for a range flagged
/// <see cref="FileExtentFlags.Continuation" />.</param>
/// <param name="VolumeOffset">Where the stored bytes start, as a position in the stream that the file system is opened on.</param>
/// <param name="StoredLength">How many bytes are stored there. Equal to <paramref name="Length" /> unless the range is
/// <see cref="FileExtentFlags.Encoded" /> or <see cref="FileExtentFlags.Unknown" />.</param>
/// <param name="DecodedOffset">For an encoded range, where its content starts in the bytes that the whole encoded extent
/// decodes to. 0 otherwise.</param>
/// <param name="Flags">How the stored bytes relate to the content.</param>
/// <remarks>All offsets and lengths are in bytes.</remarks>
public readonly record struct FileExtent(long FileOffset, long Length, long VolumeOffset, long StoredLength, long DecodedOffset, FileExtentFlags Flags)
{
    // Declared without init accessors, which would tie the public contract to a target specific IsExternalInit type.

    /// <summary>Where the range starts in the content of the file.</summary>
    public long FileOffset { get; } = FileOffset;

    /// <summary>How many bytes of the content the range covers.</summary>
    public long Length { get; } = Length;

    /// <summary>Where the stored bytes start in the stream that the file system is opened on.</summary>
    public long VolumeOffset { get; } = VolumeOffset;

    /// <summary>How many bytes are stored there.</summary>
    public long StoredLength { get; } = StoredLength;

    /// <summary>For an encoded range, where its content starts in the decoded bytes.</summary>
    public long DecodedOffset { get; } = DecodedOffset;

    /// <summary>How the stored bytes relate to the content.</summary>
    public FileExtentFlags Flags { get; } = Flags;

    /// <summary>
    /// Whether the content of the range is the bytes at <see cref="VolumeOffset" />, so that it can be read straight
    /// from the volume. This is so unless the range is <see cref="FileExtentFlags.Unwritten" />,
    /// <see cref="FileExtentFlags.Encoded" /> or <see cref="FileExtentFlags.Unknown" />. It says nothing about whether
    /// the bytes can safely be written.
    /// </summary>
    public bool CanReadDirectly => !(Flags.HasFlag(FileExtentFlags.Unwritten) || Flags.HasFlag(FileExtentFlags.Encoded) || Flags.HasFlag(FileExtentFlags.Unknown));
}