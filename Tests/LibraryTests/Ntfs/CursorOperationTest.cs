using System;
using System.IO;
using DiscUtils;
using DiscUtils.Ntfs;
using DiscUtils.Streams;

namespace LibraryTests.Ntfs;

public class CursorOperationTest
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CursorPreservesCallerAndFile(bool reparse)
    {
        const int tag = 0x125721;
        using var image = new MemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        fs.WriteAllBytes("file", [4, 5, 6]);
        var mount = fs.GetFile(fs.GetDirectoryEntry("file")!.Value.Reference).Context;
        var other = new NtfsContext();
        int calls = 0;
        void Observe()
        {
            Assert.NotNull(NtfsTransaction.CurrentFor(mount));
            Assert.Null(NtfsTransaction.CurrentFor(other));
            calls++;
        }

        if (reparse)
        {
            fs.SetReparsePoint("file", new ReparsePoint(tag, []));
            Assert.True(NtfsFileSystem.ReparsePlugins.TryAdd(tag, (_, _, attr, access, _, _) =>
                new ObservedCursor(attr.Open(access), Observe)));
        }
        try
        {
            using var handle = fs.OpenFile("file", FileMode.Open, FileAccess.Read);
            using var foreign = NtfsTransaction.Begin(other);
            var caller = NtfsTransaction.CurrentFor(other);
            var original = image.ToArray();
            handle.Position = 1;
            Assert.Equal(5, handle.ReadByte());
            Assert.Equal(1, handle.Seek(-1, SeekOrigin.Current));
            Assert.Equal(2, handle.Seek(-1, SeekOrigin.End));
            Span<byte> data = stackalloc byte[3];
            Assert.Equal(1, handle.Read(data));
            Assert.Equal(6, data[0]);
            Assert.Equal(0, handle.Read(data));
            Assert.Throws<IOException>(() => handle.Seek(-1, SeekOrigin.Begin));
            Assert.Equal(3, handle.Position);
            Assert.Equal(reparse ? 4 : 0, calls);
            Assert.Same(caller, NtfsTransaction.CurrentFor(other));
            Assert.Null(NtfsTransaction.CurrentFor(mount));
            Assert.True(original.AsSpan().SequenceEqual(image.ToArray()));
        }
        finally
        {
            if (reparse)
                NtfsFileSystem.ReparsePlugins.TryRemove(tag, out _);
        }
    }

    private sealed class ObservedCursor(SparseStream data, Action observe)
        : WrappingMappedStream<SparseStream>(data, Ownership.Dispose, null)
    {
        public override long Position
        {
            get => base.Position;
            set { observe(); base.Position = value; }
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            observe();
            return base.Seek(offset, origin);
        }
    }
}
