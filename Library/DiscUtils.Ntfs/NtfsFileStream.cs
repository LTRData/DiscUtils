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
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Streams;
using LTRData.Extensions.Compatibility;

namespace DiscUtils.Ntfs;

internal sealed class NtfsFileStream : SparseStream, IFlushGuard
{
    public SparseStream BaseStream { get; private set; }

    private readonly DirectoryEntry _entry;

    private readonly File _file;

    private bool _isDirty;
    private IDisposable _lease;
    private NtfsAttribute _attribute;

    public static SparseStream Open(File file, DirectoryEntry entry, NtfsAttribute attribute,
                                    FileAccess access, bool truncate, bool append = false)
    {
        if (file.Context.ReadOnly)
        {
            return File.FileStream.OpenPublic(file, attribute, access, append);
        }

        var lease = file.State.Acquire(file.MftReference, attribute);
        File.FileStream baseStream = null;
        try
        {
            baseStream = new File.FileStream(file, attribute, access);
            var stream = new NtfsFileStream(entry, file, baseStream) { _lease = lease, _attribute = attribute };
            if (truncate && baseStream.Length != 0)
            {
                baseStream.TruncateOnOpen();
                stream._isDirty = true;
                if (access == FileAccess.Read && baseStream.HasAttributeCursor)
                {
                    // Publish the built-in initialization before returning the read handle.
                    stream.UpdateMetadata();
                }
            }

            if (append)
            {
                stream.Position = stream.Length;
            }

            return stream;
        }
        catch (Exception failure)
        {
            // The caller never received this handle. Release the selected stream
            // without publishing an access or modification for a failed open.
            try
            {
                baseStream?.Dispose();
            }
            catch (Exception cleanup)
            {
                throw new AggregateException(failure, cleanup);
            }
            finally
            {
                lease.Dispose();
            }

            throw;
        }
    }

    internal NtfsFileStream(DirectoryEntry entry, File file, SparseStream baseStream)
    {
        _entry = entry;
        _file = file;
        BaseStream = baseStream;
    }

    public static SparseStream Open(File file, DirectoryEntry entry, AttributeType attrType, ushort attrId,
                          FileAccess access)
    {
        var attribute = file.GetAttribute(attrId, attrType);
        return attribute is null ? null : Open(file, entry, attribute, access, truncate: false);
    }

    public override long? GetPositionInBaseStream(Stream baseStream, long virtualPosition)
    {
        AssertOpen();
        if (ReferenceEquals(baseStream, this))
        {
            return virtualPosition;
        }

        return BaseStream.GetPositionInBaseStream(baseStream, virtualPosition);
    }

    private bool IsUsable => !_file.State.IsUnavailable && _attribute?.IsDeleted != true;

    public override bool CanRead => IsUsable && BaseStream is { CanRead: true };

    public override bool CanSeek => IsUsable && BaseStream is { CanSeek: true };

    public override bool CanWrite => IsUsable && BaseStream is { CanWrite: true };

    public override IEnumerable<StreamExtent> Extents
    {
        get
        {
            AssertOpen();
            return _file.State.GuardEnumeration(BaseStream.Extents, AssertOpen);
        }
    }

    public override long Length
    {
        get
        {
            AssertOpen();
            return BaseStream.Length;
        }
    }

    public override long Position
    {
        get
        {
            AssertOpen();
            return BaseStream.Position;
        }

        set
        {
            AssertOpen();
            using (BeginCursorOperation())
            {
                BaseStream.Position = value;
            }
        }
    }

    private NtfsTransaction.Scope BeginCursorOperation() =>
        BaseStream is File.FileStream { HasAttributeCursor: true } ? default : NtfsTransaction.Begin(_file.Context);

    protected override void Dispose(bool disposing)
    {
        if (!disposing || BaseStream is not { } stream)
        {
            return;
        }

        // Retire the public handle before invoking any callback or metadata I/O.
        BaseStream = null;
        try
        {
            if (!IsUsable)
            {
                var release = new NtfsResourceRelease(_file.State);
                release.Close(stream);
                release.ThrowIfFailed();
            }
            else
            {
                using (NtfsTransaction.Begin(_file.Context))
                {
                    stream.Dispose();
                    if (IsUsable)
                    {
                        UpdateMetadata();
                    }
                }
            }
        }
        finally
        {
            _lease?.Dispose();
            _lease = null;
            base.Dispose(disposing);
        }
    }

    public override void Flush()
    {
        AssertOpen();
        using (NtfsTransaction.Begin(_file.Context))
        {
            BaseStream.Flush();

            UpdateMetadata();
        }
    }

    void IFlushGuard.ValidateFlush() => AssertOpen();

