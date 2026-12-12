using System.Diagnostics.CodeAnalysis;
using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Layout;
using DiscUtils.StorageSpaces.Layout.Internal;
using DiscUtils.StorageSpaces.Overlays;
using DiscUtils.StorageSpaces.Records;
using DiscUtils.StorageSpaces.Store;
#if !NET8_0_OR_GREATER
using DiscUtils.Streams;
#endif

namespace DiscUtils.StorageSpaces;

/// <summary>
///     A space read as Windows' read stack reads it (§11): its extents (simple and mirror from the first readable copy; parity data
///     columns, rebuilt from the other columns when no copy is readable), then the journal (logged writes newer than home), then the valid-data
///     table (invalid ranges read as zeros), then the write-back cache (dirty sectors from the cache). Slabs without extents (thin holes) read
///     as zeros.
/// </summary>
internal sealed class SpaceStream : Stream
{
    private readonly ILogger _logger;
    private readonly int _onlyCopy;
    private readonly StoragePool _pool;
    private readonly ColumnReader _readColumn;
    private readonly StripeReconstructor _reconstructor;
    private long _position;

    /// <param name="pool">The pool.</param>
    /// <param name="space">The space.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="config">The space's config store (column states), if it loaded.</param>
    /// <param name="onlyCopy">Read only this copy (the per-drive copies of the config space), or -1 for the first readable one.</param>
    internal SpaceStream(StoragePool pool, SpaceRecord space, ILogger logger, SpaceConfig? config, int onlyCopy)
    {
        _pool = pool;
        _logger = logger;
        _onlyCopy = onlyCopy;
        Record = space;
        Config = config;
        Layout = new SpaceMap(space, pool.Pool, pool.Extents, pool.Tiers);
        _reconstructor = new StripeReconstructor(Layout, pool.Pool.Layout.LogicalSectorSize);
        _readColumn = (slab, column, offset, destination) => TryReadColumn(column, slab, offset, destination, out _);

        if (config is not null)
        {
            foreach (var c in config.Columns)
            {
                var (slab, copy) = (ColumnRecord.SlabOffset(c.Layout), ColumnRecord.Copy(c.Layout));
                Log.ColumnUnhealthy(logger, space.Layout.Name, c.Layout.Column, copy, slab, config.StateOf(slab, c.Layout.Column, copy), c.Layout.Reason);
            }
        }
    }

    /// <summary>The space record.</summary>
    public SpaceRecord Record { get; }

    /// <summary>The space's config store, when it loaded; without it every copy with a present, non-stale extent is read.</summary>
    public SpaceConfig? Config { get; }

    /// <summary>The space's layout.</summary>
    public SpaceMap Layout { get; }

    /// <summary>The valid-data table of the space's VDT child, when it has one and it loaded.</summary>
    internal ValidDataTable? ValidData { get; init; }

    /// <summary>The write-back cache of the space's cache-lines child, when it has one and it loaded.</summary>
    internal WriteBackCache? Cache { get; init; }

    /// <summary>The cache-lines child that <see cref="Cache" /> reads its lines from, when the cache loaded.</summary>
    internal SpaceStream? CacheSource { get; init; }

    /// <summary>The journal replayed over the home data (log child), when the space has one and it loaded.</summary>
    internal JournalOverlay? Journal { get; set; }

    /// <summary>The log child (usage 5, or the legacy 3) that <see cref="Journal" /> reads its records from, when the journal loaded.</summary>
    internal SpaceStream? JournalSource { get; set; }

    /// <summary>The slabs the dirty-region table lists (their mirror copies or parity may disagree); not applied to reads.</summary>
    internal DirtyRegionTable? DirtyRegions { get; init; }

    /// <summary>Column reads served by parity reconstruction since the stream was opened.</summary>
    public long ReconstructedReads { get; private set; }

    /// <inheritdoc />
    public override bool CanRead => true;

    /// <inheritdoc />
    public override bool CanSeek => true;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    public override long Length => (long)SpaceRecord.ProvisionedCapacity(Record.Layout);

