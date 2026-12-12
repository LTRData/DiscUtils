namespace DiscUtils.StorageSpaces.Overlays;

/// <summary>
///     The scan state of one copy's open journal: the read window Windows keeps in the forward scan (base LSN, sectors held,
///     near-end flag) and the highest generation its entry header check has seen (zero at open).
/// </summary>
internal sealed class JournalScanState
{
    /// <summary>LSN of the first sector the window holds.</summary>
    public JournalLsn WindowBase { get; set; }

    /// <summary>Sectors the window holds.</summary>
    public ulong WindowSectors { get; set; }

    /// <summary>The window was cut short by the ring end (and does not start at the first data LSN).</summary>
    public bool NearEnd { get; set; }

    /// <summary>Highest entry generation seen.</summary>
    public uint MaxGeneration { get; set; }
}