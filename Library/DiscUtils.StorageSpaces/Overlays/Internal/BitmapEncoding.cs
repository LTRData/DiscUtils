namespace DiscUtils.StorageSpaces.Overlays.Internal;

/// <summary>Encoding of a bitmap in a valid-data table or cache line entry (u16 on disk: +0x08 of a valid-data table entry, +0x0C of a cache line entry).</summary>
internal enum BitmapEncoding : ushort
{
    /// <summary>Raw bitmap bytes, LSB first (<c>RTL_BITMAP</c>), copied over the existing bitmap without clearing it.</summary>
    Raw = 1,

    /// <summary>
    ///     Run-length coded u16 words: bit 15 set = a run of set bits, clear = a run of clear
    ///     bits; the low 15 bits are the run length, 0 meaning 0x8000.
    /// </summary>
    RunLength = 2,

    /// <summary>Every bit set; the entry has no data.</summary>
    AllSet = 3
}