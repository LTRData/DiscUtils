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

namespace LibraryTests;

public class SnapshotStreamTest
{
    [Fact]
    public async Task SnapshotReadHandlesShortReadsFromBaseStreamAcrossAllOverloadsAsync()
    {
        var baseData = new byte[64];
        for (var i = 0; i < baseData.Length; i++)
        {
            baseData[i] = (byte)(i + 1);
        }

        using var baseStream = new ShortReadBaseStream(baseData, maxReadBytes: 7, declaredLength: baseData.Length);
        using var snapshot = new SnapshotStream(baseStream, Ownership.None);
        snapshot.Snapshot();

        // byte[] overload with non-zero destination offset
        var arrayBuf = new byte[80];
        arrayBuf.AsSpan().Fill(0xEE);
        snapshot.Position = 0;
        Assert.Equal(64, snapshot.Read(arrayBuf, 8, 64));
        AssertAllBytesEqual(arrayBuf.AsSpan(0, 8), 0xEE);
        Assert.True(arrayBuf.AsSpan(8, 64).SequenceEqual(baseData));
        AssertAllBytesEqual(arrayBuf.AsSpan(72, 8), 0xEE);

        // Span<byte> overload
        var spanBuf = new byte[64];
        spanBuf.AsSpan().Fill(0xDD);
        snapshot.Position = 0;
        Assert.Equal(64, snapshot.Read(spanBuf.AsSpan()));
        Assert.True(spanBuf.AsSpan().SequenceEqual(baseData));

        // Memory<byte> async overload
        var asyncBuf = new byte[64];
        asyncBuf.AsSpan().Fill(0xCC);
        snapshot.Position = 0;
        Assert.Equal(64, await snapshot.ReadAsync(asyncBuf.AsMemory(), CancellationToken.None));
        Assert.True(asyncBuf.AsSpan().SequenceEqual(baseData));
    }

    [Fact]
    public async Task SnapshotReadPropagatesPrematureEofWithinDeclaredBaseLengthAcrossAllOverloadsAsync()
    {
        // Base stream declares Length = 64, but only actually yields 20 bytes before returning 0 (EOF).
        var truncatedData = new byte[20];
        truncatedData.AsSpan().Fill(0x42);

        using var baseStream = new ShortReadBaseStream(truncatedData, maxReadBytes: 7, declaredLength: 64);
        using var snapshot = new SnapshotStream(baseStream, Ownership.None);
        snapshot.Snapshot();

        // Extend snapshot further to verify premature base EOF is still never masked as extended zeroes.
        snapshot.SetLength(96);

        var arrayBuf = new byte[40];
        snapshot.Position = 0;
        Assert.Throws<EndOfStreamException>(() => snapshot.Read(arrayBuf, 0, arrayBuf.Length));

        var spanBuf = new byte[40];
        snapshot.Position = 0;
        Assert.Throws<EndOfStreamException>(() => snapshot.Read(spanBuf.AsSpan()));

        var asyncBuf = new byte[40];
        snapshot.Position = 0;
        await Assert.ThrowsAsync<EndOfStreamException>(async () =>
            _ = await snapshot.ReadAsync(asyncBuf.AsMemory(), CancellationToken.None));
    }

