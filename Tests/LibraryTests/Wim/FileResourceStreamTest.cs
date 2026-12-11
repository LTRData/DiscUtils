#if NET8_0_OR_GREATER
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.IO;
using System.Reflection;
using DiscUtils.Streams;
using DiscUtils.Wim;

namespace LibraryTests.Wim;

public class FileResourceStreamTest
{
    private const int ChunkSize = 32768;
    private const int ChunkCount = 4;
    private const int OffsetTableSize = (ChunkCount - 1) * sizeof(uint);

    private static readonly Assembly WimAssembly = typeof(WimFile).Assembly;
    private static readonly Type HeaderType = WimType("ShortResourceHeader");
    private static readonly Type FlagsType = WimType("FileFlags");
    private static readonly ConstructorInvoker ResourceConstructor = ConstructorInvoker.Create(
        WimType("FileResourceStream").GetConstructor([typeof(Stream), HeaderType, FlagsType, typeof(int)])
        ?? throw new InvalidOperationException("Missing WIM resource stream constructor."));

    [Theory]
    [InlineData(Decoder.Lzx)]
    [InlineData(Decoder.Xpress)]
    [InlineData(Decoder.None)]
    public void ReadAndDisposeReturnsAllLeases(Decoder decoder)
    {
        VerifySuccessfulRead(decoder);
    }

    [Theory]
    [InlineData(Decoder.Lzx, OpenFault.InitialLength, 1, 0)]
    [InlineData(Decoder.Lzx, OpenFault.FinalLength, 2, OffsetTableSize)]
    [InlineData(Decoder.Lzx, OpenFault.FirstOffset, 1, 0)]
    [InlineData(Decoder.Lzx, OpenFault.OffsetContinuation, 1, OffsetTableSize - 2)]
    [InlineData(Decoder.Lzx, OpenFault.ShortOffset, 1, OffsetTableSize - 2)]
    [InlineData(Decoder.Xpress, OpenFault.FinalLength, 2, OffsetTableSize)]
    [InlineData(Decoder.None, OpenFault.FinalLength, 2, OffsetTableSize)]
    public void FailedOpenReturnsLeasesAndLeavesBackingStreamUsable(
        Decoder decoder, OpenFault fault, int lengthQueries, int bytesRead)
    {
        var (data, _) = CreateResource(decoder);
        using var backing = new ResourceBackingStream(data, fault);
        var header = CreateHeader();
        var flags = GetFlags(decoder);
        using var leases = new PoolLeaseTrace();

        var error = Record.Exception(() =>
        {
            using var capture = leases.Capture();
            using var resource = OpenResource(backing, header, flags);
        });

        if (fault == OpenFault.ShortOffset)
        {
            Assert.IsType<EndOfStreamException>(error);
        }
        else
        {
            Assert.Same(backing.Error, error);
        }

        Assert.Equal(lengthQueries, backing.LengthQueries);
        Assert.Equal(bytesRead, backing.Position);
        AssertBackingStreamUsable(backing);
        leases.AssertBalanced();

        VerifySuccessfulRead(decoder);
    }

    private static void VerifySuccessfulRead(Decoder decoder)
    {
        var (data, expected) = CreateResource(decoder);
        using var backing = new ResourceBackingStream(data, OpenFault.None);
        var header = CreateHeader();
        var flags = GetFlags(decoder);
        var actual = new byte[expected.Length];
        using var leases = new PoolLeaseTrace();
        bool openedWithWorkspace;

        using (leases.Capture())
        {
            using var resource = OpenResource(backing, header, flags);
            openedWithWorkspace = leases.SawLzxWorkspaceRent;
            using var outer = SparseStream.FromStream(resource, Ownership.Dispose);
            outer.ReadExactly(actual);
        }

        Assert.Equal(decoder == Decoder.Lzx, openedWithWorkspace);
        Assert.Equal(expected, actual);
        AssertBackingStreamUsable(backing);
        leases.AssertBalanced();
    }

    private static void AssertBackingStreamUsable(ResourceBackingStream backing)
    {
        Assert.Equal(0, backing.DisposeCalls);
        backing.Position = 0;
        Assert.Equal(0, backing.ReadByte());
    }

    // Keep fault injection at the borrowed resource stream boundary without adding a production test hook.
    private static Type WimType(string name) => WimAssembly.GetType($"DiscUtils.Wim.{name}")
        ?? throw new InvalidOperationException($"Missing WIM type {name}.");

    private static object CreateHeader()
    {
        var header = Activator.CreateInstance(HeaderType)
            ?? throw new InvalidOperationException("Could not construct a WIM resource header.");
        var originalSize = HeaderType.GetField("OriginalSize")
            ?? throw new InvalidOperationException("Missing WIM resource header size.");
        var flags = HeaderType.GetField("Flags")
            ?? throw new InvalidOperationException("Missing WIM resource header flags.");
        originalSize.SetValue(header, (long)(ChunkCount * ChunkSize));
        flags.SetValue(header, Enum.Parse(flags.FieldType, "Compressed"));
        return header;
    }

    private static object GetFlags(Decoder decoder) => decoder == Decoder.None
        ? Enum.ToObject(FlagsType, 0)
        : Enum.Parse(FlagsType, $"{decoder}Compression", ignoreCase: true);

    private static Stream OpenResource(Stream backing, object header, object flags)
        => (Stream)ResourceConstructor.Invoke(backing, header, flags, ChunkSize);

