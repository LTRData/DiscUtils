using System;
using System.IO;
using DiscUtils.Nfs;
using DiscUtils.Streams;

namespace LibraryTests.Nfs;

public class Nfs3FileStreamTest
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LogicalExtentTracksEofAndSubsequentWrite(bool useSpan)
    {
        using var client = new Nfs3Client(new ScriptedClient(), "/");
        using var file = new Nfs3FileStream(client, client.RootHandle, FileAccess.ReadWrite);
        var original = file.Extents;
        var buffer = new byte[8];
        var read = useSpan ? file.Read(buffer.AsSpan()) : file.Read(buffer, 0, buffer.Length);
        Assert.Equal(2, read);
        Assert.Equal(2, file.Position);
        Assert.Equal(new StreamExtent(0, 8), Assert.Single(original));
        Assert.Equal(new StreamExtent(0, 2), Assert.Single(file.Extents));
        Assert.Empty(file.GetExtentsInRange(2, 1));

        if (useSpan)
        {
            file.Write(buffer.AsSpan(0, read));
        }
        else
        {
            file.Write(buffer, 0, read);
        }
        Assert.Equal(4, file.Position);
        Assert.Equal(new StreamExtent(0, 4), Assert.Single(file.Extents));
        Assert.Equal(new StreamExtent(1, 3), Assert.Single(file.GetExtentsInRange(1, 8)));
    }

    // Serve mount, filesystem info, short EOF read and write through the real NFS client.
    private sealed class ScriptedClient : IRpcClient, IRpcTransport
    {
        private uint _transaction;

        public RpcCredentials Credentials { get; } = new RpcNullCredentials();

        public IRpcTransport GetTransport(int program, int version) => this;

        public uint NextTransactionId() => ++_transaction;

        public byte[] SendAndReceive(byte[] message)
        {
            Nfs3CallResult result = _transaction switch
            {
                1 => new Nfs3MountResult { FileHandle = new Nfs3FileHandle { Value = [1] }, AuthFlavours = [] },
                2 => new Nfs3FileSystemInfoResult
                {
                    PostOpAttributes = new Nfs3FileAttributes
                    {
                        Size = 8,
                        AccessTime = new Nfs3FileTime(0, 0),
                        ModifyTime = new Nfs3FileTime(0, 0),
                        ChangeTime = new Nfs3FileTime(0, 0)
                    },
                    FileSystemInfo = new Nfs3FileSystemInfo
                    {
                        ReadMaxBytes = 8,
                        WriteMaxBytes = 8,
                        TimePrecision = Nfs3FileTime.Precision
                    }
                },
                3 => new Nfs3ReadResult { Count = 2, Data = [7, 8], Eof = true },
                4 => new Nfs3WriteResult { Count = 2, CacheConsistency = new Nfs3WeakCacheConsistency() },
                _ => throw new InvalidOperationException("Unexpected RPC")
            };
            using var reply = new MemoryStream();
            var writer = new XdrDataWriter(reply);
            RpcMessageHeader.Accepted(_transaction).Write(writer);
            result.Write(writer);
            return reply.ToArray();
        }

        public void Send(byte[] message) => throw new NotSupportedException();

        public byte[] Receive() => throw new NotSupportedException();

        public void Dispose() { }
    }
}
