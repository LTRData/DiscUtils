using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class PublicAsyncIoTest
{
    private const int Cluster = 4096;

    [Theory]
    [InlineData("read", 1, 123)]
    [InlineData("write", 17, 1)]
    [InlineData("write", 4090, 25)]
    [InlineData("write", 4096, 8192)]
    [InlineData("clear", 4090, 25)]
    [InlineData("cancel-read", 0, 1)]
    [InlineData("short-eof", 0, 8192)]
    [InlineData("compressed-cancel", 0, 37)]
    public async Task ColdBackingSubmission(string operation, int offset, int count)
    {
        using var image = new MemoryStream();
        var expected = new byte[16 * Cluster];
        if (operation == "compressed-cancel") expected.AsSpan().Fill(42);
        else new Random(854).NextBytes(expected);
        using (var setup = NtfsTestVolume.Format(image))
        using (var file = setup.OpenFile("sample", FileMode.CreateNew, FileAccess.ReadWrite,
            new NewFileOptions(operation == "compressed-cancel", false, null)))
            file.Write(expected, 0, expected.Length);

        using var disk = new ObservedDevice(image);
        using var fs = new NtfsFileSystem(disk);
        using var handle = fs.OpenFile("sample", FileMode.Open);
        var context = fs.GetFile(fs.GetDirectoryEntry("sample")!.Value.Reference).Context;
        using var source = new CancellationTokenSource();
        var permit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var io = new List<string>();
        int shortBytes = 0;
        disk.Submit = async (write, length, token) =>
        {
            Assert.Equal(source.Token, token);
            var ambient = NtfsTransaction.CurrentFor(context);
            Assert.NotNull(ambient);
            io.Add(write ? "write" : "read");
            await permit.Task.ConfigureAwait(false);
            Assert.Same(ambient, NtfsTransaction.CurrentFor(context));
            token.ThrowIfCancellationRequested();
            if (operation == "short-eof") return shortBytes++ == 0 ? 13 : 0;
            return write ? length : Math.Min(773, length);
        };

        var bytes = Enumerable.Repeat((byte)0xab, count + 2).ToArray();
        handle.Position = offset;
        bool reading = operation != "write" && operation != "clear";
        Task pending = reading ? handle.ReadAsync(bytes, 1, count, source.Token)
            : operation == "clear" ? handle.ClearAsync(count, source.Token).AsTask()
            : handle.WriteAsync(bytes.AsMemory(1, count), source.Token).AsTask();
        Assert.NotEmpty(io);
        Assert.False(pending.IsCompleted);
        Assert.Equal(offset, handle.Position);
        Assert.Null(NtfsTransaction.CurrentFor(context));
        if (operation.Contains("cancel")) source.Cancel();
        permit.SetResult(true);
        if (source.IsCancellationRequested)
            Assert.Equal(source.Token, (await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending)).CancellationToken);
        else if (operation == "short-eof")
        {
            await Assert.ThrowsAsync<EndOfStreamException>(() => pending);
            Assert.Equal(2, shortBytes);
        }
        else
        {
            await pending;
            if (reading)
            {
                Assert.Equal(count, await (Task<int>)pending);
                Assert.Equal(expected.Skip(offset).Take(count), bytes.Skip(1).Take(count));
            }
            else
            {
                Assert.Contains("write", io);
                if (offset % Cluster != 0) Assert.Contains("read", io);
                if (operation == "write") Array.Copy(bytes, 1, expected, offset, count);
                else Array.Clear(expected, offset, count);
            }
        }
        Assert.Equal(pending.Status == TaskStatus.RanToCompletion ? offset + count : offset, handle.Position);
        Assert.Null(NtfsTransaction.CurrentFor(context));
        disk.Submit = null;
        await handle.FlushAsync();
        using var copy = NtfsTestVolume.RemountReadOnly(image);
        Assert.Equal(expected, copy.ReadAllBytes("sample"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task SpecializedClearSurvivesPublication(bool sparse, bool compressed)
    {
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        using var file = fs.OpenFile("sample", FileMode.CreateNew, FileAccess.ReadWrite,
            new NewFileOptions(compressed, false, null));
        if (sparse) fs.SetAttributes("sample", fs.GetAttributes("sample") | FileAttributes.SparseFile);
        int group = compressed ? 16 * Cluster : Cluster;
        var expected = Enumerable.Repeat((byte)81, 2 * group).ToArray();
        await file.WriteAsync(expected, 0, expected.Length);
        var attr = fs.GetFile(fs.GetDirectoryEntry("sample")!.Value.Reference).GetAttribute(AttributeType.Data, null);
        long removed = attr.OffsetToAbsolutePos(0) / Cluster;
        long stored = attr.GetClusters().Sum(r => r.Count);
        file.Position = 0;
        await file.ClearAsync(group, default);
        await file.ClearAsync(1, default);
        Array.Clear(expected, 0, group + 1);
        file.Position = 3 * group + 17;
        await file.ClearAsync(5, default);
        Array.Resize(ref expected, 3 * group + 22);
        Assert.Equal(expected.Length, file.Position);
        await file.FlushAsync();
        using var copy = NtfsTestVolume.RemountReadOnly(image);
        Assert.Equal(expected, copy.ReadAllBytes("sample"));
        var published = copy.GetFile(copy.GetDirectoryEntry("sample")!.Value.Reference).GetAttribute(AttributeType.Data, null);
        Assert.Equal(expected.Length, published.PrimaryRecord.InitializedDataLength);
        if (sparse || compressed)
        {
            Assert.Equal(-1, published.OffsetToAbsolutePos(0));
            Assert.False(copy.IsClusterInUse(removed));
            Assert.Equal(stored - 1, published.GetClusters().Sum(r => r.Count));
        }
    }

    [Fact]
    public async Task SparseRunBoundariesObserveTheInterruptibleToken()
    {
        using var image = new MemoryStream();
        using (var setup = NtfsTestVolume.Format(image))
        using (var data = setup.OpenFile("sample", FileMode.Create))
        {
            setup.SetAttributes("sample", setup.GetAttributes("sample") | FileAttributes.SparseFile);
            data.Write(new byte[Cluster], 0, Cluster);
            data.Position = 2 * Cluster;
            data.WriteByte(17);
        }
        using var disk = new ObservedDevice(image);
        using var fs = new NtfsFileSystem(disk);
        using var file = fs.OpenFile("sample", FileMode.Open);
        using var cancel = new CancellationTokenSource();
        int reads = 0;
        disk.AfterRead = () => { ++reads; cancel.Cancel(); };
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => file.ReadAsync(new byte[3 * Cluster], 0, 3 * Cluster, cancel.Token));
        Assert.Equal(cancel.Token, error.CancellationToken);
        Assert.Equal(1, reads);
        Assert.Equal(0, file.Position);
        disk.AfterRead = null;

        var tokens = new List<CancellationToken>();
        using var caller = new CancellationTokenSource();
        disk.Submit = (write, length, token) =>
        {
            if (write) tokens.Add(token);
            return Task.FromResult(length);
        };
        file.Position = Cluster + 7;
        await file.WriteAsync(new byte[] { 81 }.AsMemory(), caller.Token);
        Assert.Contains(CancellationToken.None, tokens);
        Assert.Contains(caller.Token, tokens);
        tokens.Clear();
        file.Position = Cluster;
        await file.ClearAsync(Cluster, caller.Token);
        // Detaching a whole cluster submits nothing. Its bitmap bit is cleared when the file record is published.
        Assert.Empty(tokens);
        disk.Submit = null;
    }

    [Fact]
    public async Task NamedStreamReadsInitializedBoundaryAndSecondaryExtent()
    {
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        using var file = fs.OpenFile("sample", FileMode.Create);
        fs.SetAttributes("sample", fs.GetAttributes("sample") | FileAttributes.SparseFile);
        var block = Enumerable.Repeat((byte)81, Cluster).ToArray();
        for (int i = 0; i < 620; ++i)
        {
            file.Position = 2L * Cluster * i;
            await file.WriteAsync(block.AsMemory());
        }
        await file.FlushAsync();
        var attr = fs.GetFile(fs.GetDirectoryEntry("sample")!.Value.Reference).GetAttribute(AttributeType.Data, null);
        Assert.True(attr.Records.Count > 1);
        long end = file.Length;
        file.Position = end - 1;
        await file.WriteAsync(new byte[] { 22 }.AsMemory());
        await file.FlushAsync();
        using var named = fs.OpenFile("sample:meta", FileMode.Create);
        named.SetLength(4 * Cluster);
        await named.WriteAsync(block.AsMemory());
        named.Position = Cluster - 1;
        byte[] part = { 12, 12, 12, 12 };
        Assert.Equal(2, await named.ReadAsync(part, 1, 2));
        Assert.Equal(new byte[] { 12, 81, 0, 12 }, part);
        named.Position = 3 * Cluster;
        await named.ClearAsync(17, default);
        await named.FlushAsync();
        using var copy = NtfsTestVolume.RemountReadOnly(image);
        using var late = copy.OpenFile("sample", FileMode.Open, FileAccess.Read);
        late.Position = end - 2;
        Assert.Equal(2, await late.ReadAsync(part, 1, 3));
        Assert.Equal(new byte[] { 12, 81, 22, 12 }, part);
        Assert.Equal(0, await late.ReadAsync(part.AsMemory()));
        var published = copy.GetFile(copy.GetDirectoryEntry("sample")!.Value.Reference).GetAttribute(AttributeType.Data, "meta");
        Assert.Equal(3 * Cluster + 17, published.PrimaryRecord.InitializedDataLength);
    }

    private sealed class ObservedDevice(MemoryStream wrapped) : WrappingMappedStream<MemoryStream>(wrapped, Ownership.None, null)
    {
        internal Action? AfterRead;
        internal Func<bool, int, CancellationToken, Task<int>>? Submit;
        public override async ValueTask<int> ReadAsync(Memory<byte> bytes, CancellationToken token)
        {
            int count = Submit == null ? bytes.Length : await Submit(false, bytes.Length, token).ConfigureAwait(false);
            int read = await base.ReadAsync(bytes[..count], token).ConfigureAwait(false);
            AfterRead?.Invoke();
            return read;
        }
        public override Task<int> ReadAsync(byte[] bytes, int offset, int count, CancellationToken token) =>
            ReadAsync(bytes.AsMemory(offset, count), token).AsTask();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            if (Submit != null) await Submit(true, bytes.Length, token).ConfigureAwait(false);
            await base.WriteAsync(bytes, token).ConfigureAwait(false);
        }
        public override Task WriteAsync(byte[] bytes, int offset, int count, CancellationToken token) =>
            WriteAsync(bytes.AsMemory(offset, count), token).AsTask();
    }
}
