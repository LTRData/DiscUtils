using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.Partitions;
using DiscUtils.Raw;
using DiscUtils.Streams;
using static LibraryTests.StorageSpaces.SpacesTestSupport;

namespace LibraryTests.StorageSpaces;

/// <summary>
/// Small, sparse member images with a version 1 store. Each has a real GPT, drive header, metadata copy
/// and data area. The space is either a two-way mirror or two data columns plus one XOR parity column.
/// All offsets in the records are in 256 MiB units. No Windows fixtures or platform-specific APIs are needed.
/// </summary>
internal sealed class SyntheticPool : IDisposable
{
    internal const long Unit = 256L << 20;
    private const long Partition = 1L << 20;
    internal const long Store = Partition + 4096;
    internal const long Data = Partition + 8192 + 4096;

    private readonly Guid _pool = Guid.NewGuid();
    private readonly Guid _space = Guid.NewGuid();
    private readonly Guid[] _drives;

    public SyntheticPool(bool thin = false, bool parity = false, bool omitFirst = false, bool gap = false,
        byte sectorShift = 12, byte interleaveShift = 18, byte? copies = null, bool olderSecondCopy = false, bool dirtyRegionChild = false)
    {
        Register();
        _drives = Enumerable.Range(0, parity ? 3 : 2).Select(_ => Guid.NewGuid()).ToArray();
        Members = _drives.Select(_ => new Member()).ToArray();
        Disks = new VirtualDisk[Members.Length];

        // SDBC store header followed by 64-byte SDBB blocks. Each record starts with its type, version,
        // flags, body length and a length-prefixed integer record id. A zero integer needs only the length byte.
        var store = new byte[4096];
        var next = 8;
        void Record(byte id, byte type, byte[] body)
        {
            byte[] record = [type, 1, 0, 0, 0, 0, 0, (byte)(body.Length + 2), 1, id, .. body];
            var count = (record.Length + 47) / 48;
            for (var i = 0; i < count; i++)
            {
                var block = store.AsSpan(64 * next, 64);
                "SDBB"u8.CopyTo(block);
                BinaryPrimitives.WriteUInt32BigEndian(block[4..], (uint)next++);
                BinaryPrimitives.WriteUInt32BigEndian(block[8..], id);
                BinaryPrimitives.WriteUInt16BigEndian(block[12..], (ushort)i);
                BinaryPrimitives.WriteUInt16BigEndian(block[14..], (ushort)count);
                record.AsSpan(i * 48, Math.Min(48, record.Length - (i * 48))).CopyTo(block[16..]);
            }
        }

        // Pool with 4K physical sectors and three layout templates, then DRIVE records with two units of data.
        Record(1, 1, [0, .. RfcBytes(_pool), 0, 0, 0, 0, 0, 0, 0, sectorShift, 12, 80, 2, 1, 2, 0, 0,
            1, 1, 1, 1, 1, 18, 2, 1, 2, 1, 2, 18, 3, 1, 1, 1, 3, 18]);
        for (var i = 0; i < _drives.Length; i++)
        {
            Record((byte)(i + 2), 2, [0, .. RfcBytes(_drives[i]), 0, 0, 0, 0, 0, 0, 1, 1, 2]);
        }

        // SPACE 9 has no config slot. A gap places a second mirror slab at logical unit 2, physical unit 1.
        var units = (byte)(parity ? 2 : gap ? 3 : 1);
        Record(9, 3, [0, .. RfcBytes(_space), 0, 0, 0, 0, 0, 0, 2, 1, units, 4, 255, 255, 255, 255,
            (byte)(thin ? 1 : 2), 0, 0, (byte)(parity ? 3 : 2), 1, copies ?? (byte)(parity ? 1 : 2),
            1, (byte)_drives.Length, interleaveShift, 0, 0, 0]);

        if (dirtyRegionChild)
        {
            // An empty dirty-region child of space 9. There is no valid table header in this space.
            Record(10, 3, [0, .. RfcBytes(Guid.NewGuid()), 0, 0, 0, 0, 0, 0, 6, 1, 1, 4, 255, 255, 255, 255,
                1, 0, 0, 1, 1, 1, 1, 1, 18, 0, 0, 1, 9]);
        }

        if (!omitFirst)
        {
            Record(5, 4, [0, 1, 1, 1, 9, 0, 0, 1, 2, 0]);
        }

        if (parity || !omitFirst)
        {
            Record(6, 4, [0, 1, 1, 1, 9, 0, 1, 1, 1, 3, 0]);
        }

        if (parity)
        {
            Record(7, 4, [0, 1, 1, 1, 9, 0, 1, 2, 1, 4, 0]);
        }
        else if (gap)
        {
            Record(7, 4, [0, 1, 1, 1, 9, 1, 2, 0, 1, 2, 1, 1]);
            Record(8, 4, [0, 1, 1, 1, 9, 1, 2, 1, 1, 1, 3, 1, 1]);
        }

        var storeHeader = new byte[512];
        "SDBC    "u8.CopyTo(storeHeader);
        storeHeader[9] = 1;
        storeHeader[10] = 2;
        RfcBytes(_pool).CopyTo(storeHeader, 16);
        storeHeader[35] = storeHeader[39] = 64;
        storeHeader[43] = (byte)next;
        storeHeader[49] = 1;

        for (var i = 0; i < Members.Length; i++)
        {
            var member = Members[i];
            var disk = Disk.Initialize(member, Ownership.Dispose, 600L << 20, Geometry.FromCapacity(600L << 20, 512));
            Disks[i] = disk;
            GuidPartitionTable.Initialize(disk).Create(2048, 1100000, GuidPartitionTypes.WindowsStorageSpaces, 0, "spaces");

            var header = new byte[512];
            "SPACEDB "u8.CopyTo(header);
            header[9] = 3;
            header[10] = 2;
            RfcBytes(_pool).CopyTo(header, 32);
            RfcBytes(_drives[i]).CopyTo(header, 48);
            header[65] = 1;
            SpacesDriveHeaderTest.Seal(header);
            member.Position = Partition;
            member.Write(header, 0, header.Length);
            storeHeader[63] = (byte)(olderSecondCopy && i == 1 ? 1 : 2);
            SpacesDriveHeaderTest.Seal(storeHeader).CopyTo(store, 0);
            member.Position = Store;
            member.Write(store, 0, store.Length);

            // The first parity row has independent non-zero markers A=5A, B=33 and P=69.
            member.Position = Data;
            member.WriteByte((byte)(!parity || i == 0 ? 0x5A : i == 1 ? 0x33 : 0x69));
            member.Position = Data + Unit;
            member.WriteByte(0xA5);
        }
    }

    public Member[] Members { get; }
    public VirtualDisk[] Disks { get; }

    public VolumeManager Manager()
    {
        var manager = new VolumeManager();
        foreach (var disk in Disks)
        {
            manager.AddDisk(disk);
        }

        return manager;
    }

    public void Dispose()
    {
        foreach (var disk in Disks)
        {
            disk.Dispose();
        }
    }

    /// <summary>Counts record-block and content reads and can fail a selected read without changing the image.</summary>
    internal sealed class Member() : WrappingStream(new SparseMemoryStream(), Ownership.Dispose)
    {
        public long? FailAt { get; set; }
        public int StoreReads { get; private set; }
        public int DataReads { get; private set; }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (Position == Store + 512)
            {
                StoreReads++;
            }
            else if (Position >= Data && Position < Data + (2 * Unit))
            {
                DataReads++;
            }

            if (FailAt is long at && Position <= at && at - Position < buffer.Length)
            {
                throw new IOException("Injected member read failure.");
            }

            return base.Read(buffer);
        }
    }
}
