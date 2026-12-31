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

using DiscUtils.Streams;
using DiscUtils.Vfs;
using System;
using System.IO;
using System.Text;

namespace DiscUtils.Ext;

internal class Symlink : File, IVfsSymlink<DirEntry, File>
{
    private const string EncryptedTarget = "Encrypted ext symbolic link targets are unsupported";

    public Symlink(Context context, uint inodeNum, Inode inode)
        : base(context, inodeNum, inode) { }

    public string TargetPath => ReadLink().Replace('/', Path.DirectorySeparatorChar);

    // Resident bytes are inode metadata. Checking them must never fetch a slow target.
    internal void ValidateResidentTarget()
    {
        // The stored size of an encrypted link does not describe the projected target.
        RequireUnencrypted(EncryptedTarget);
        if (Inode.ResidentData is { } data)
        {
            ValidateTarget(data);
        }
    }

    private static void ValidateTarget(byte[] data)
    {
        if (Array.IndexOf(data, (byte)0) >= 0)
        {
            throw new IOException("Invalid null byte in ext symbolic link");
        }
    }

    // Inode bounds all link representations to 1..block size - 1.
    // Only the resident representation shares storage with a cached inode.
    internal byte[] ReadRawLink()
    {
        RequireUnencrypted(EncryptedTarget);
        var data = Inode.ResidentData ?? FileContent.ReadExactly(0, (int)FileLength);
        ValidateTarget(data);
        return Inode.ResidentData == null ? data : (byte[])data.Clone();
    }

    internal string ReadLink()
    {
        try
        {
            var target = Context.Options.FileNameEncoding.GetString(ReadRawLink());
            if (target.Length == 0)
            {
                throw new IOException("Empty ext symbolic link target");
            }

            return target;
        }
        catch (DecoderFallbackException ex)
        {
            throw new IOException("Invalid ext symbolic link encoding", ex);
        }
    }
}