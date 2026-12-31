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
using System.IO;
using DiscUtils.Vfs;

namespace DiscUtils.Ext;

internal class DirEntry : VfsDirEntry
{
    private readonly Func<uint, UnixFileType> _readInodeType;
    private UnixFileType? _fileType;

    public DirEntry(DirectoryRecord record, Func<uint, UnixFileType> readInodeType)
    {
        Record = record;
        _readInodeType = readInodeType;
    }

    // Resolve only the requested entry. A failed read must remain retryable.
    private UnixFileType FileType => _fileType ??= _readInodeType(Record.Inode);

    public override DateTime CreationTimeUtc => throw new NotSupportedException();

    public override FileAttributes FileAttributes => throw new NotSupportedException();

    public override string FileName => Record.Name;

    public override bool HasVfsFileAttributes => false;

    public override bool HasVfsTimeInfo => false;

    public override bool IsDirectory => FileType == UnixFileType.Directory;

    public override bool IsSymlink => FileType == UnixFileType.Link;

    public override DateTime LastAccessTimeUtc => throw new NotSupportedException();

    public override DateTime LastWriteTimeUtc => throw new NotSupportedException();

    public DirectoryRecord Record { get; }

    public override long UniqueCacheId => Record.Inode;

    public override string ToString()
    {
        return Record.Name ?? "(no name)";
    }
}