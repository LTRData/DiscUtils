//
// Copyright (c) 2026, LTR Data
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
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Compression;
using DiscUtils.Streams;
using DiscUtils.Streams.Compatibility;
using LibraryTests.Helpers;

namespace LibraryTests.Compression;

/// <summary>
/// Read paths through which a <see cref="SizedDeflateStream"/> or a concatenation of them is consumed.
/// </summary>
public enum SizedDeflateReadPath
{
    /// <summary><see cref="Stream.Read(byte[], int, int)"/>.</summary>
    Array,

    /// <summary>Read into a <see cref="Span{T}"/>.</summary>
    Span,

    /// <summary><see cref="Stream.ReadByte"/>.</summary>
    ReadByte,

    /// <summary><see cref="Stream.ReadAsync(byte[], int, int, CancellationToken)"/>.</summary>
    TaskArray,

    /// <summary>Asynchronous read into array-backed <see cref="Memory{T}"/>.</summary>
    Memory,

    /// <summary>Asynchronous read into <see cref="Memory{T}"/> that is not backed by an array.</summary>
    NativeMemory,

    /// <summary><see cref="Stream.BeginRead"/> and <see cref="Stream.EndRead"/>.</summary>
    BeginEnd,
}

/// <summary>
/// Scenarios for HFS+ compressed resource members decoded through <see cref="SizedDeflateStream"/>.
/// </summary>
/// <remarks>
/// Members are encoded by the framework <see cref="DeflateStream"/> from a deterministic pattern, which is the
/// independent expected result. A regression on an asynchronous read path can recurse without bound and
/// terminate the process, so those scenarios are marked <see cref="IsolatedScenario.MayTerminateProcess"/>
/// and only run in a child process.
/// </remarks>
public static class SizedDeflateStreamScenarios
{
    /// <summary>The decompressed size of every HFS+ compressed resource block except the last.</summary>
    public const int MemberSize = 0x10000;

    /// <summary>The decompressed size of the final, short, member used by these scenarios.</summary>
    public const int TailSize = 371;

    private const int Guard = 5;
    private const int Slack = 64;
    private const byte Sentinel = 0xA5;
    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(30);
    private static readonly int[] ChunkSizes = [0, 1, 7, 4096, 65535, 13, 70000, 3];

    private static readonly SizedDeflateReadPath[] AllPaths =
        (SizedDeflateReadPath[])Enum.GetValues(typeof(SizedDeflateReadPath));

    private static readonly SizedDeflateReadPath[] AsyncPaths =
        [SizedDeflateReadPath.TaskArray, SizedDeflateReadPath.Memory, SizedDeflateReadPath.NativeMemory, SizedDeflateReadPath.BeginEnd];

    /// <summary>Gets the decompressed content of the first member.</summary>
    public static byte[] FirstData { get; } = Pattern(MemberSize, 0x2545F491);

    /// <summary>Gets the decompressed content of the final member.</summary>
    public static byte[] TailData { get; } = Pattern(TailSize, 0x6C078965);

    /// <summary>Gets the raw DEFLATE encoding of <see cref="FirstData"/>.</summary>
    public static byte[] FirstMember { get; } = Encode(FirstData);

    /// <summary>Gets the raw DEFLATE encoding of <see cref="TailData"/>.</summary>
    public static byte[] TailMember { get; } = Encode(TailData);

    /// <summary>The name of the scenario group, see <see cref="Group"/>.</summary>
    public const string GroupName = "sized-deflate";

    /// <summary>Gets all scenarios.</summary>
    public static IsolatedScenarioGroup Group { get; } =
        new(GroupName, typeof(SizedDeflateStream).Assembly, CreateScenarios());

