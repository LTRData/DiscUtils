using System;
using System.Collections.Generic;
using System.IO;
using DiscUtils;
using DiscUtils.Core.WindowsSecurity.AccessControl;
using DiscUtils.Ntfs;
using DiscUtils.Streams;
using NtfsFile = DiscUtils.Ntfs.File;

namespace LibraryTests.Ntfs;

public class SecurityDescriptorDumpTest
{
    private const string StorePath = "store";
    private const string Sds = "$SDS";
    private const string Prefix = "  ";
    private const string Banner = Prefix + "SECURITY DESCRIPTORS";

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(1023)]
    [InlineData(1024)]
    [InlineData(1025)]
    public void DumpWithoutEntriesWritesOnlyTheBanner(int length)
    {
        using var image = new SparseMemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        var (file, store) = CreateStore(fs);
        var data = new byte[length];
        data.AsSpan().Fill(0x5a);
        using (var stream = file.OpenStream(AttributeType.Data, Sds, FileAccess.ReadWrite))
        {
            stream.Write(data);
        }

        for (var i = 0; i < 2; i++)
        {
            using var writer = new StringWriter();
            Assert.Null(Record.Exception(() => store.Dump(writer, Prefix)));
            Assert.Equal(Banner + writer.NewLine, writer.ToString());
        }

        Assert.Equal(data, ReadSds(file));
    }

    [Theory]
    [InlineData(1023, false)]
    [InlineData(1023, true)]
    [InlineData(1024, false)]
    [InlineData(1024, true)]
    public void DumpPreservesReadFailureAndClosesItsStream(int length, bool partialRead)
    {
        using var image = new SparseMemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        var (file, store) = CreateStore(fs);
        using (var stream = file.OpenStream(AttributeType.Data, Sds, FileAccess.ReadWrite))
        {
            stream.Write(new byte[length]);
        }

        var before = ReadSds(file);
        var readError = new IOException("injected SDS read failure");
        var selected = new ObservedStream(before, readError, partialRead);

        const int tag = 0x125725;
        fs.SetReparsePoint(StorePath, new ReparsePoint(tag, []));
        Assert.True(NtfsFileSystem.ReparsePlugins.TryAdd(tag, (_, _, attr, access, _, _) =>
        {
            Assert.Equal(Sds, attr.Name);
            Assert.Equal(FileAccess.Read, access);
            return selected;
        }));
        try
        {
            using var writer = new StringWriter();
            var error = Record.Exception(() => store.Dump(writer, Prefix));
            Assert.Equal(partialRead ? 2 : 1, selected.ReadCalls);
            Assert.Equal(1, selected.Disposals);
            Assert.Equal(Banner + writer.NewLine, writer.ToString());
            writer.Write("still open");
            Assert.Same(readError, error);
        }
        finally
        {
            NtfsFileSystem.ReparsePlugins.TryRemove(tag, out _);
        }

        using var retry = new StringWriter();
        store.Dump(retry, Prefix);
        Assert.Equal(Banner + retry.NewLine, retry.ToString());
        Assert.Equal(before, ReadSds(file));
    }

    [Fact]
    public void DumpWritesRecordsInIdOrderAndCanRetryAfterWriterFailure()
    {
        using var image = new SparseMemoryStream();
        using var fs = NtfsTestVolume.Format(image);
        var (file, store) = CreateStore(fs);
        Assert.Equal(256u, store.AddDescriptor(new RawSecurityDescriptor("O:BAG:SY")));
        Assert.Equal(257u, store.AddDescriptor(new RawSecurityDescriptor("O:SYG:SY")));
        var before = ReadSds(file);
        var writeError = new IOException("injected diagnostic writer failure");

        const int tag = 0x125726;
        fs.SetReparsePoint(StorePath, new ReparsePoint(tag, []));
        var opened = new List<ObservedStream>();
        Assert.True(NtfsFileSystem.ReparsePlugins.TryAdd(tag, (_, _, attr, access, _, _) =>
        {
            Assert.Equal(Sds, attr.Name);
            Assert.Equal(FileAccess.Read, access);
            var stream = new ObservedStream(before);
            opened.Add(stream);
            return stream;
        }));
        try
        {
            using var writer = new FailingWriter(writeError);
            Assert.Same(writeError, Assert.Throws<IOException>(() => store.Dump(writer, Prefix)));
            Assert.Equal(1, Assert.Single(opened).Disposals);
            Assert.StartsWith(Banner + writer.NewLine + Prefix + "  SECURITY DESCRIPTOR RECORD", writer.ToString());
            writer.Write("still open");

            using var retry = new StringWriter();
            store.Dump(retry, Prefix);
            // Hashes are calculated from the two self-relative descriptor byte sequences.
            // Their SID lengths give record sizes of 68 and 64 bytes including the SDS header.
            // Hashes descend across these two records, whereas the diagnostic order follows IDs.
            string[] lines =
            [
                Banner,
                Prefix + "  SECURITY DESCRIPTOR RECORD",
                Prefix + "           Hash: 1342866139",
                Prefix + "             Id: 256",
                Prefix + "    File Offset: 0",
                Prefix + "           Size: 68",
                Prefix + "          Value: O:BAG:SY",
                Prefix + "  SECURITY DESCRIPTOR RECORD",
                Prefix + "           Hash: 1216406691",
                Prefix + "             Id: 257",
                Prefix + "    File Offset: 80",
                Prefix + "           Size: 64",
                Prefix + "          Value: O:SYG:SY",
                ""
            ];
            Assert.Equal(string.Join(retry.NewLine, lines), retry.ToString());
            Assert.Collection(opened, stream => Assert.Equal(1, stream.Disposals),
                stream => Assert.Equal(1, stream.Disposals));
        }
        finally
        {
            NtfsFileSystem.ReparsePlugins.TryRemove(tag, out _);
        }

        Assert.Equal(before, ReadSds(file));
    }

    private static (NtfsFile File, SecurityDescriptors Store) CreateStore(NtfsFileSystem fs)
    {
        fs.WriteAllBytes(StorePath, []);
        var file = fs.GetFile(fs.GetDirectoryEntry(StorePath)!.Value.Reference);
        return (file, SecurityDescriptors.Initialize(file));
    }

    private static byte[] ReadSds(NtfsFile file)
    {
        using var stream = file.OpenStream(AttributeType.Data, Sds, FileAccess.Read);
        return stream.ReadExactly((int)stream.Length);
    }

    // The test reparse handler supplies a read-only view of the real SDS bytes so the
    // normal File.OpenStream path owns the view and the test can observe its disposal.
    private sealed class ObservedStream(byte[] data, IOException? error = null, bool partialRead = false)
        : WrappingMappedStream<MemoryStream>(new MemoryStream(data, writable: false), Ownership.Dispose, null)
    {
        public int ReadCalls { get; private set; }

        public int Disposals { get; private set; }

        public override int Read(Span<byte> buffer)
        {
            ReadCalls++;
            if (error is null)
            {
                return base.Read(buffer);
            }

            if (partialRead && ReadCalls == 1)
            {
                return base.Read(buffer[..1]);
            }

            throw error;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Disposals++;
            }

            base.Dispose(disposing);
        }
    }

    private sealed class FailingWriter(IOException error) : StringWriter
    {
        public override void WriteLine(string? value)
        {
            if (value == Prefix + "          Value: O:BAG:SY")
            {
                throw error;
            }

            base.WriteLine(value);
        }
    }
}
