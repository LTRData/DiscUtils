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

using System;
using System.Collections.Generic;
using System.IO;
using DiscUtils.Internal;
using DiscUtils.Streams;
using DiscUtils.Vfs;

namespace DiscUtils.Ext;

internal class File : IVfsFile
{
    private IBuffer _content;
    private VerityBuffer _verityContent;

    public File(Context context, uint inodeNum, Inode inode)
    {
        Context = context;
        InodeNumber = inodeNum;
        Inode = inode;
    }

    protected Context Context { get; }

    internal Inode Inode { get; }

    internal uint InodeNumber { get; }

#nullable enable annotations
    /// <summary>Returns null when the inode has no external attribute block.</summary>
    internal InodeAttributes? ReadExternalAttributes()
        => InodeAttributes.ReadExternal(Context, InodeNumber, Inode.AttributeBlock);
#nullable restore annotations

    public DateTime LastAccessTimeUtc
    {
        get => Inode.AccessTimeUtc;

        set => throw new NotImplementedException();
    }

    public DateTime LastWriteTimeUtc
    {
        get => Inode.ModificationTimeUtc;

        set => throw new NotImplementedException();
    }

    public DateTime CreationTimeUtc
    {
        get => Inode.BirthTimeUtc ?? Inode.ChangeTimeUtc;

        set => throw new NotImplementedException();
    }

    public FileAttributes FileAttributes
    {
        get => Utilities.FileAttributesFromUnixFileType(Inode.FileType);

        set => throw new NotImplementedException();
    }

    public long FileLength => Inode.FileSize;

    // Physical mapping can populate this cache without opening a stream.
    private IBuffer ContentBuffer => _content ??= Inode.GetContentBuffer(Context);

    // The volume feature may have been cleared while inode flags remain.
    // Physical mapping can cache a buffer, but never authorizes reading its contents.
    protected void RequireUnencrypted(string message)
    {
        if ((Inode.Flags & InodeFlags.Encrypted) != 0)
        {
            throw new NotSupportedException(message);
        }
    }

    public IBuffer FileContent
    {
        get
        {
            var verity = (Inode.Flags & InodeFlags.Verity) != 0 && Inode.FileType == UnixFileType.Regular;
            if (!Inode.IsSpecial)
            {
                RequireUnencrypted(verity
                    ? "Encrypted ext verity metadata is unsupported"
                    : "Encrypted ext file contents are unsupported");
            }

            if (_verityContent == null && verity)
            {
                if (ContentBuffer is not ExtentsFileBuffer extents)
                {
                    throw new IOException("Invalid ext verity file without extent storage");
                }

                _verityContent = new VerityBuffer(Context, extents, extents.ValidateVerityMetadata());
            }

            return _verityContent ?? ContentBuffer;
        }
    }

    public IEnumerable<StreamExtent> EnumerateAllocationExtents()
    {
        if (Inode.IsSpecial || Inode.ResidentData != null || ContentBuffer is not IFileBuffer fileBuffer)
        {
            return [];
        }

        return fileBuffer.EnumerateAllocationExtents();
    }

    public IEnumerable<Range<long, long>> EnumerateAllocationClusters()
    {
        if (Inode.IsSpecial || Inode.ResidentData != null || ContentBuffer is not IFileBuffer fileBuffer)
        {
            return [];
        }

        return fileBuffer.EnumerateAllocationClusters();
    }
}