//
// Copyright (c) 2008-2011, Kenneth Bell
//
// Permission is hereby granted, free of charge, to any person obtaining a
// copy of this software and associated documentation files (the "Software"),
// to deal in the Software without restriction, including without limitation
// the rights to use, copy, modify, merge, publish, distribute, sublicense,
// and/or sell copies of the Software, and to permit persons to whom the
// Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.
//

using DiscUtils.Compression;

namespace DiscUtils.Ntfs;

/// <summary>
/// Class whose instances hold options controlling how <see cref="NtfsFileSystem"/> works.
/// </summary>
public sealed class NtfsOptions : DiscFileSystemOptions
{
    internal NtfsOptions()
    {
        HideMetafiles = true;
        HideHiddenFiles = true;
        HideSystemFiles = true;
        HideDosFileNames = true;
        Compressor = LZNT1.WindowsCompatible;
        ReadCacheEnabled = true;
        FileLengthFromDirectoryEntries = false;
        ReadDeduplicatedFiles = true;
    }

    /// <summary>
    /// Gets or sets a value indicating whether a file optimized by the Windows Server Data Deduplication role (reparse tag 0x80000013) is read
    /// as Windows reads it, from the volume's chunk store under <c>System Volume Information\Dedup</c> (default: <c>true</c>). When <c>false</c>,
    /// or when the file is opened for writing, such a file reads as its sparse stub, holding only the ranges written since the optimization.
    /// See <c>LTRData.DiscUtils.DeduplicationRole</c>.
    /// </summary>
    public bool ReadDeduplicatedFiles { get; set; }

    /// <summary>
    /// Gets or sets the compression algorithm used for compressing and decompressing files (default: <see cref="LZNT1.WindowsCompatible"/>,
    /// owned by this mount). NTFS writes built-in LZNT1 in 4096-byte chunks. External compressors receive
    /// the volume cluster size before encoding.
    /// </summary>
    public IBlockCompressor Compressor { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether file length information comes from directory entries or file data.
    /// </summary>
    /// <remarks>
    /// <para>The default (<c>true</c>) is that file length information is supplied by the directory entry
    /// for a file.  In some circumstances that information may be inaccurate - specifically for files with multiple
    /// hard links, the directory entries are only updated for the hard link used to open the file.</para>
    /// <para>Setting this value to <c>false</c>, will always retrieve the latest information from the underlying
    /// NTFS attribute information, which reflects the true size of the file.</para>
    /// </remarks>
    public bool FileLengthFromDirectoryEntries { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether to hide DOS (8.3-style) file names when enumerating directories.
    /// </summary>
    public bool HideDosFileNames { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether to include hidden files when enumerating directories.
    /// </summary>
    public bool HideHiddenFiles { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether to include file system meta-files when enumerating directories.
    /// </summary>
    /// <remarks>Meta-files are those with an MFT (Master File Table) index less than 24.</remarks>
    public bool HideMetafiles { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether to include system files when enumerating directories.
    /// </summary>
    public bool HideSystemFiles { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether NTFS-level read caching is used.
    /// </summary>
    public bool ReadCacheEnabled { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether short (8.3) file names are created automatically.
    /// </summary>
    public ShortFileNameOption ShortNameCreation { get; set; }

    /// <summary>
    /// Enables sequence number checks when a file reference is resolved through master file table.
    /// </summary>
    public bool UseSafeSequenceNumberChecks { get; set; } = true;

    /// <summary>
    /// Returns a string representation of the file system options.
    /// </summary>
    /// <returns>A string of the form Show: XX XX XX.</returns>
    public override string ToString()
        => $"Show: Normal {(HideMetafiles ? string.Empty : "Meta ")}{(HideHiddenFiles ? string.Empty : "Hidden ")}{(HideSystemFiles ? string.Empty : "System ")}{(HideDosFileNames ? string.Empty : "ShortNames ")}";
}