using DiscUtils.Ntfs;
using DiscUtils.Streams;
using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LibraryTests.Ntfs;

public class FaultedStorageTest
{
    [Fact]
    public async Task CachedVolumeStopsDeviceAccessAndDisposesDirtyHandles()
    {
        using var image = new MemoryStream();
        using var disk = new RecordingStorage(image);
        using var fs = NtfsTestVolume.Format(disk);
        using var file = fs.OpenFile("sample", FileMode.Create);
        file.WriteByte(42);
        var mount = fs.GetFile(fs.GetDirectoryEntry("sample")!.Value.Reference).Context;
        var raw = Assert.IsAssignableFrom<SparseStream>(fs.RawStream);
        raw.Position = 0;
        var boot = raw.ReadByte();
        raw.Position = 0;
        var before = image.ToArray();
        int calls = disk.Calls;
        var cause = new IOException("injected");
        mount.State.SetFault("test activation", cause);

        Assert.False(raw.CanWrite);
        Assert.Throws<IOException>(() => raw.ReadByte());
        Assert.Throws<IOException>(() => raw.WriteByte(1));
        Assert.Throws<IOException>(() => raw.SetLength(0));
        Assert.Throws<IOException>(() => raw.Flush(true));
        await Assert.ThrowsAsync<IOException>(() => raw.FlushAsync(new CancellationToken(true)));
        file.Dispose();
        file.Dispose();
        fs.Dispose();
        fs.Dispose();
        Assert.Equal(calls, disk.Calls);
        Assert.True(before.AsSpan().SequenceEqual(image.ToArray()));
        Assert.True(disk.CanRead);
        using var snapshot = new MemoryStream(before, writable: false);
        Assert.Equal(boot, snapshot.ReadByte());
        Assert.False(snapshot.CanWrite);
    }

    [Fact]
    public async Task SubmittedReadCanFinishButNextDeviceReadIsRejected()
    {
        using var image = new MemoryStream(new byte[8]);
        using var disk = new GatedRead(image);
        var state = new NtfsMountState();
        using var storage = new NtfsStorageStream(state, disk, Ownership.None);
        var bytes = new byte[2];
        var read = ReadPair(storage, bytes);
        Assert.False(read.IsCompleted);
        state.SetFault("while first read was pending", new IOException());
        disk.Release.SetResult(true);
        var error = await Assert.ThrowsAsync<IOException>(() => read);
        Assert.Contains("structurally faulted", error.Message);
        Assert.Equal(1, disk.Reads);
        Assert.Equal(42, bytes[0]);
    }

    [Fact]
    public async Task HealthyFacadePreservesOverloadSelectionDurabilityAndMapping()
    {
        using var image = new MemoryStream(new byte[64]);
        using var device = new DispatchStorage(image);
        var state = new NtfsMountState();
        using var view = new NtfsStorageStream(state, device, Ownership.None);
        byte[] bytes = [42];
        view.Write(bytes, 0, 1);
        view.Write(bytes.AsSpan());
        await view.WriteAsync(bytes, 0, 1, default);
        await view.WriteAsync(bytes.AsMemory(), default);
        view.Position = 0;
        Assert.Equal(1, view.Read(bytes, 0, 1));
        Assert.Equal(1, view.Read(bytes.AsSpan()));
        Assert.Equal(1, await view.ReadAsync(bytes, 0, 1, default));
        Assert.Equal(1, await view.ReadAsync(bytes.AsMemory(), default));
        view.Flush();
        view.Flush(true);
        await view.FlushAsync(default);
        Assert.Equal(new[] { "write-array", "write-span", "write-array-async", "write-memory",
            "read-array", "read-span", "read-array-async", "read-memory", "flush", "durable", "flush-async" }, device.Calls);
        Assert.Equal(17, view.GetPositionInBaseStream(image, 7));
        using var map = view.MapContent(7, 2).GetEnumerator();
        Assert.True(map.MoveNext());
        Assert.Equal(17, map.Current.Start);
        Assert.Equal(4, view.Extents.Single().Length);
        state.SetFault("mapping", new IOException());
        Assert.Throws<IOException>(() => map.MoveNext());
        Assert.Throws<IOException>(() => view.GetPositionInBaseStream(image, 7));
        view.Dispose();
        Assert.True(device.CanRead);
    }

    private sealed class DispatchStorage(MemoryStream image)
        : WrappingMappedStream<MemoryStream>(image, Ownership.None, null)
    {
        internal readonly List<string> Calls = [];
        public override long? GetPositionInBaseStream(Stream baseStream, long position) => position + 10;
        public override IEnumerable<StreamExtent> MapContent(long start, long length) => [new(start + 10, length)];
        public override IEnumerable<StreamExtent> Extents => [new(0, 4)];
        public override int Read(byte[] data, int offset, int count) { Calls.Add("read-array"); return count; }
        public override int Read(Span<byte> data) { Calls.Add("read-span"); return data.Length; }
        public override Task<int> ReadAsync(byte[] data, int offset, int count, CancellationToken token)
        { Calls.Add("read-array-async"); return Task.FromResult(count); }
        public override ValueTask<int> ReadAsync(Memory<byte> data, CancellationToken token)
        { Calls.Add("read-memory"); return new(data.Length); }
        public override void Write(byte[] data, int offset, int count) => Calls.Add("write-array");
        public override void Write(ReadOnlySpan<byte> data) => Calls.Add("write-span");
        public override Task WriteAsync(byte[] data, int offset, int count, CancellationToken token)
        { Calls.Add("write-array-async"); return Task.CompletedTask; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token)
        { Calls.Add("write-memory"); return default; }
        public override void Flush() => Calls.Add("flush");
        public override void Flush(bool durable) => Calls.Add(durable ? "durable" : "ordinary");
        public override Task FlushAsync(CancellationToken token) { Calls.Add("flush-async"); return Task.CompletedTask; }
    }

    private static async Task<int> ReadPair(SparseStream stream, byte[] bytes)
    {
        int n = await stream.ReadAsync(bytes.AsMemory(), default);
        return n + await stream.ReadAsync(bytes.AsMemory(n), default);
    }

    private sealed class GatedRead(MemoryStream image)
        : WrappingMappedStream<MemoryStream>(image, Ownership.None, null)
    {
        internal readonly TaskCompletionSource<bool> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Reads;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
        {
            Reads++;
            await Release.Task.ConfigureAwait(false);
            buffer.Span[0] = 42;
            return 1;
        }
    }

    internal sealed class RecordingStorage(MemoryStream image)
        : WrappingMappedStream<MemoryStream>(image, Ownership.None, null)
    {
        internal int Calls { get; private set; }
        public override void Write(byte[] buffer, int offset, int count) { Calls++; base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Calls++; base.Write(buffer); }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token)
        { Calls++; return base.WriteAsync(buffer, token); }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token)
        { Calls++; return base.WriteAsync(buffer, offset, count, token); }
        public override void SetLength(long value) { Calls++; base.SetLength(value); }
        public override void Flush() { Calls++; base.Flush(); }
        public override void Flush(bool durable) { Calls++; base.Flush(durable); }
        public override Task FlushAsync(CancellationToken token) { Calls++; return base.FlushAsync(token); }
    }
}