    private static List<IsolatedScenario> CreateScenarios()
    {
        var scenarios = new List<IsolatedScenario>();

        // A scenario that reads through an asynchronous path may terminate the process on regression.
        void Add(string name, string expected, Func<Task<string>> run, SizedDeflateReadPath? path = null)
            => scenarios.Add(new(name, expected, run, MayTerminateProcess: path is { } p && IsAsync(p)));

        foreach (var path in AllPaths)
        {
            Add($"member-{path}", Delivered(MemberSize), () => ReadMemberAsync(FirstMember, FirstData, path), path);
            Add($"tail-{path}", Delivered(TailSize), () => ReadMemberAsync(TailMember, TailData, path), path);
            Add($"concat-{path}", Delivered(MemberSize + TailSize), () => ReadConcatenationAsync(path, wrap: true), path);
            Add($"direct-concat-{path}", Delivered(MemberSize + TailSize), () => ReadConcatenationAsync(path, wrap: false), path);
            Add($"corrupt-{path}", "InvalidDataException position=0", () => ReadCorruptMemberAsync(path), path);
            Add($"disposed-{path}", "ObjectDisposedException", () => ReadDisposedAsync(path), path);
        }

        foreach (var path in new[] { SizedDeflateReadPath.Array, SizedDeflateReadPath.Span, SizedDeflateReadPath.Memory })
        {
            Add($"buffer-{path}", Delivered(MemberSize + TailSize), () => ReadCompositionBufferAsync(path, wrap: true), path);
            Add($"direct-buffer-{path}", Delivered(MemberSize + TailSize), () => ReadCompositionBufferAsync(path, wrap: false), path);
        }

        foreach (var path in AsyncPaths)
        {
            Add($"pending-{path}", "pending-then-completed", () => ReadPendingAsync(path), path);
            Add($"backing-failure-{path}", "IOException position=0", () => ReadBackingFailureAsync(path), path);
        }

        Add("backing-failure-Array", "IOException position=0", () => ReadBackingFailureAsync(SizedDeflateReadPath.Array), SizedDeflateReadPath.Array);

        foreach (var path in new[] { SizedDeflateReadPath.TaskArray, SizedDeflateReadPath.Memory, SizedDeflateReadPath.NativeMemory })
        {
            Add($"cancel-before-{path}", Delivered(MemberSize), () => ReadAfterCancellationAsync(path, inFlight: false), path);
            Add($"cancel-in-flight-{path}", Delivered(MemberSize), () => ReadAfterCancellationAsync(path, inFlight: true), path);
        }

        Add("ownership-dispose", "backing-disposed", () => Task.FromResult(CheckOwnership(leaveOpen: false)));
        Add("ownership-leave-open", "backing-open", () => Task.FromResult(CheckOwnership(leaveOpen: true)));
        Add("ownership-composition", "members-disposed", () => Task.FromResult(CheckCompositionOwnership(wrap: true)));
        Add("ownership-direct", "members-disposed", () => Task.FromResult(CheckCompositionOwnership(wrap: false)));

        return scenarios;
    }

    private static string Delivered(int count) => $"delivered={count} position={count}";

    /// <summary>
    /// Reads one member in varied chunk sizes and checks data, sentinels, EOF, the advertised
    /// length and the logical position after every read. Also checks that synchronous paths only
    /// read the backing stream synchronously and asynchronous paths only asynchronously.
    /// </summary>
    private static async Task<string> ReadMemberAsync(byte[] member, byte[] expected, SizedDeflateReadPath path)
    {
        var backing = new ProbeStream(member);
        using var stream = new SizedDeflateStream(backing, CompressionMode.Decompress, false, MemberSize);

        Assert.True(stream.CanRead);
        Assert.False(stream.CanSeek);
        Assert.Equal(new StreamExtent(0, MemberSize), Assert.Single(stream.Extents));
        Assert.Empty(stream.GetExtentsInRange(MemberSize, 1));
        Assert.Equal(MemberSize, stream.Length);
        Assert.Equal(0, stream.Position);

        var delivered = await ReadToEndAsync(stream, path, MemberSize, expected, () => stream.Position);

        // The advertised length is capacity, not produced bytes.
        Assert.Equal(MemberSize, stream.Length);

        if (IsAsync(path))
        {
            Assert.Equal(0, backing.SyncReads);
            Assert.True(backing.AsyncReads > 0);
        }
        else
        {
            Assert.Equal(0, backing.AsyncReads);
            Assert.True(backing.SyncReads > 0);
        }

        return $"delivered={delivered} position={stream.Position}";
    }

