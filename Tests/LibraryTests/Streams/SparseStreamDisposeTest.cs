using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using DiscUtils.Streams;
using DiscUtils.VirtualFileSystem;

namespace LibraryTests.Streams;

/// <summary>
/// Verifies that disposing a sparse stream wrapper more than once has no further effect,
/// both directly and through streams opened from a <see cref="VirtualFileSystem"/>.
/// </summary>
public class SparseStreamDisposeTest
{
    private const string FileName = "file.txt";

    /// <summary>Identifies the wrapper under test.</summary>
    public enum WrapperKind
    {
        Plain,
        ExplicitExtents,
        ReadOnly,
    }

    /// <summary>Identifies the public route used to dispose a stream.</summary>
    public enum DisposeRoute
    {
        Dispose,
        Close,
        DisposeAsync,
    }

    /// <summary>Combines every wrapper, ownership and dispose route available on the current target.</summary>
    public static IEnumerable<object[]> WrapperCases()
    {
        foreach (var kind in new[] { WrapperKind.Plain, WrapperKind.ExplicitExtents, WrapperKind.ReadOnly })
        {
            foreach (var ownership in new[] { Ownership.None, Ownership.Dispose })
            {
                foreach (var route in Routes())
                {
                    yield return [kind, ownership, route];
                }
            }
        }
    }

    /// <summary>Lists the dispose routes available on the current target.</summary>
    public static IEnumerable<object[]> RouteCases()
    {
        foreach (var route in Routes())
        {
            yield return [route];
        }
    }

    [Fact]
    public void OpenedFileAndStreamReaderCanBothBeDisposed()
    {
        using var fs = new VirtualFileSystem(new VirtualFileSystemOptions());
        var file = fs.AddFile(FileName, Encoding.ASCII.GetBytes("content"));

        using (var stream = fs.OpenFile(FileName, FileMode.Open, FileAccess.Read))
        using (var reader = new StreamReader(stream))
        {
            Assert.Equal("content", reader.ReadToEnd());
        }

        Assert.Equal(7, file.Length);

        using var reopened = new StreamReader(fs.OpenFile(FileName, FileMode.Open, FileAccess.Read));
        Assert.Equal("content", reopened.ReadToEnd());
    }

    [Theory]
    [MemberData(nameof(RouteCases))]
    public async Task OpenedFileUpdatesLengthOnFirstDisposeOnly(DisposeRoute route)
    {
        using var fs = new VirtualFileSystem(new VirtualFileSystemOptions());
        var inner = new ProbeStream([1, 2, 3]);
        var file = fs.AddFile(FileName, (mode, access) => inner);

        var stream = fs.OpenFile(FileName, FileMode.Open, FileAccess.ReadWrite);
        stream.SetLength(10);
        Assert.Equal(3, file.Length);

        await DisposeAsync(stream, route);
        Assert.Equal(10, file.Length);

        // Anything assigned after the first dispose must survive later ones.
        file.Length = 42;
        await DisposeAsync(stream, route);
        await DisposeAsync(stream, route);

        Assert.Equal(42, file.Length);
        Assert.Equal(1, inner.DisposeCount);
        Assert.Throws<ObjectDisposedException>(() => stream.Length);
    }

    [Theory]
    [MemberData(nameof(WrapperCases))]
    public async Task OpenedSparseWrapperCanBeDisposedRepeatedly(WrapperKind kind, Ownership ownership, DisposeRoute route)
    {
        using var fs = new VirtualFileSystem(new VirtualFileSystemOptions());
        using var inner = new ProbeStream([1, 2, 3]);
        var file = fs.AddFile(FileName, (mode, access) => Wrap(inner, kind, ownership));

        var stream = fs.OpenFile(FileName, FileMode.Open, FileAccess.Read);
        inner.SetLength(10);

        await DisposeAsync(stream, route);
        await DisposeAsync(stream, route);

        Assert.Equal(10, file.Length);
        Assert.Equal(ownership == Ownership.Dispose ? 1 : 0, inner.DisposeCount);
    }

    [Theory]
    [MemberData(nameof(WrapperCases))]
    public async Task RepeatedDisposeDoesNothing(WrapperKind kind, Ownership ownership, DisposeRoute route)
    {
        using var inner = new ProbeStream([1, 2, 3]);
        var stream = Wrap(inner, kind, ownership);
        var events = new List<string>();

        stream.Disposing += (sender, e) =>
        {
            Assert.Same(stream, sender);
            Assert.Equal(0, inner.DisposeCount);
            events.Add($"disposing {stream.Length}");
        };
        stream.Disposed += (sender, e) =>
        {
            Assert.Same(stream, sender);
            events.Add($"disposed {inner.DisposeCount}");
        };

        await DisposeAsync(stream, route);

        var expectedDisposals = ownership == Ownership.Dispose ? 1 : 0;
        string[] expectedEvents = ["disposing 3", $"disposed {expectedDisposals}"];
        Assert.Equal(expectedEvents, events);
        Assert.Equal(expectedDisposals, inner.DisposeCount);
        var flushes = inner.FlushCount;
        if (ownership == Ownership.None)
        {
            // Every wrapper, including a read-only view, flushes a writable stream that it leaves open.
            Assert.Equal(1, flushes);
        }

        await DisposeAsync(stream, route);
        await DisposeAsync(stream, route);

        Assert.Equal(expectedEvents, events);
        Assert.Equal(expectedDisposals, inner.DisposeCount);
        Assert.Equal(flushes, inner.FlushCount);
        Assert.Throws<ObjectDisposedException>(() => stream.Length);

        if (ownership == Ownership.None)
        {
            inner.Position = 0;
            Assert.Equal(1, inner.ReadByte());
        }
    }

