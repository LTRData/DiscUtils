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
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using DiscUtils.Internal;
using DiscUtils.Streams;
using DiscUtils.Vfs;

namespace DiscUtils.Ext;

internal class Directory : File, IVfsDirectory<DirEntry, File>
{
    public Directory(Context context, uint inodeNum, Inode inode)
        : base(context, inodeNum, inode) { }

    private FastDictionary<DirEntry> dirEntries;

    public IReadOnlyDictionary<string, DirEntry> AllEntries => dirEntries ??= ReadEntries();

    private FastDictionary<DirEntry> ReadEntries()
    {
        var entries = new FastDictionary<DirEntry>(StringComparer.Ordinal, static entry => entry.FileName);
        var content = FileContent;
        var blockSize = (int)Context.SuperBlock.BlockSize;
        if (blockSize is < 1024 or > 65536 || Inode.FileSize < 0 || (Inode.FileSize % blockSize) != 0)
        {
            throw new IOException("Invalid ext directory block or file size");
        }

        var blockData = ArrayPool<byte>.Shared.Rent(blockSize);
        try
        {
            for (var pos = 0L; pos < Inode.FileSize; pos += blockSize)
            {
                content.ReadExactly(pos, blockData, 0, blockSize);
                var remaining = blockData.AsSpan(0, blockSize);
                while (!remaining.IsEmpty)
                {
                    var record = new DirectoryRecord(Context.Options.FileNameEncoding);
                    var length = record.ReadFrom(remaining);
                    if (record.Inode > Context.SuperBlock.InodesCount)
                    {
                        throw new IOException("Directory entry references an invalid inode");
                    }

                    if (record.Inode != 0 && record.Name is not "." and not "..")
                    {
                        try
                        {
                            entries.Add(new DirEntry(record, Context.ReadInodeType));
                        }
                        catch (ArgumentException ex) when (entries.TryGetValue(record.Name, out var previous))
                        {
                            var offset = pos + (blockSize - remaining.Length);
                            throw new IOException(
                                $"Duplicate ext directory name '{record.Name}' in inode {InodeNumber} at offset {offset} " +
                                $"(inodes {previous.Record.Inode} and {record.Inode})", ex);
                        }
                    }

                    remaining = remaining[length..];
                }
            }

            return entries;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(blockData);
        }
    }

    public DirEntry Self => null;

    public DirEntry GetEntryByName(string name)
        => AllEntries.TryGetValue(name, out var entry) ? entry : null;

    public DirEntry CreateNewFile(string name)
    {
        // Clear cache
        dirEntries = null;

        throw new NotImplementedException();
    }
}