    public override int Read(byte[] buffer, int offset, int count)
    {
        AssertOpen();
        StreamUtilities.AssertBufferParameters(buffer, offset, count);

        AssertReadable();
        using (NtfsTransaction.Begin(_file.Context))
        {
            return BaseStream.Read(buffer, offset, count);
        }
    }

    public override int Read(Span<byte> buffer)
    {
        AssertOpen();

        AssertReadable();
        using (NtfsTransaction.Begin(_file.Context))
        {
            return BaseStream.Read(buffer);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        if (!IsUsable)
            AssertOpen();
        return base.ReadAsync(buffer, offset, count, cancellationToken);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        AssertOpen();

        AssertReadable();
        cancellationToken.ThrowIfCancellationRequested();
        using (NtfsTransaction.Begin(_file.Context))
        {
            return await BaseStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        AssertOpen();
        using (BeginCursorOperation())
        {
            return BaseStream.Seek(offset, origin);
        }
    }

    public override void SetLength(long value)
    {
        AssertOpen();
        AssertWritable();
        if (value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(value));
        }

        using (NtfsTransaction.Begin(_file.Context))
        {
            if (value != Length)
            {
                _isDirty = true;
                BaseStream.SetLength(value);
            }
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        AssertOpen();
        StreamUtilities.AssertBufferParameters(buffer, offset, count);

        AssertWritable();
        if (count == 0)
        {
            return;
        }

        using (NtfsTransaction.Begin(_file.Context))
        {
            _isDirty = true;
            BaseStream.Write(buffer, offset, count);
        }
    }

    public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        AssertOpen();
        StreamUtilities.AssertBufferParameters(buffer, offset, count);

        await WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        AssertOpen();

        AssertWritable();
        if (buffer.IsEmpty)
        {
            return;
        }

        using (NtfsTransaction.Begin(_file.Context))
        {
            _isDirty = true;
            BaseStream.Write(buffer);
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        AssertOpen();

        AssertWritable();
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty)
        {
            return;
        }

        using (NtfsTransaction.Begin(_file.Context))
        {
            _isDirty = true;
            await BaseStream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
    }

#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP
    public override void CopyTo(Stream destination, int bufferSize)
    {
        if (!IsUsable)
            AssertOpen();
        base.CopyTo(destination, bufferSize);
    }
#endif

    public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
    {
        if (!IsUsable)
            AssertOpen();
        return base.CopyToAsync(destination, bufferSize, cancellationToken);
    }

    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        AssertOpen();
        return cancellationToken.IsCancellationRequested
            ? Task.FromCanceled(cancellationToken)
            : FlushCoreAsync(cancellationToken);
    }

    private async Task FlushCoreAsync(CancellationToken cancellationToken)
    {
        using (NtfsTransaction.Begin(_file.Context))
        {
            await BaseStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            UpdateMetadata();
        }
    }

    public override void Clear(int count)
    {
        AssertOpen();
        AssertWritable();
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }
        if (count == 0)
        {
            return;
        }

        using (NtfsTransaction.Begin(_file.Context))
        {
            _isDirty = true;
            BaseStream.Clear(count);
        }
    }

    public override async ValueTask ClearAsync(int count, CancellationToken cancellationToken)
    {
        AssertOpen();
        AssertWritable();
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (count == 0)
        {
            return;
        }

        using (NtfsTransaction.Begin(_file.Context))
        {
            _isDirty = true;
            await BaseStream.ClearAsync(count, cancellationToken).ConfigureAwait(false);
        }
    }

    private void AssertReadable()
    {
        if (!CanRead)
        {
            throw new IOException("Attempt to read from write-only stream");
        }
    }

    private void AssertWritable()
    {
        if (!CanWrite)
        {
            throw new IOException("Attempt to write to read-only stream");
        }
    }

    private void UpdateMetadata()
    {
        _file.State.ThrowIfFaulted();
        if (!_file.Context.ReadOnly)
        {
            // Update the standard information attribute - so it reflects the actual file state
            if (_isDirty)
            {
                _file.Modified();
            }
            else
            {
                _file.Accessed();
            }

            // Update the directory entry used to open the file, so it's accurate
            _entry.UpdateFrom(_file);

            // Write attribute changes back to the Master File Table
            _file.UpdateRecordInMft();
            _isDirty = false;
        }
    }

    private void AssertOpen()
    {
        ObjectDisposedException.ThrowIf(BaseStream is null, this);
        _file.State.ThrowIfFaulted();
        if (_attribute?.IsDeleted == true)
        {
            throw new IOException("The open NTFS attribute has been removed.");
        }
    }
}