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
    internal IReadOnlyList<ExtExtendedAttribute> ListAttributes(InodeAttributes? body)
    {
        var external = ReadExternalAttributes();
        var result = new List<ExtExtendedAttribute>();
        Add(body, false);
        Add(external, true);
        return result.AsReadOnly();

        void Add(InodeAttributes? attributes, bool isExternal)
        {
            if (attributes != null)
            {
                foreach (var entry in attributes.Entries)
                {
                    result.Add(new ExtExtendedAttribute(entry.Index, entry.Name, entry.Value, isExternal));
                }
            }
        }
    }

    // A present empty value also shadows the external block.
    internal byte[]? GetAttribute(InodeAttributes? body, byte index, byte[] name)
        => (body?.Find(index, name) ?? ReadExternalAttributes()?.Find(index, name))?.ToArray();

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

    public IBuffer FileContent
    {
        get
        {
            _content ??= Inode.GetContentBuffer(Context);

            return _content;
        }
    }

    public IEnumerable<StreamExtent> EnumerateAllocationExtents()
    {
        if (Inode.IsSpecial || FileContent is not IFileBuffer fileBuffer)
        {
            return [];
        }

        return fileBuffer.EnumerateAllocationExtents();
    }

    public IEnumerable<Range<long, long>> EnumerateAllocationClusters()
    {
        if (Inode.IsSpecial || FileContent is not IFileBuffer fileBuffer)
        {
            return [];
        }

        return fileBuffer.EnumerateAllocationClusters();
    }
}