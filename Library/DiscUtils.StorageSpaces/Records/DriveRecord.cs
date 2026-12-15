using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Records.Internal;
using DiscUtils.StorageSpaces.Store;

namespace DiscUtils.StorageSpaces.Records;

/// <summary>
///     A physical disk of the pool (record type 2, versions 1–9; version 9 from Windows Server 2028 preview, build 29706).
///     <see cref="Layout" /> holds the fields exactly as the record's version stores them; nothing is normalised here. Windows' rules for
///     using them live where Windows applies them: the data area in <c>PoolDisk.DataRegions</c> (when Windows attaches the drive),
///     store-copy holders in <c>StoragePool</c>'s quorum.
/// </summary>
internal sealed class DriveRecord : DecodedRecord
{
    /// <summary>The most regions a drive has (Windows' decoder accepts no more; Windows Server 2028 preview).</summary>
    public const int MaxRegions = 2;

    private DriveRecord(StoreRecord record, uint recordId, DriveLayout layout) : base(record, recordId)
    {
        Layout = layout;
    }

    /// <summary>The fields as this record's version stores them.</summary>
    public DriveLayout Layout { get; }

    /// <summary>Decodes a drive record with its version's table.</summary>
    public static bool TryCreate(StoreRecord record, [NotNullWhen(true)] out DriveRecord? drive)
    {
        drive = null;
        var version = record.Version;

        if (record.Type != RecordType.Drive || !RecordImage.TryCreate(record.Body, RecordFieldTables.Drive(version), out var image, out var id)
                                            || (~RecordFieldTables.DriveFlagMask[version] & image.U16(0x40)) != 0)
        {
            return false;
        }

        // Version 9: a region count, then that many {offset, length} entries, as Windows' decoder reads them.
        DriveRegion[] regions = [];

        if (version >= 9)
        {
            var count = image.U32(RecordFieldTables.DriveRegionCount);

            if (count > MaxRegions)
            {
                return false;
            }

            regions = new DriveRegion[count];
            Span<byte> entry = stackalloc byte[DriveRegion.Size];

            for (var i = 0; i < regions.Length; i++)
            {
                if (!image.TryDecode(RecordFieldTables.DriveRegion, entry))
                {
                    return false;
                }

                regions[i] = new DriveRegion(BinaryPrimitives.ReadUInt64LittleEndian(entry), BinaryPrimitives.ReadUInt64LittleEndian(entry[8..]));
            }
        }

        if (!image.IsComplete)
        {
            return false;
        }

        var layout = RecordLayouts.Drive(version, image, regions);
        // Validate legacy lengths before discovery or the public drive snapshot converts them to bytes.
        const ulong maxUnits = ulong.MaxValue / PoolRecord.DefaultSlabSize;
        if (layout is IDriveLayoutV1To4 { DataLength: > maxUnits }
            or IDriveLayoutV5To6 { DataLength: > maxUnits } or IDriveLayoutV5To6 { Size: > maxUnits })
        {
            return false;
        }

        drive = new DriveRecord(record, id, layout);
        return true;
    }
}