    [Theory]
    [MemberData(nameof(RouteCases))]
    public async Task SynchronizedOwnerCanBeDisposedRepeatedly(DisposeRoute route)
    {
        using var inner = new ProbeStream([1, 2, 3]);
        var wrapper = SparseStream.FromStream(inner, Ownership.Dispose);
        var disposing = 0;
        wrapper.Disposing += (sender, e) => disposing += (int)wrapper.Length;
        var stream = SparseStream.Synchronized(wrapper, Ownership.Dispose);

        await DisposeAsync(stream, route);
        await DisposeAsync(stream, route);

        Assert.Equal(3, disposing);
        Assert.Equal(1, inner.DisposeCount);
    }

    [Theory]
    [InlineData(WrapperKind.Plain)]
    [InlineData(WrapperKind.ReadOnly)]
    public void FailedDisposeCanBeRetriedWithoutRepeatingEvents(WrapperKind kind)
    {
        using var inner = new ProbeStream([1, 2, 3]) { DisposeFailures = 1 };
        var stream = Wrap(inner, kind, Ownership.Dispose);
        var disposing = 0;
        var disposed = 0;
        stream.Disposing += (sender, e) => disposing++;
        stream.Disposed += (sender, e) => disposed++;

        Assert.Throws<IOException>(stream.Dispose);
        Assert.Equal(0, inner.DisposeCount);

        stream.Dispose();
        stream.Dispose();

        Assert.Equal(1, inner.DisposeCount);
        Assert.Equal(1, disposing);
        Assert.Equal(1, disposed);
    }

    [Fact]
    public void FailedFlushOfUnownedStreamCanBeRetriedWithoutRepeatingEvents()
    {
        using var inner = new ProbeStream([1, 2, 3]) { FlushFailures = 1 };
        var stream = SparseStream.FromStream(inner, Ownership.None);
        var disposing = 0;
        var disposed = 0;
        stream.Disposing += (sender, e) => disposing++;
        stream.Disposed += (sender, e) => disposed++;

        Assert.Throws<IOException>(stream.Dispose);
        Assert.Equal(0, inner.FlushCount);

        stream.Dispose();
        stream.Dispose();

        Assert.Equal(1, inner.FlushCount);
        Assert.Equal(0, inner.DisposeCount);
        Assert.Equal(1, disposing);
        Assert.Equal(1, disposed);
    }

    private static IEnumerable<DisposeRoute> Routes()
    {
        yield return DisposeRoute.Dispose;
        yield return DisposeRoute.Close;
#if NETCOREAPP
        yield return DisposeRoute.DisposeAsync;
#endif
    }

    private static SparseStream Wrap(Stream inner, WrapperKind kind, Ownership ownership) => kind switch
    {
        WrapperKind.Plain => SparseStream.FromStream(inner, ownership),
        WrapperKind.ExplicitExtents => SparseStream.FromStream(inner, ownership, [new StreamExtent(0, 1)]),
        WrapperKind.ReadOnly => SparseStream.ReadOnly(SparseStream.FromStream(inner, ownership), ownership),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static ValueTask DisposeAsync(Stream stream, DisposeRoute route)
    {
        switch (route)
        {
            case DisposeRoute.Dispose:
                stream.Dispose();
                return default;

            case DisposeRoute.Close:
                stream.Close();
                return default;

#if NETCOREAPP
            case DisposeRoute.DisposeAsync:
                return stream.DisposeAsync();
#endif

            default:
                throw new ArgumentOutOfRangeException(nameof(route));
        }
    }

    /// <summary>
    /// Growable memory stream that counts completed flushes and dispose calls, and can fail a number of them first.
    /// </summary>
    private sealed class ProbeStream : MemoryStream
    {
        public ProbeStream(byte[] content)
        {
            Write(content, 0, content.Length);
            Position = 0;
        }

        public int DisposeCount { get; private set; }

        public int DisposeFailures { get; set; }

        public int FlushCount { get; private set; }

        public int FlushFailures { get; set; }

        public override void Flush()
        {
            if (FlushFailures > 0)
            {
                FlushFailures--;
                throw new IOException("Flush failed");
            }

            FlushCount++;
            base.Flush();
        }

        protected override void Dispose(bool disposing)
        {
            if (DisposeFailures > 0)
            {
                DisposeFailures--;
                throw new IOException("Dispose failed");
            }

            DisposeCount++;
            base.Dispose(disposing);
        }
    }
}