    /// <inheritdoc />
    public override long Position
    {
        get => _position;
        set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    /// <summary>Reads <paramref name="buffer" />.Length bytes at <paramref name="offset" /> (clipped at the end of the space).</summary>
    public int ReadAt(ulong offset, Span<byte> buffer)
    {
        var length = (ulong)Length;

        if (offset >= length)
        {
            return 0;
        }

        var total = (int)Math.Min((ulong)buffer.Length, length - offset);
        var done = 0;

        while (done < total)
        {
            var (column, columnOffset, contiguous, slabStart) = Layout.Map(offset + (ulong)done);
            var piece = buffer.Slice(done, (int)Math.Min(contiguous, (ulong)(total - done)));
            ReadColumn(column, slabStart, columnOffset, piece);
            done += piece.Length;
        }

        // Bottom up through the read stack (§11): journal over home, then the valid-data table, then the write-back cache.
        var read = buffer[..total];
        Journal?.Apply(offset, read);
        ValidData?.ZeroInvalid(offset, read);
        Cache?.Apply(offset, read);
        return total;
    }

    private void ReadColumn(uint column, ulong slabStart, ulong columnOffset, Span<byte> piece)
    {
        if (TryReadColumn(column, slabStart, columnOffset, piece, out var hole))
        {
            return;
        }

        if (hole)
        {
            piece.Clear();
            return;
        }

        if (Layout.GeometryAt(slabStart).Resiliency == ResiliencyType.Parity
            && _reconstructor.TryReconstruct(slabStart, column, columnOffset, _readColumn, piece))
        {
            ReconstructedReads++;
            return;
        }

        throw new IOException($"Space {Record.Layout.Name}: no readable copy of column {column} at slab {slabStart}.");
    }

    /// <summary>
    ///     Reads a physical column of a slab from its first readable copy. False when no copy is readable; <paramref name="hole" /> then says
    ///     whether no copy has an extent at all (a thin-provisioning hole, which reads as zeros).
    /// </summary>
    private bool TryReadColumn(uint column, ulong slabStart, ulong columnOffset, Span<byte> piece, out bool hole)
    {
        var copies = Layout.GeometryAt(slabStart).Copies;
        var holes = 0;

        // Windows' readability test of a copy, without in-flight state: the copy is Active (no COLUMN record), its extent is not stale and its drive is
        // present. The first such copy is read.
        for (uint copy = 0; copy < copies; copy++)
        {
            if (!Layout.TryGetExtent(column, copy, slabStart, out var extent, out var offsetInExtent))
            {
                holes++;
                continue;
            }

            if (!IsCopyReadable(extent, column, copy, slabStart, out var drive))
            {
                continue;
            }

            // The extent offset is in the drive's data area; it reaches the disk through the drive's regions, and a piece may cross from
            // one region into the next.
            var dataOffset = checked((extent.Layout.PhysicalOffset * Layout.ExtentUnit) + offsetInExtent + columnOffset);

            if (!TryReadDataArea(drive, dataOffset, piece))
            {
                continue;
            }

            hole = false;
            return true;
        }

        hole = holes == copies;
        return false;
    }

    /// <summary>
    ///     Windows' readability test of a copy, without in-flight state, for a copy whose extent holds the slab: the copy is the one this stream reads
    ///     (when it reads only one), its extent is not stale, its column is <see cref="ColumnState.Active" /> (no COLUMN record) and its drive is
    ///     present.
    /// </summary>
    /// <remarks>Shared with <c>TryReadColumn</c>, so the status rule uses the same test as reads.</remarks>
    internal bool IsCopyReadable(ExtentRecord extent, uint column, uint copy, ulong slabStart, [NotNullWhen(true)] out PoolDrive? drive)
    {
        drive = null;
        return (_onlyCopy < 0 || copy == _onlyCopy) && !ExtentRecord.Flags(extent.Layout).HasFlag(ExtentFlags.Stale)
                                                    && (Config is null || Config.StateOf(slabStart, column, copy) == ColumnState.Active)
                                                    && _pool.TryGetDrive(extent.Layout.DriveId, out drive) && drive.Disk is not null;
    }

    /// <summary>Why <see cref="IsCopyReadable" /> refuses a copy, each part of its test as a fault; none for a copy this stream does not read.</summary>
    /// <remarks>For the public <see cref="StorageSpace.CopyFaults" />.</remarks>
    internal StorageSpaceCopyFaults CopyFaults(ExtentRecord extent, uint column, uint copy, ulong slabStart)
    {
        var faults = StorageSpaceCopyFaults.None;

        if (_onlyCopy >= 0 && copy != _onlyCopy)
        {
            return faults;
        }

        if (ExtentRecord.Flags(extent.Layout).HasFlag(ExtentFlags.Stale))
        {
            faults |= StorageSpaceCopyFaults.StaleExtent;
        }

        if (Config is not null && Config.StateOf(slabStart, column, copy) != ColumnState.Active)
        {
            faults |= StorageSpaceCopyFaults.ColumnNotActive;
        }

        if (!_pool.TryGetDrive(extent.Layout.DriveId, out var drive))
        {
            faults |= StorageSpaceCopyFaults.DriveNotInPool;
        }
        else if (drive.Disk is null)
        {
            faults |= StorageSpaceCopyFaults.DriveMissing;
        }

        return faults;
    }

    /// <summary>Reads from a drive's data area, region by region; false when part of the range lies past the drive's regions.</summary>
    private static bool TryReadDataArea(PoolDrive drive, ulong dataOffset, Span<byte> destination)
    {
        while (!destination.IsEmpty)
        {
            if (!drive.TryTranslate(dataOffset, out var diskOffset, out var contiguous))
            {
                return false;
            }

            var length = (int)Math.Min((ulong)destination.Length, contiguous);
            drive.Disk!.Stream.Position = diskOffset;
            drive.Disk.Stream.ReadExactly(destination[..length]);
            destination = destination[length..];
            dataOffset = checked(dataOffset + (ulong)length);
        }

        return true;
    }

#if NETSTANDARD2_1_OR_GREATER || NETCOREAPP
    /// <inheritdoc />
    public override int Read(Span<byte> buffer)
#else
    /// <summary>Reads at the position and advances it (Stream has no span overload to override before .NET Standard 2.1).</summary>
    public int Read(Span<byte> buffer)
#endif
    {
        var read = ReadAt((ulong)_position, buffer);
        _position += read;
        return read;
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) =>
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };

    /// <inheritdoc />
    public override void Flush() { }

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}