    private static (byte[] Data, byte[] Expected) CreateResource(Decoder decoder)
    {
        var expected = new byte[ChunkCount * ChunkSize];
        expected.AsSpan(0, ChunkSize).Fill((byte)'A');
        expected.AsSpan(ChunkSize, ChunkSize).Fill((byte)'B');
        expected.AsSpan(2 * ChunkSize, ChunkSize).Fill((byte)'C');
        expected.AsSpan(3 * ChunkSize, ChunkSize).Fill((byte)'Z');

        // wimlib 1.14.5, level 50, compressed a 32 KiB chunk of ASCII Z for each codec.
        var lastChunk = decoder switch
        {
            Decoder.Lzx => Convert.FromHexString(
                "00300000000000002102D3077D9F00FE000000000000080033847D9FC8F70000" +
                "0000000000001022FF7DDF276F1EFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF" +
                "FFFFFFFFFFFFFFFFFFFFFFFF80FF"),
            Decoder.Xpress => Convert.FromHexString(
                "0000000000000000000000000000000000000000000000000000000000000000" +
                "0000000000000000000000000001000000000000000000000000000000000000" +
                "0000000000000000000000000000000000000000000000000000000000000000" +
                "0000000000000000000000000000000000000000000000000000000000000000" +
                "0200000000000020000000000000000000000000000000000000000000000000" +
                "0000000000000000000000000000000000000000000000000000000000000000" +
                "0000000000000000000000000000000000000000000000000000000000000000" +
                "0000000000000000000000000000000000000000000000000000000000000000" +
                "00380000FFFB7F"),
            _ => expected.AsSpan(3 * ChunkSize).ToArray()
        };

        // The first three chunks are stored verbatim. Offsets are relative to the end of the table.
        var data = new byte[OffsetTableSize + 3 * ChunkSize + lastChunk.Length];
        for (var i = 1; i < ChunkCount; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan((i - 1) * sizeof(uint)), (uint)(i * ChunkSize));
        }

        expected.AsSpan(0, 3 * ChunkSize).CopyTo(data.AsSpan(OffsetTableSize));
        lastChunk.AsSpan().CopyTo(data.AsSpan(OffsetTableSize + 3 * ChunkSize));
        return (data, expected);
    }

    public enum Decoder
    {
        None,
        Lzx,
        Xpress
    }

    public enum OpenFault
    {
        None,
        InitialLength,
        FinalLength,
        FirstOffset,
        OffsetContinuation,
        ShortOffset
    }

    private sealed class ResourceBackingStream(byte[] data, OpenFault fault)
        : MemoryStream(data, 0, data.Length, writable: false, publiclyVisible: true)
    {
        public IOException Error { get; } = new("Injected WIM metadata I/O failure.");

        public int LengthQueries { get; private set; }

        public int DisposeCalls { get; private set; }

        public override long Length
        {
            get
            {
                ++LengthQueries;
                if ((fault == OpenFault.InitialLength && LengthQueries == 1) ||
                    (fault == OpenFault.FinalLength && LengthQueries == 2))
                {
                    throw Error;
                }

                return base.Length;
            }
        }

        public override int Read(Span<byte> buffer)
        {
            const int partialOffsetEnd = OffsetTableSize - 2;
            var position = (int)base.Position;
            if (fault == OpenFault.FirstOffset || (fault == OpenFault.OffsetContinuation && position >= partialOffsetEnd))
            {
                throw Error;
            }

            // Admit two complete offsets and two bytes of the last offset before throwing or reporting EOF.
            var end = fault is OpenFault.OffsetContinuation or OpenFault.ShortOffset ? partialOffsetEnd : (int)base.Length;
            if (position >= end)
            {
                return 0;
            }

            var count = Math.Min(end - position, buffer.Length);
            GetBuffer().AsSpan(position, count).CopyTo(buffer);
            base.Position += count;
            return count;
        }

        protected override void Dispose(bool disposing)
        {
            ++DisposeCalls;
            base.Dispose(disposing);
        }
    }

    // ArrayPool events are synchronous. Filter by calling thread and pool so parallel tests cannot affect the ledger.
    private sealed class PoolLeaseTrace : EventListener
    {
        private readonly int _bytePool = ArrayPool<byte>.Shared.GetHashCode();
        private readonly int _ushortPool = ArrayPool<ushort>.Shared.GetHashCode();
        private readonly List<(bool Rent, int Pool, int Buffer)> _events = new(32);
        private int _threadId;

        public bool SawLzxWorkspaceRent => _events.Exists(e => e.Rent && e.Pool == _ushortPool);

        public CaptureScope Capture()
        {
            _threadId = Environment.CurrentManagedThreadId;
            return new CaptureScope(this);
        }

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "System.Buffers.ArrayPoolEventSource")
            {
                EnableEvents(source, EventLevel.Verbose);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs args)
        {
            if (_threadId == Environment.CurrentManagedThreadId &&
                args.EventName is "BufferRented" or "BufferReturned" &&
                args.Payload?[0] is int buffer && args.Payload[2] is int pool &&
                (pool == _bytePool || pool == _ushortPool))
            {
                _events.Add((args.EventName == "BufferRented", pool, buffer));
            }
        }

        public void AssertBalanced()
        {
            var outstanding = new Dictionary<(int Pool, int Buffer), int>();
            foreach (var (rent, pool, buffer) in _events)
            {
                var key = (pool, buffer);
                outstanding.TryGetValue(key, out var count);
                if (rent)
                {
                    outstanding[key] = count + 1;
                }
                else
                {
                    Assert.True(count > 0, $"Buffer {buffer} was returned without a matching rent from pool {pool}.");
                    if (count == 1)
                    {
                        outstanding.Remove(key);
                    }
                    else
                    {
                        outstanding[key] = count - 1;
                    }
                }
            }

            Assert.Empty(outstanding);
        }

        public readonly struct CaptureScope(PoolLeaseTrace owner) : IDisposable
        {
            public void Dispose() => owner._threadId = 0;
        }
    }
}
#endif
