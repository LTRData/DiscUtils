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

internal class Context : VfsContext
{
    public Func<uint, UnixFileType> ReadInodeType { get; set; }

    public ExtFileSystemOptions Options { get; set; }

    public override Stream RawStream { get; set; }

    // One directory view per mount. Successful probes replace the entire snapshot.
    internal Directory.ProbeSnapshot LastProbe { get; set; }

    internal ExtentsFileBuffer.LeafVisit LastExtentLeaf { get; set; }

    internal VerityBuffer.Visit LastVerityVisit { get; set; }

    public SuperBlock SuperBlock { get; set; }
}
