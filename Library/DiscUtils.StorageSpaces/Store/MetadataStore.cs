using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using DiscUtils.StorageSpaces.Disks;
using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Records.Internal;
using DiscUtils.Streams;

namespace DiscUtils.StorageSpaces.Store;

/// <summary>
///     One loaded copy of a metadata store: its header and its records, after the record filtering Windows applies when it loads the
///     store.
/// </summary>
internal sealed class MetadataStore
{
    private const int BlockHeaderSize = 16;
    private const int BlockDataSize = 48;
    private const int ChunkSize = 0x10000;

    private MetadataStore(StoreHeader header, IReadOnlyList<StoreRecord> records)
    {
        Header = header;
        Records = records;
    }

    private static ReadOnlySpan<byte> BlockSignature => "SDBB"u8;

    /// <summary>The store header.</summary>
    public StoreHeader Header { get; }

    /// <summary>The records Windows keeps, in block order of their first fragment.</summary>
    public IReadOnlyList<StoreRecord> Records { get; }

    /// <summary>Reads only the header of the store at <paramref name="offset" /> of <paramref name="source" />.</summary>
    public static bool TryReadHeader(Stream source, long offset, [NotNullWhen(true)] out StoreHeader? header)
    {
        Span<byte> buffer = stackalloc byte[DriveHeader.Size];
        source.Position = offset;
        source.ReadExactly(buffer);
        return StoreHeader.TryParse(buffer, out header);
    }

    /// <summary>
    ///     Loads the store at <paramref name="offset" /> of <paramref name="source" />: the header, then blocks 8 up to blocks-in-use in chunks of
    ///     at most 64 KiB. Fragments are joined by record id, wherever their blocks are. Fails on a block whose own index is wrong, a duplicate
    ///     or out-of-range fragment, a fragment count that does not match the body length, a record left incomplete, a record version above the
    ///     type's maximum or 0, or a header that changed while reading (Windows' re-read check).
    /// </summary>
    public static bool TryLoad(Stream source, long offset, Guid expectedId, [NotNullWhen(true)] out MetadataStore? store)
    {
        store = null;

        if (!TryReadHeader(source, offset, out var header) || header.Id != expectedId || header.Status is StoreStatus.Invalid or StoreStatus.Resyncing)
        {
            return false;
        }

        // Fragments of a record need not be in consecutive blocks: Windows 8.1 to 2012 R2 stores interleave them (fragment 1 of record 20 after
        // records 21-23). They are put together by the record id each block carries; records keep the block order of their fragment 0.
        var slots = new List<StoreRecord?>();
        var pending = new Dictionary<uint, PendingRecord>();
        var buffer = new byte[ChunkSize];

        for (var block = StoreHeader.HeaderBlocks; block < header.BlocksInUse;)
        {
            var count = (int)Math.Min(header.BlocksInUse - block, ChunkSize / StoreHeader.RequiredBlockSize);
            var chunk = buffer.AsSpan(0, count * (int)StoreHeader.RequiredBlockSize);
            source.Position = offset + ((long)block * StoreHeader.RequiredBlockSize);
            source.ReadExactly(chunk);

            for (var i = 0; i < count; i++, block++)
            {
                var b = chunk.Slice(i * (int)StoreHeader.RequiredBlockSize, (int)StoreHeader.RequiredBlockSize);

                if (!b.StartsWith(BlockSignature) || BinaryPrimitives.ReadUInt32BigEndian(b[4..]) != block)
                {
                    return false;
                }

                var id = BinaryPrimitives.ReadUInt32BigEndian(b[8..]);

                if (id == 0)
                {
                    continue;
                }

                var fragment = BinaryPrimitives.ReadUInt16BigEndian(b[12..]);
                var fragments = BinaryPrimitives.ReadUInt16BigEndian(b[14..]);
                var data = b[BlockHeaderSize..];
                PendingRecord? record;

                if (fragment == 0)
                {
                    var bodyLength = BinaryPrimitives.ReadUInt16BigEndian(data[6..]);
                    var type = data[0];
                    var version = data[1];

                    if (pending.ContainsKey(id) || fragments != (bodyLength + StoreRecord.HeaderSize + BlockDataSize - 1) / BlockDataSize
                                                || type == 0 || type >= RecordFieldTables.MaxRecordVersion.Length
                                                || version == 0 || version > RecordFieldTables.MaxRecordVersion[type])
                    {
                        return false;
                    }

                    record = new PendingRecord(slots.Count, data[..StoreRecord.HeaderSize].ToArray(), new byte[bodyLength], fragments);
                    pending.Add(id, record);
                    slots.Add(null);
                }
                else if (!pending.TryGetValue(id, out record) || fragment >= record.Fragments || fragments != record.Fragments
                         || record.Received[fragment])
                {
                    return false;
                }

                // Fragment 0 carries 40 body bytes after the header; fragment i carries 48 at body offset i * 48 - 8.
                var bodyOffset = fragment == 0 ? 0 : (fragment * BlockDataSize) - StoreRecord.HeaderSize;
                var from = fragment == 0 ? data[StoreRecord.HeaderSize..] : data;
                from[..Math.Min(from.Length, record.Body.Length - bodyOffset)].CopyTo(record.Body.AsSpan(bodyOffset));
                record.Received[fragment] = true;

                if (++record.Count == record.Fragments)
                {
                    pending.Remove(id);
                    var complete = new StoreRecord(id, record.Header, record.Body);
                    var committed = header.Status == StoreStatus.CommitDone;
                    var keep = complete.Flags.HasFlag(RecordFlags.Committing) ? committed : !(committed && complete.Flags.HasFlag(RecordFlags.Superseded));
                    slots[record.Slot] = keep ? complete : null;
                }
            }
        }

        if (pending.Count != 0 || !TryReadHeader(source, offset, out var again) || again.Id != header.Id || again.Status != header.Status
            || again.SequenceA != header.SequenceA || again.SequenceB != header.SequenceB)
        {
            return false;
        }

        store = new MetadataStore(header, [.. slots.OfType<StoreRecord>()]);
        return true;
    }

    /// <summary>A record whose fragments are still being collected.</summary>
    private sealed class PendingRecord(int slot, byte[] header, byte[] body, ushort fragments)
    {
        public int Slot { get; } = slot;
        public byte[] Header { get; } = header;
        public byte[] Body { get; } = body;
        public ushort Fragments { get; } = fragments;
        public bool[] Received { get; } = new bool[fragments];
        public int Count { get; set; }
    }
}