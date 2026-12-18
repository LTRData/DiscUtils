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
    public Symlink(Context context, uint inodeNum, Inode inode)
        : base(context, inodeNum, inode) { }

    public string TargetPath
    {
        get
        {
            var data = Inode.FastSymlink ?? FileContent.ReadExactly(0, (int)FileLength);
            if (Array.IndexOf(data, (byte)0) >= 0)
            {
                throw new IOException("Invalid null byte in ext symbolic link");
            }

            try
            {
                var target = Context.Options.FileNameEncoding.GetString(data);
                if (target.Length == 0)
                {
                    throw new IOException("Empty ext symbolic link target");
                }

                return target.Replace('/', Path.DirectorySeparatorChar);
            }
            catch (DecoderFallbackException ex)
            {
                throw new IOException("Invalid ext symbolic link encoding", ex);
            }
        }
    }
}