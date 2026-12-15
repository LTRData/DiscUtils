using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DiscUtils;
using DiscUtils.Partitions;
using DiscUtils.Raw;
using DiscUtils.StorageSpaces;
using DiscUtils.Streams;

namespace LibraryTests.StorageSpaces;

/// <summary>
///     Members of a dataset pool damaged in memory: each member is read through a <see cref="CorruptingStream" /> that inverts chosen byte
///     ranges on read, so the fixture files are never written. A member whose drive header is damaged is no longer a member; a member whose
///     copy of the pool store is damaged leaves the other copies; damage on every header leaves no pool, and discovery does not fail.
/// </summary>
public class SpacesDamagedMemberTest
{
    [SpacesFact("win2025-mirror2")]
    public void OneMemberWithADamagedHeader_IsMissing()
    {
        using var fixture = SpacesFixture.Open("win2025-mirror2");
        var disks = Damaged(fixture, member => member == 0 ? [(0L, 64)] : []);

        try
        {
            var pool = StorageSpacesPool.Open(disks);
            Assert.Equal(1, pool.MissingDriveCount);
            var space = fixture.Spaces.Single();
            var publicSpace = SpacesTestSupport.Find(pool, space);
            Assert.Equal(space.ExpectedStatus([fixture.MemberUniqueId(0)]), publicSpace.Status);
            using var disk = publicSpace.OpenDisk();
            SpacesTestSupport.CheckSamples(disk.Content, space);
        }
        finally
        {
            Dispose(disks);
        }
    }

    [SpacesFact("win2025-parity")]
    public void DamagedStoreCopies_PoolOpensFromAnyOneIntactCopy()
    {
        using var fixture = SpacesFixture.Open("win2025-parity");

        // The store copy starts 4 KiB into the Spaces partition; damage its first 64 KiB. With every copy damaged the pool must not open,
        // which shows the range is what the reader loads.
        var store = new[] { (0x1000L, 64 << 10) };
        var all = Damaged(fixture, _ => store);

        try
        {
            Assert.Throws<InvalidDataException>(() => StorageSpacesPool.Open(all));
        }
        finally
        {
            Dispose(all);
        }

        // With all copies but one damaged, the pool opens from that one, whichever member holds it.
        for (var survivor = 0; survivor < fixture.MemberCount; survivor++)
        {
            var disks = Damaged(fixture, member => member == survivor ? [] : store);

            try
            {
                var pool = StorageSpacesPool.Open(disks);
                Assert.Equal(0, pool.MissingDriveCount);

                foreach (var space in fixture.Spaces)
                {
                    using var disk = SpacesTestSupport.Find(pool, space).OpenDisk();
                    SpacesTestSupport.CheckSamples(disk.Content, space, 8);
                }
            }
            finally
            {
                Dispose(disks);
            }
        }
    }

    [SpacesFact("win2025-parity")]
    public void EveryHeaderDamaged_NoPoolAndDiscoveryDoesNotFail()
    {
        using var fixture = SpacesFixture.Open("win2025-parity");
        var disks = Damaged(fixture, _ => [(0L, 512)]);

        try
        {
            SpacesTestSupport.Register();
            var manager = new VolumeManager();

            foreach (var disk in disks)
            {
                manager.AddDisk(disk);
            }

            Assert.DoesNotContain(manager.GetLogicalVolumes(), v => v.TypeAsString?.StartsWith("Storage Spaces", StringComparison.Ordinal) == true);
            Assert.Empty(StorageSpacesPool.OpenAll(disks));
            Assert.Throws<InvalidDataException>(() => StorageSpacesPool.Open(disks));
        }
        finally
        {
            Dispose(disks);
        }
    }

    /// <summary>
    ///     The members of <paramref name="fixture" /> as raw disks over corrupting views; <paramref name="ranges" /> gives, per member index,
    ///     the ranges to damage relative to the start of its Spaces partition.
    /// </summary>
    internal static List<VirtualDisk> Damaged(SpacesFixture fixture, Func<int, (long Offset, int Length)[]> ranges)
    {
        var disks = new List<VirtualDisk>();

        for (var i = 0; i < fixture.Disks.Count; i++)
        {
            var member = fixture.Disks[i];
            var partition = member.Partitions!.Partitions.First(p => p is GuidPartitionInfo { GuidType: var t } && t == GuidPartitionTypes.WindowsStorageSpaces);
            var start = partition.FirstSector * member.SectorSize;
            var damage = ranges(i).Select(r => (start + r.Offset, r.Length)).ToArray();
            disks.Add(new Disk(SparseStream.FromStream(new CorruptingStream(member.Content, damage), Ownership.Dispose), Ownership.Dispose, member.Geometry));
        }

        return disks;
    }

    internal static void Dispose(List<VirtualDisk> disks)
    {
        foreach (var disk in disks)
        {
            disk.Dispose();
        }
    }

    /// <summary>A read-only view of a stream that inverts every byte of the given ranges as it reads them.</summary>
    private sealed class CorruptingStream : Stream
    {
        private readonly Stream _inner;
        private readonly (long Offset, int Length)[] _ranges;

        public CorruptingStream(Stream inner, (long Offset, int Length)[] ranges)
        {
            _inner = inner;
            _ranges = ranges;
        }

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => _inner.Length;

        public override long Position { get; set; }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            _inner.Position = Position;
            var read = _inner.Read(buffer, offset, count);

            foreach (var (start, length) in _ranges)
            {
                var from = Math.Max(start, Position);
                var to = Math.Min(start + length, Position + read);

                for (var at = from; at < to; at++)
                {
                    buffer[offset + (int)(at - Position)] ^= 0xFF;
                }
            }

            Position += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => Position + offset,
                _ => Length + offset
            };

            return Position;
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}