    [Fact]
    public async Task SnapshotReadZeroesExtendedUnwrittenRegionsAndPreservesOverlayAcrossAllOverloadsAsync()
    {
        var baseData = new byte[32];
        baseData.AsSpan().Fill(0xA5);

        using var baseStream = new MemoryStream(baseData, writable: false);
        using var snapshot = new SnapshotStream(baseStream, Ownership.None);
        snapshot.Snapshot();

        // Extend snapshot from 32 to 96 bytes and overlay [48..64) with 0x5A.
        snapshot.SetLength(96);
        var overlay = new byte[16];
        overlay.AsSpan().Fill(0x5A);
        snapshot.Position = 48;
        snapshot.Write(overlay, 0, overlay.Length);

        // 1. Read crossing base end [16..80): [16..32)=0xA5, [32..48)=0x00, [48..64)=0x5A, [64..80)=0x00.
        //    Use non-zero prefilled buffers and non-zero destination offset.
        var arrayBuf = new byte[80];
        arrayBuf.AsSpan().Fill(0xFF);
        snapshot.Position = 16;
        Assert.Equal(64, snapshot.Read(arrayBuf, 8, 64));
        AssertAllBytesEqual(arrayBuf.AsSpan(0, 8), 0xFF);
        AssertAllBytesEqual(arrayBuf.AsSpan(8, 16), 0xA5);
        AssertAllBytesEqual(arrayBuf.AsSpan(24, 16), 0x00);
        AssertAllBytesEqual(arrayBuf.AsSpan(40, 16), 0x5A);
        AssertAllBytesEqual(arrayBuf.AsSpan(56, 16), 0x00);
        AssertAllBytesEqual(arrayBuf.AsSpan(72, 8), 0xFF);

        // Span<byte> crossing read
        var spanBuf = new byte[64];
        spanBuf.AsSpan().Fill(0xEE);
        snapshot.Position = 16;
        Assert.Equal(64, snapshot.Read(spanBuf.AsSpan()));
        AssertAllBytesEqual(spanBuf.AsSpan(0, 16), 0xA5);
        AssertAllBytesEqual(spanBuf.AsSpan(16, 16), 0x00);
        AssertAllBytesEqual(spanBuf.AsSpan(32, 16), 0x5A);
        AssertAllBytesEqual(spanBuf.AsSpan(48, 16), 0x00);

        // Memory<byte> async crossing read
        var asyncBuf = new byte[64];
        asyncBuf.AsSpan().Fill(0xDD);
        snapshot.Position = 16;
        Assert.Equal(64, await snapshot.ReadAsync(asyncBuf.AsMemory(), CancellationToken.None));
        AssertAllBytesEqual(asyncBuf.AsSpan(0, 16), 0xA5);
        AssertAllBytesEqual(asyncBuf.AsSpan(16, 16), 0x00);
        AssertAllBytesEqual(asyncBuf.AsSpan(32, 16), 0x5A);
        AssertAllBytesEqual(asyncBuf.AsSpan(48, 16), 0x00);

        // 2. Reads entirely within the extended unwritten region [64..96)
        var extArray = new byte[40];
        extArray.AsSpan().Fill(0xCC);
        snapshot.Position = 64;
        Assert.Equal(32, snapshot.Read(extArray, 4, 32));
        AssertAllBytesEqual(extArray.AsSpan(0, 4), 0xCC);
        AssertAllBytesEqual(extArray.AsSpan(4, 32), 0x00);
        AssertAllBytesEqual(extArray.AsSpan(36, 4), 0xCC);

        var extSpan = new byte[32];
        extSpan.AsSpan().Fill(0xBB);
        snapshot.Position = 64;
        Assert.Equal(32, snapshot.Read(extSpan.AsSpan()));
        AssertAllBytesEqual(extSpan, 0x00);

        var extAsync = new byte[32];
        extAsync.AsSpan().Fill(0xAA);
        snapshot.Position = 64;
        Assert.Equal(32, await snapshot.ReadAsync(extAsync.AsMemory(), CancellationToken.None));
        AssertAllBytesEqual(extAsync, 0x00);
    }

    private static void AssertAllBytesEqual(ReadOnlySpan<byte> actual, byte expected)
    {
        for (var i = 0; i < actual.Length; i++)
        {
            if (actual[i] != expected)
            {
                Assert.Equal(expected, actual[i]);
            }
        }
    }

    private sealed class ShortReadBaseStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _maxReadBytes;
        private readonly long _declaredLength;
        private long _position;

        public ShortReadBaseStream(byte[] data, int maxReadBytes, long declaredLength)
        {
            _data = data;
            _maxReadBytes = maxReadBytes;
            _declaredLength = declaredLength;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _declaredLength;

        public override long Position
        {
            get => _position;
            set => _position = value;
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= _data.Length)
            {
                return 0;
            }

            var toCopy = (int)Math.Min(Math.Min(count, _maxReadBytes), _data.Length - _position);
            System.Buffer.BlockCopy(_data, (int)_position, buffer, offset, toCopy);
            _position += toCopy;
            return toCopy;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _declaredLength + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            _position = target;
            return _position;
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
