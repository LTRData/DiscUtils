namespace DiscUtils.StorageSpaces.Enums;

/// <summary>The bus a drive was last seen on (<c>STORAGE_BUS_TYPE</c>, ntddstor.h; a field of the drive record).</summary>
internal enum StorageBusType : uint
{
    /// <summary><c>BusTypeUnknown</c>.</summary>
    Unknown = 0x00,

    /// <summary><c>BusTypeScsi</c>.</summary>
    Scsi = 0x01,

    /// <summary><c>BusTypeAtapi</c>.</summary>
    Atapi = 0x02,

    /// <summary><c>BusTypeAta</c>.</summary>
    Ata = 0x03,

    /// <summary><c>BusType1394</c>.</summary>
    Ieee1394 = 0x04,

    /// <summary><c>BusTypeSsa</c>.</summary>
    Ssa = 0x05,

    /// <summary><c>BusTypeFibre</c>.</summary>
    Fibre = 0x06,

    /// <summary><c>BusTypeUsb</c>.</summary>
    Usb = 0x07,

    /// <summary><c>BusTypeRAID</c>.</summary>
    Raid = 0x08,

    /// <summary><c>BusTypeiScsi</c>.</summary>
    IScsi = 0x09,

    /// <summary><c>BusTypeSas</c>.</summary>
    Sas = 0x0A,

    /// <summary><c>BusTypeSata</c>.</summary>
    Sata = 0x0B,

    /// <summary><c>BusTypeSd</c>.</summary>
    Sd = 0x0C,

    /// <summary><c>BusTypeMmc</c>.</summary>
    Mmc = 0x0D,

    /// <summary><c>BusTypeVirtual</c>.</summary>
    Virtual = 0x0E,

    /// <summary><c>BusTypeFileBackedVirtual</c>.</summary>
    FileBackedVirtual = 0x0F,

    /// <summary><c>BusTypeSpaces</c>.</summary>
    Spaces = 0x10,

    /// <summary><c>BusTypeNvme</c>.</summary>
    Nvme = 0x11,

    /// <summary><c>BusTypeSCM</c>.</summary>
    Scm = 0x12,

    /// <summary><c>BusTypeUfs</c>.</summary>
    Ufs = 0x13,

    /// <summary><c>BusTypeNvmeof</c>.</summary>
    Nvmeof = 0x14
}