    /// <summary>
    /// Reads the HFS+ compressed resource composition with and without sparse wrappers
    /// across the member boundary, checking the concatenated position and member positions.
    /// </summary>
    private static async Task<string> ReadConcatenationAsync(SizedDeflateReadPath path, bool wrap)
    {
        using var composition = new Composition(wrap);
        var concat = composition.Concat;

        Assert.Equal(2L * MemberSize, concat.Length);
        Assert.Collection(concat.Extents,
            extent => Assert.Equal(new StreamExtent(0, MemberSize), extent),
            extent => Assert.Equal(new StreamExtent(MemberSize, MemberSize), extent));
        concat.Flush();
        concat.Flush(true);

        var delivered = await ReadToEndAsync(
            concat,
            path,
            2 * MemberSize,
            [.. FirstData, .. TailData],
            () =>
            {
                Assert.Equal(concat.Position, composition.Members.Sum(m => m.Position));
                Assert.InRange(composition.Members[0].Position, 0, MemberSize);
                return concat.Position;
            });

        Assert.Equal(MemberSize, composition.Members[0].Position);
        Assert.Equal(TailSize, composition.Members[1].Position);

        return $"delivered={delivered} position={concat.Position}";
    }

    /// <summary>
    /// Reads the complete file content through <see cref="ZlibBuffer"/> in a single call, as HFS+ file
    /// content is read.
    /// </summary>
    private static async Task<string> ReadCompositionBufferAsync(SizedDeflateReadPath path, bool wrap)
    {
        using var composition = new Composition(wrap);
        var buffer = composition.Buffer;
        byte[] expected = [.. FirstData, .. TailData];

        Assert.Equal(2L * MemberSize, buffer.Capacity);

        var destination = new byte[expected.Length + Guard];
        destination.AsSpan().Fill(Sentinel);

        var read = path switch
        {
            SizedDeflateReadPath.Array => buffer.Read(0, destination, 0, expected.Length),
            SizedDeflateReadPath.Span => buffer.Read(0, destination.AsSpan(0, expected.Length)),
            SizedDeflateReadPath.Memory => await buffer.ReadAsync(0, destination.AsMemory(0, expected.Length), CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(path)),
        };

        Assert.Equal(expected.Length, read);
        Assert.True(expected.AsSpan().SequenceEqual(destination.AsSpan(0, expected.Length)));
        AssertFilled(destination.AsSpan(expected.Length));

        var concat = composition.Concat;
        Assert.Equal(composition.Members.Sum(m => m.Position), concat.Position);

        return $"delivered={read} position={concat.Position}";
    }

    /// <summary>
    /// Verifies that an asynchronous read is dispatched asynchronously to the backing stream: it stays
    /// pending while the backing read is pending and has not used a synchronous backing read.
    /// </summary>
    private static async Task<string> ReadPendingAsync(SizedDeflateReadPath path)
    {
        var backing = new ProbeStream(FirstMember);
        var gate = backing.HoldNextAsyncRead();
        using var stream = new SizedDeflateStream(backing, CompressionMode.Decompress, false, MemberSize);

        var destination = new byte[64];
        var pending = ReadOnceAsync(stream, path, destination, 0, destination.Length, CancellationToken.None);

        await WaitAsync(gate.Entered.Task);

        Assert.False(pending.IsCompleted);
        Assert.Equal(0, backing.SyncReads);
        Assert.Equal(1, backing.AsyncReads);
        Assert.Equal(0, stream.Position);

        gate.Release();
        var read = await WaitAsync(pending);

        Assert.InRange(read, 1, destination.Length);
        Assert.True(FirstData.AsSpan(0, read).SequenceEqual(destination.AsSpan(0, read)));
        Assert.Equal(read, stream.Position);
        Assert.Equal(0, backing.SyncReads);

        return "pending-then-completed";
    }

    /// <summary>
    /// Cancels a read before it starts or while its backing read is pending, then checks that no bytes
    /// were counted and that reading resumes with the correct data and position.
    /// </summary>
    private static async Task<string> ReadAfterCancellationAsync(SizedDeflateReadPath path, bool inFlight)
    {
        var backing = new ProbeStream(FirstMember);
        using var stream = new SizedDeflateStream(backing, CompressionMode.Decompress, false, MemberSize);

        var destination = NewDestination(MemberSize);

        // Deliver some bytes before a cancellation that precedes the read. A held backing read can
        // only be observed while the decoder has no buffered input, which is the case for the first read.
        var prefix = inFlight ? 0 : 100;
        var delivered = 0;
        while (delivered < prefix)
        {
            var read = await ReadOnceAsync(stream, path, destination, Guard + delivered, prefix - delivered, CancellationToken.None);
            Assert.NotEqual(0, read);
            delivered += read;
        }

        Assert.Equal(prefix, stream.Position);

        using (var cancellation = new CancellationTokenSource())
        {
            Task<int> canceled;
            if (inFlight)
            {
                var gate = backing.HoldNextAsyncRead();
                canceled = ReadOnceAsync(stream, path, destination, Guard + delivered, MemberSize - delivered, cancellation.Token);
                await WaitAsync(gate.Entered.Task);
                Assert.False(canceled.IsCompleted);
                cancellation.Cancel();
            }
            else
            {
                cancellation.Cancel();
                canceled = ReadOnceAsync(stream, path, destination, Guard + delivered, MemberSize - delivered, cancellation.Token);
            }

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WaitAsync(canceled));
        }

