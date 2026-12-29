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
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Streams;
using LTRData.Extensions.Compatibility;

namespace DiscUtils.Fat;

internal sealed class FatFileStream : NonSparseStream
{
    private readonly FatOpenFile _file;
    private readonly FileAccess _access;
    private long _position;
    private bool _closed;

    internal FatFileStream(FatOpenFile file, FileAccess access)
    {
        _file = file;
        _access = access;
    }

    private bool IsOpen => !_closed && !_file.FileSystem.IsClosed;

    private bool IsUsable => IsOpen && !_file.FileSystem.HasMutationFailure;

    private ClusterStream GetStream()
    {
        ObjectDisposedException.ThrowIf(!IsOpen, this);
        _file.FileSystem.CheckMutationState();
        _file.CheckBinding();
        return _file.Content;
    }

    private ClusterStream GetStream(FileAccess access)
    {
        var stream = GetStream();
        if ((_access & access) != access || (access == FileAccess.Write && !_file.FileSystem.CanWrite))
        {
            throw new IOException("The file was not opened with the required access");
        }

        stream.Position = _position;
        return stream;
    }

    public override bool CanRead => IsUsable && (_access & FileAccess.Read) != 0;

    public override bool CanSeek => IsUsable;

    public override bool CanWrite => IsUsable && (_access & FileAccess.Write) != 0 && _file.FileSystem.CanWrite;

    public override long Length => GetStream().Length;

    public override long Position
    {
        get
        {
            _ = GetStream();
            return _position;
        }

        set
        {
            _ = GetStream();
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _position = value;
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(Position + offset),
            SeekOrigin.End => checked(Length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };

        return _position;
    }

    public override long? GetPositionInBaseStream(Stream baseStream, long virtualPosition)
    {
        var stream = GetStream();
        return ReferenceEquals(baseStream, this)
            ? virtualPosition
            : stream.GetPositionInBaseStream(baseStream, virtualPosition);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var stream = GetStream(FileAccess.Read);
        if (_position >= stream.Length || buffer.IsEmpty)
        {
            return 0;
        }

        var count = stream.Read(buffer);
        _position = stream.Position;
        return count;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var stream = GetStream(FileAccess.Read);
        cancellationToken.ThrowIfCancellationRequested();
        if (_position >= stream.Length || buffer.IsEmpty)
        {
            return 0;
        }

        var count = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        _position = stream.Position;
        return count;
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        var stream = GetStream(FileAccess.Write);
        if (buffer.IsEmpty)
        {
            return;
        }

        stream.Write(buffer);
        _position = stream.Position;
        _file.Publish(written: true);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var stream = GetStream(FileAccess.Write);
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty)
        {
            return;
        }

        await stream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        _position = stream.Position;
        _file.Publish(written: true);
    }

    public override void SetLength(long value)
    {
        var stream = GetStream(FileAccess.Write);
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, uint.MaxValue);
        if (value == stream.Length)
        {
            return;
        }

        try
        {
            var shrinking = value < stream.Length;
            stream.SetLength(value, () => _file.Publish(written: true));
            _position = stream.Position;
            if (!shrinking)
            {
                _file.Publish(written: true);
            }
        }
        catch (Exception failure)
        {
            // A failed backing write can leave the directory entry, cached chain,
            // and FAT copies out of agreement. In particular, close must not
            // republish an entry from this instance.
            _file.FileSystem.RecordMutationFailure(failure);
            throw;
        }
    }

    public override void Flush() => Flush(flushToDisk: false);

    public override void Flush(bool flushToDisk)
    {
        _ = GetStream();
        FlushWrappedStream(_file.FileSystem.ClusterReader.BaseStream, flushToDisk);
    }

    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        _ = GetStream();
        return _file.FileSystem.ClusterReader.BaseStream.FlushAsync(cancellationToken);
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing || _closed)
        {
            return;
        }

        _closed = true;
        try
        {
            if (!_file.FileSystem.IsClosed)
            {
                _file.Release();
            }
        }
        finally
        {
            base.Dispose(disposing);
        }
    }
}

/// <summary>Holds the shared content and current directory binding of an open file.</summary>
/// <remarks>Operations on a FAT filesystem instance must be serialized by the caller.</remarks>
internal sealed class FatOpenFile
{
    private int _handles;
    private uint _firstCluster;

    internal FatOpenFile(Directory directory, long slot, DirectoryEntry entry)
    {
        Directory = directory;
        Slot = slot;
        Entry = entry;
        _firstCluster = entry.FirstCluster;
        Content = new ClusterStream(FileSystem, FileAccess.ReadWrite, _firstCluster, entry.FileSize, detectLength: false);
        Content.FirstClusterChanged += cluster => _firstCluster = cluster;
    }

    internal Directory Directory { get; private set; }

    internal FatFileSystem FileSystem => Directory.FileSystem;

    internal long Slot { get; private set; }

    internal DirectoryEntry Entry { get; private set; }

    internal ClusterStream Content { get; }

    internal FatFileStream Acquire(FileAccess access)
    {
        var stream = new FatFileStream(this, access);
        _handles++;
        return stream;
    }

    internal void Rebind(Directory directory, long slot, DirectoryEntry entry)
    {
        Directory = directory;
        Slot = slot;
        Entry = entry;
    }

    internal void CheckBinding()
    {
        if (!Directory.IsCurrentEntry(Slot, Entry))
        {
            throw new IOException("The open file has lost its directory binding");
        }
    }

    internal void Publish(bool written)
    {
        CheckBinding();
        if (!FileSystem.CanWrite)
        {
            return;
        }

        var now = FileSystem.ConvertFromUtc(DateTime.UtcNow);
        Entry.LastAccessTime = now;
        if (written)
        {
            Entry.FirstCluster = _firstCluster;
            Entry.FileSize = checked((uint)Content.Length);
            Entry.LastWriteTime = now;
        }

        Directory.UpdateEntry(Slot, Entry);
    }

    internal void Release()
    {
        try
        {
            if (!FileSystem.HasMutationFailure && Directory.IsCurrentEntry(Slot, Entry))
            {
                Publish(written: false);
            }
        }
        finally
        {
            if (--_handles == 0)
            {
                FileSystem.ReleaseOpenFile(Entry);
                Content.Dispose();
            }
        }
    }
}
