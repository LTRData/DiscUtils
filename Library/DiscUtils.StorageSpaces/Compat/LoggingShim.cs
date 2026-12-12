// The library does not log: the reader's log messages are no-op methods, so the call sites state what would be logged and compile
// away.

using System.Diagnostics;
using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Overlays.Internal;

namespace DiscUtils.StorageSpaces
{
    /// <summary>Minimal logger placeholder; the library never logs.</summary>
    internal interface ILogger;

    /// <summary>Minimal logger placeholder; the library never logs.</summary>
    internal interface ILogger<out T> : ILogger;

    /// <summary>The logger the library passes everywhere.</summary>
    internal sealed class NullLogger : ILogger
    {
        public static NullLogger Instance { get; } = new NullLogger();
    }

    /// <summary>The pool's log messages (event ids 1–99).</summary>
    internal static class Log
    {
        [Conditional("STORAGESPACES_LOGGING")]
        public static void NotMember(ILogger logger, int index) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void Member(ILogger logger, int index, Guid poolId, Guid driveId, ushort version, long offset) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void OtherPool(ILogger logger, int index, Guid poolId, Guid selected) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void StoreLoaded(ILogger logger, Guid storeId, int copy, StoreStatus status, ulong sequence, int records) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void StoreCopyFailed(ILogger logger, Guid storeId, int copy) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void DriveMissing(ILogger logger, uint recordId, Guid driveId) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void NoStoreCopy(ILogger logger, Guid storeId) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void NoSpaceConfig(ILogger logger, string name) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void OpenFailed(ILogger logger, string reason) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void NotQuorate(ILogger logger, int present, int holders) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void OverlayNotLoaded(ILogger logger, string name, SpaceUsage usage) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void CacheDirty(ILogger logger, string name, int lines) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void JournalReplayed(ILogger logger, string name, int segments) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void ConfigStoreSplit(ILogger logger, string name, uint first, uint firstCount, uint second, uint secondCount) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void ColumnUnhealthy(ILogger logger, string name, uint column, uint copy, ulong slabOffset, ColumnState state, ColumnReason reason) { }
    }
}

namespace DiscUtils.StorageSpaces.Overlays
{
    /// <summary>The dirty-region table's and the journal's log messages (event ids 100–199).</summary>
    internal static class OverlayLog
    {
        [Conditional("STORAGESPACES_LOGGING")]
        public static void DrtCopyInvalid(ILogger logger, int copy, ulong offset) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void DrtLoaded(ILogger logger, ulong sequence, uint count, int copy, ulong offset) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void DrtMissing(ILogger logger) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void JournalRegion(ILogger logger, int index, ulong offset, ulong length, ulong startSector, ulong endSector) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void JournalControlInvalid(ILogger logger, int index, int slot, int copy) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void JournalOpened(ILogger logger, int index, int copy, ulong sequence, JournalLsn @base, JournalLsn end, uint generation) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void JournalOpenFailed(ILogger logger, int index) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void CheckpointInvalid(ILogger logger, JournalLsn lsn, string reason) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void CheckpointLoaded(ILogger logger, JournalLsn lsn, uint elements, JournalLsn low, JournalLsn high, JournalLsn previous) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void JournalScan(ILogger logger, int index, JournalLsn lsn) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void JournalRecordUnknown(ILogger logger, int index, JournalLsn lsn, JournalRecordKind kind) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void JournalEnded(ILogger logger, int index, JournalLsn lsn, int records, int elements) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void JournalEndsBeforeCheckpoint(ILogger logger, JournalLsn lsn, JournalLsn checkpoint) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void JournalElementDropped(ILogger logger, JournalLsn lsn, string reason, ulong slabStart, uint column) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void RowBitmapsLoaded(ILogger logger, int slabs, JournalLsn lsn) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void RowBitmapsInvalid(ILogger logger, JournalLsn lsn) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void JournalGeometryInvalid(ILogger logger, string reason) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void RowBitmapBlock(ILogger logger, ulong slabStart, BitmapEncoding encoding, uint length) { }
    }

    /// <summary>The valid-data table's and the write-back cache's log messages (event ids 200 and up).</summary>
    internal static class CacheLog
    {
        [Conditional("STORAGESPACES_LOGGING")]
        public static void HeaderInvalid(ILogger logger, string kind, Guid deviceId) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void HeaderUnsupported(ILogger logger, string kind, uint version, uint size) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void LayoutInvalid(ILogger logger, string kind, ulong slotsOffset, uint slotSize, uint slotCount, ulong checkpointOffset, uint areaSize) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void NoCheckpoint(ILogger logger, string kind) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void CheckpointInvalid(ILogger logger, string kind, int area, ulong sequence) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void CheckpointSelected(ILogger logger, string kind, int area, ulong sequence, uint entries, uint nextSlot) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void EntryInvalid(ILogger logger, string kind, uint entry, string source) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void VdtLoaded(ILogger logger, Guid deviceId, int groups, ulong groupSize, uint granule, int slots, ulong sequence) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void CacheLoaded(ILogger logger, Guid deviceId, int lines, int parityLines, uint lineSize, int slots, string state) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void ParityLineOrphan(ILogger logger, ulong homeOffset) { }

        [Conditional("STORAGESPACES_LOGGING")]
        public static void LineIndexInvalid(ILogger logger, ulong homeOffset, uint index) { }
    }
}