        Assert.Equal(prefix, stream.Position);

        var completed = await ReadToEndAsync(stream, path, MemberSize, FirstData, () => stream.Position, destination, delivered);

        return $"delivered={completed} position={stream.Position}";
    }

    /// <summary>
    /// Reads a member whose first block uses the reserved block type, which the decoder must reject.
    /// </summary>
    private static async Task<string> ReadCorruptMemberAsync(SizedDeflateReadPath path)
    {
        var backing = new ProbeStream([0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]);
        using var stream = new SizedDeflateStream(backing, CompressionMode.Decompress, false, MemberSize);

        var destination = new byte[16];
        await Assert.ThrowsAsync<InvalidDataException>(
            () => WaitAsync(ReadOnceAsync(stream, path, destination, 0, destination.Length, CancellationToken.None)));

        return $"InvalidDataException position={stream.Position}";
    }

    /// <summary>
    /// Fails the backing stream and checks that the same exception reaches the caller.
    /// </summary>
    private static async Task<string> ReadBackingFailureAsync(SizedDeflateReadPath path)
    {
        var failure = new IOException("Backing stream failure");
        var backing = new ProbeStream(FirstMember) { Failure = failure };
        using var stream = new SizedDeflateStream(backing, CompressionMode.Decompress, false, MemberSize);

        var destination = new byte[16];
        var thrown = await Assert.ThrowsAsync<IOException>(
            () => WaitAsync(ReadOnceAsync(stream, path, destination, 0, destination.Length, CancellationToken.None)));

        Assert.Same(failure, thrown);

        return $"IOException position={stream.Position}";
    }

    private static async Task<string> ReadDisposedAsync(SizedDeflateReadPath path)
    {
        var stream = new SizedDeflateStream(new ProbeStream(FirstMember), CompressionMode.Decompress, false, MemberSize);
        stream.Dispose();

        var destination = new byte[16];
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => WaitAsync(ReadOnceAsync(stream, path, destination, 0, destination.Length, CancellationToken.None)));

        return "ObjectDisposedException";
    }

    private static string CheckOwnership(bool leaveOpen)
    {
        var backing = new ProbeStream(FirstMember);
        var stream = new SizedDeflateStream(backing, CompressionMode.Decompress, leaveOpen, MemberSize);

        var destination = new byte[16];
        Assert.Equal(destination.Length, stream.Read(destination, 0, destination.Length));
        stream.Dispose();
        stream.Dispose();

        Assert.Equal(!leaveOpen, backing.IsDisposed);
        Assert.Equal(leaveOpen ? 0 : 1, backing.DisposeCount);

        if (leaveOpen)
        {
            // The caller still owns a usable stream.
            backing.Position = 0;
            Assert.Equal(FirstMember[0], backing.ReadByte());
            backing.Dispose();
            return "backing-open";
        }

        return "backing-disposed";
    }

    private static string CheckCompositionOwnership(bool wrap)
    {
        using var composition = new Composition(wrap);
        composition.Buffer.Dispose();
        Assert.True(composition.Fork.CanRead);
        Assert.All(composition.Windows, window => Assert.False(window.CanRead));

        foreach (var member in composition.Members)
        {
            Assert.Throws<ObjectDisposedException>(() => member.Read(new byte[1], 0, 1));
        }

        return "members-disposed";
    }

    /// <summary>
    /// Reads until the stream reports EOF, checking each result against <paramref name="expected"/> and
    /// the position reported by <paramref name="position"/> after every read.
    /// </summary>
    private static async Task<int> ReadToEndAsync(
        Stream stream,
        SizedDeflateReadPath path,
        int capacity,
        byte[] expected,
        Func<long> position,
        byte[]? destination = null,
        int delivered = 0)
    {
        destination ??= NewDestination(capacity);

        var chunk = 0;
        while (true)
        {
            int read;
            int requested;
            if (path == SizedDeflateReadPath.ReadByte)
            {
                requested = 1;
                var value = stream.ReadByte();
                read = value < 0 ? 0 : 1;
                if (value >= 0)
                {
                    destination[Guard + delivered] = (byte)value;
                }
            }
            else
            {
                // Requests can exceed the bytes the stream produces, up to its advertised capacity.
                var room = destination.Length - Guard - Guard - delivered;
                Assert.True(room > 0);
                requested = Math.Min(ChunkSizes[chunk++ % ChunkSizes.Length], room);
                read = await ReadOnceAsync(stream, path, destination, Guard + delivered, requested, CancellationToken.None);
            }

            Assert.InRange(read, 0, requested);
            delivered += read;
            Assert.InRange(delivered, 0, expected.Length);
            Assert.Equal(delivered, position());

            if (read == 0 && requested != 0)
            {
                break;
            }
        }

        Assert.Equal(expected.Length, delivered);
        Assert.True(expected.AsSpan().SequenceEqual(destination.AsSpan(Guard, delivered)));
        AssertFilled(destination.AsSpan(0, Guard));
        AssertFilled(destination.AsSpan(Guard + delivered));

        // EOF is stable and does not move the position.
        Assert.Equal(0, await ReadOnceAsync(stream, path, destination, Guard + delivered, 1, CancellationToken.None));
        Assert.Equal(delivered, position());

        return delivered;
    }

    private static byte[] NewDestination(int capacity)
    {
        var destination = new byte[Guard + capacity + Slack + Guard];
        destination.AsSpan().Fill(Sentinel);
        return destination;
    }

    private static void AssertFilled(ReadOnlySpan<byte> region)
    {
        for (var i = 0; i < region.Length; i++)
        {
            if (region[i] != Sentinel)
            {
                Assert.Fail($"Byte {i} outside the delivered data was overwritten.");
            }
        }
    }

    private static bool IsAsync(SizedDeflateReadPath path) => Array.IndexOf(AsyncPaths, path) >= 0;

    /// <summary>
    /// Performs one read through <paramref name="path"/>. Synchronous paths complete before returning.
    /// </summary>
    private static Task<int> ReadOnceAsync(
        Stream stream,
        SizedDeflateReadPath path,
        byte[] destination,
        int offset,
        int count,
        CancellationToken cancellationToken)
    {
        try
        {
            switch (path)
            {
                case SizedDeflateReadPath.Array:
                    return Task.FromResult(stream.Read(destination, offset, count));

                case SizedDeflateReadPath.Span:
                    return Task.FromResult(stream.Read(destination.AsSpan(offset, count)));

                case SizedDeflateReadPath.ReadByte:
                    if (count == 0)
                    {
                        return Task.FromResult(0);
                    }

                    var value = stream.ReadByte();
                    if (value < 0)
                    {
                        return Task.FromResult(0);
                    }

                    destination[offset] = (byte)value;
                    return Task.FromResult(1);

                case SizedDeflateReadPath.TaskArray:
                    return stream.ReadAsync(destination, offset, count, cancellationToken);

                case SizedDeflateReadPath.Memory:
                    return stream.ReadAsync(destination.AsMemory(offset, count), cancellationToken).AsTask();

                case SizedDeflateReadPath.NativeMemory:
                    return ReadNativeAsync(stream, destination, offset, count, cancellationToken);

                case SizedDeflateReadPath.BeginEnd:
                    return ReadBeginEndAsync(stream, destination, offset, count);

                default:
                    throw new ArgumentOutOfRangeException(nameof(path));
            }
        }
        catch (Exception ex)
        {
            return Task.FromException<int>(ex);
        }
    }

    private static async Task<int> ReadNativeAsync(Stream stream, byte[] destination, int offset, int count, CancellationToken cancellationToken)
    {
        using var memory = new UnmanagedMemoryManager(count);
        // Empty memory is always reported as an empty array segment.
        Assert.True(count == 0 || !MemoryMarshal.TryGetArray<byte>(memory.Memory, out _));

        var read = await stream.ReadAsync(memory.Memory, cancellationToken).ConfigureAwait(false);
        Assert.InRange(read, 0, count);
        memory.GetSpan().Slice(0, read).CopyTo(destination.AsSpan(offset));
        return read;
    }

    private static Task<int> ReadBeginEndAsync(Stream stream, byte[] destination, int offset, int count)
    {
        var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = new object();
        var callbacks = 0;

        var result = stream.BeginRead(destination, offset, count, asyncResult =>
        {
            try
            {
                Assert.Equal(1, Interlocked.Increment(ref callbacks));
                Assert.Same(state, asyncResult.AsyncState);
                completion.SetResult(stream.EndRead(asyncResult));
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        }, state);

        Assert.Same(state, result.AsyncState);
        return completion.Task;
    }

    private static async Task WaitAsync(Task task)
    {
        if (await Task.WhenAny(task, Task.Delay(GateTimeout)).ConfigureAwait(false) != task)
        {
            throw new TimeoutException("Read did not complete in time.");
        }

        await task.ConfigureAwait(false);
    }

    private static async Task<T> WaitAsync<T>(Task<T> task)
    {
        await WaitAsync((Task)task).ConfigureAwait(false);
        return await task.ConfigureAwait(false);
    }

    private static byte[] Pattern(int length, uint seed)
    {
        // Alternate compressible text-like runs with pseudo-random runs so that the encoding
        // contains both Huffman-coded and stored data and spans several backing reads.
        var data = new byte[length];
        var state = seed;
        for (var i = 0; i < length; i++)
        {
            if (((i / 4096) & 1) == 0)
            {
                data[i] = (byte)('a' + (i * 7 + i / 251) % 26);
            }
            else
            {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                data[i] = (byte)state;
            }
        }

        return data;
    }

    private static byte[] Encode(byte[] data)
    {
        using var encoded = new MemoryStream();
        using (var deflate = new DeflateStream(encoded, CompressionLevel.Optimal, leaveOpen: true))
        {
            deflate.Write(data, 0, data.Length);
        }

        return encoded.ToArray();
    }

    /// <summary>
    /// The HFS+ compressed resource composition: each member is a window of the resource data,
    /// decoded by a <see cref="SizedDeflateStream"/>. Keep the original wrapped path as a control.
    /// </summary>
    private sealed class Composition : IDisposable
    {
        private readonly StreamBuffer _forkBuffer;

        public Composition(bool wrap)
        {
            // Lay out the members with leading, intermediate and trailing data in one resource fork.
            const int Leading = 37;
            byte[] fork = [.. new byte[Leading], .. FirstMember, .. new byte[11], .. TailMember, .. new byte[19]];
            Fork = new MemoryStream(fork, writable: false);
            _forkBuffer = new StreamBuffer(Fork, Ownership.Dispose);

            (int Offset, int Length)[] windows =
            [
                (Leading, FirstMember.Length),
                (Leading + FirstMember.Length + 11, TailMember.Length),
            ];

            Windows = new BufferStream[windows.Length];
            Members = new SizedDeflateStream[windows.Length];
            var sparse = new SparseStream[windows.Length];
            for (var i = 0; i < windows.Length; i++)
            {
                Windows[i] = new BufferStream(new SubBuffer(_forkBuffer, windows[i].Offset, windows[i].Length), FileAccess.Read);
                Members[i] = new SizedDeflateStream(Windows[i], CompressionMode.Decompress, false, MemberSize);
                sparse[i] = wrap ? SparseStream.FromStream(Members[i], Ownership.Dispose) : Members[i];
            }

            Concat = new ConcatStream(Ownership.Dispose, sparse);
            Buffer = new ZlibBuffer(Concat, Ownership.Dispose);
        }

        public MemoryStream Fork { get; }

        public BufferStream[] Windows { get; }

        public SizedDeflateStream[] Members { get; }

        public ConcatStream Concat { get; }

        public ZlibBuffer Buffer { get; }

        public void Dispose()
        {
            Buffer.Dispose();
            _forkBuffer.Dispose();
        }
    }

    /// <summary>
    /// Memory that is not backed by a managed array.
    /// </summary>
    private sealed unsafe class UnmanagedMemoryManager : MemoryManager<byte>
    {
        private readonly int _length;
        private IntPtr _pointer;

        public UnmanagedMemoryManager(int length)
        {
            _length = length;
            _pointer = Marshal.AllocHGlobal(Math.Max(1, length));
        }

        public override Span<byte> GetSpan()
        {
            if (_pointer == IntPtr.Zero)
            {
                throw new ObjectDisposedException(nameof(UnmanagedMemoryManager));
            }

            return new((void*)_pointer, _length);
        }

        public override MemoryHandle Pin(int elementIndex = 0)
            => new((byte*)_pointer + elementIndex);

        public override void Unpin()
        {
        }

        protected override void Dispose(bool disposing)
        {
            if (_pointer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_pointer);
                _pointer = IntPtr.Zero;
            }
        }
    }

    /// <summary>
    /// A read-only backing stream that records how it is read, can hold an asynchronous read pending
    /// and can fail reads.
    /// </summary>
    private sealed class ProbeStream : Stream
    {
        private readonly byte[] _data;
        private long _position;
        private Gate? _gate;
        private int _syncReads;
        private int _asyncReads;

        public ProbeStream(byte[] data)
        {
            _data = data;
        }

        /// <summary>Gets the number of synchronous reads.</summary>
        public int SyncReads => Volatile.Read(ref _syncReads);

        /// <summary>Gets the number of asynchronous reads, including Begin/End reads.</summary>
        public int AsyncReads => Volatile.Read(ref _asyncReads);

        /// <summary>Gets whether the stream has been disposed.</summary>
        public bool IsDisposed => DisposeCount != 0;

        public int DisposeCount { get; private set; }

        /// <summary>Gets or sets an exception to throw from every read.</summary>
        public Exception? Failure { get; set; }

        public override bool CanRead => !IsDisposed;

        public override bool CanSeek => !IsDisposed;

        public override bool CanWrite => false;

        public override long Length => _data.Length;

        public override long Position
        {
            get => _position;
            set => _position = value;
        }

        /// <summary>
        /// Holds the next asynchronous read until <see cref="Gate.Release"/> or its cancellation.
        /// </summary>
        public Gate HoldNextAsyncRead()
        {
            var gate = new Gate();
            _gate = gate;
            return gate;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Interlocked.Increment(ref _syncReads);
            return ReadCore(buffer.AsSpan(offset, count));
        }

#if NETCOREAPP
        public override int Read(Span<byte> buffer)
        {
            Interlocked.Increment(ref _syncReads);
            return ReadCore(buffer);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ReadCoreAsync(buffer, cancellationToken);
#endif

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadCoreAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override IAsyncResult BeginRead(byte[] buffer, int offset, int count, AsyncCallback? callback, object? state)
        {
            var task = ReadCoreAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask();
            var completion = new TaskCompletionSource<int>(state);
            task.ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    completion.SetException(t.Exception!.InnerExceptions);
                }
                else if (t.IsCanceled)
                {
                    completion.SetCanceled();
                }
                else
                {
                    completion.SetResult(t.Result);
                }

                callback?.Invoke(completion.Task);
            }, TaskScheduler.Default);
            return completion.Task;
        }

        public override int EndRead(IAsyncResult asyncResult)
            => ((Task<int>)asyncResult).GetAwaiter().GetResult();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            DisposeCount++;
            base.Dispose(disposing);
        }

        private async ValueTask<int> ReadCoreAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _asyncReads);

            var gate = Interlocked.Exchange(ref _gate, null);
            if (gate is null)
            {
                await Task.Yield();
            }
            else
            {
                gate.Entered.TrySetResult(true);
                var canceled = Task.Delay(Timeout.Infinite, cancellationToken);
                await Task.WhenAny(gate.Released.Task, canceled).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return ReadCore(buffer.Span);
        }

        private int ReadCore(Span<byte> buffer)
        {
            if (IsDisposed)
            {
                throw new ObjectDisposedException(nameof(ProbeStream));
            }

            if (Failure is not null)
            {
                throw Failure;
            }

            var available = (int)Math.Max(0, Math.Min(buffer.Length, _data.Length - _position));
            _data.AsSpan((int)_position, available).CopyTo(buffer);
            _position += available;
            return available;
        }
    }

    /// <summary>
    /// Holds one asynchronous backing read pending.
    /// </summary>
    private sealed class Gate
    {
        /// <summary>Gets a task that completes when the held read has started.</summary>
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Gets the source that releases the held read.</summary>
        public TaskCompletionSource<bool> Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Releases the held read.</summary>
        public void Release() => Released.TrySetResult(true);
    }
}
