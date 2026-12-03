namespace DiscUtils.ReFs;

/// <summary>Options for opening a ReFS volume.</summary>
public sealed class ReFsFileSystemOptions
{
    /// <summary>Verify metadata page checksums on every read (default: true).</summary>
    public bool VerifyChecksums { get; set; } = true;

    /// <summary>Verify the per-block checksums of integrity-stream files and compressed chunks while reading data (default: true).</summary>
    public bool VerifyDataChecksums { get; set; } = true;

    /// <summary>
    /// Experimental, off by default. Applies supported committed operations after the checkpoint in memory.
    /// Some data-allocation changes can be reconstructed. Files with incomplete replay can be listed but their data
    /// opens are refused. Unsupported operations can prevent replay. The backing stream is read-only during replay.
    /// </summary>
    public bool ReplayLog { get; set; }

    /// <summary>
    /// With <see cref="ReplayLog"/>: apply only the first this many committed transactions in log order; null applies all of them.
    /// </summary>
    public int? ReplayTransactions { get; set; }

    /// <summary>
    /// Read a file optimized by the Windows Data Deduplication role (reparse tag 0x80000013) as Windows does, from the volume's chunk store under
    /// <c>System Volume Information\Dedup</c> (default: true). When false, reads expose the physical stub, including locally stored or recalled ranges.
    /// Sparse holes in the stub read as zeros. Chunks are checked against their hashes when <see cref="VerifyDataChecksums"/> is set.
    /// </summary>
    public bool ReadDeduplicatedFiles { get; set; } = true;
}
