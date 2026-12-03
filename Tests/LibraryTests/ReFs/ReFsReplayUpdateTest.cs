using System;
using System.Collections.Generic;
using DiscUtils.ReFs;
using DiscUtils.ReFs.Compat;
using DiscUtils.ReFs.Entries.Directories;
using DiscUtils.ReFs.Replay;
using DiscUtils.ReFs.Replay.Enums;
using DiscUtils.ReFs.SystemTables;
using static LibraryTests.ReFs.ReFsFixtureTest;

namespace LibraryTests.ReFs;

public class ReFsReplayUpdateTest
{
    private static readonly byte[] Key = [0x10, 0, 0, 0];

    private static RedoOverlay Apply(ReFsVolume volume, byte[]? original, params ReadOnlyMemory<byte>[] values)
    {
        byte[] root = new byte[16];
        BitConverter.GetBytes(DirectoryReader.RootObjectId).CopyTo(root, 8);
        var record = new RedoRecord(ulong.MaxValue, 0, RedoOperation.UpdateRow, RedoFlags.None, 0,
            [new RedoPathComponent(RedoPathComponent.RootKind, 0, root)], false, values);
        var scan = volume.ReadRedoLog()! with { Records = [record], Transactions = [new RedoTransaction([record], true)] };
        return RedoOverlay.Build(NullLogger.Instance, scan, volume.Objects, (_, _) => original);
    }

    [FixtureFact("fixture4k-dirty")]
    public void InPlaceUpdateRequiresBaseAndWellFormedOffset()
    {
        using var lab = ReFsLabVolume.Open("fixture4k-dirty");
        byte[] data = [1, 2, 3];
        byte[] patch = [9];
        Assert.Throws<NotSupportedException>(() => Apply(lab.Volume, null, Key, patch));
        Assert.Throws<NotSupportedException>(() => Apply(lab.Volume, null, Key, patch, BitConverter.GetBytes(0)));
        Assert.Throws<ReFsFormatException>(() => Apply(lab.Volume, data, Key, patch, Array.Empty<byte>()));
        var overlay = Apply(lab.Volume, data, Key, patch);
        Assert.True(overlay.TryGetTable(DirectoryReader.RootObjectId, out var table));
        Assert.True(table!.TryGet(Key, out var row));
        Assert.Equal(new byte[] { 9, 2, 3 }, row!.Value);
        Assert.Equal(new byte[] { 1, 2, 3 }, data);
    }

    [FixtureFact("fixture4k-dirty")]
    public void DirectoryCaseLookupDistinguishesAbsenceFromUnreadableOwnRow()
    {
        using var lab = ReFsLabVolume.Open("fixture4k-dirty");
        var volume = lab.Volume;
        var id = DirectoryReader.RootObjectId;
        var original = volume.Directories.ReadOwnRowValue(id);
        var overlay = Apply(volume, original, Key, Array.Empty<byte>());
        Assert.True(overlay.TryGetTable(id, out var table));
        var tree = volume.Tree;
        var reader = new DirectoryReader(tree.Pages, tree, volume.Objects,
            new Lazy<UpcaseTable>(() => UpcaseTable.Load(tree, volume.Objects, NullLogger.Instance)), overlay, NullLogger.Instance);
        table!.Set(Key, new OverlayRow(original, "incomplete update"));
        Assert.Throws<NotSupportedException>(() => reader.IsCaseSensitive(id));
        table.Set(Key, new OverlayRow([1], null));
        Assert.Throws<ReFsFormatException>(() => reader.IsCaseSensitive(id));
        table.Set(Key, new OverlayRow(null, null));
        Assert.False(reader.IsCaseSensitive(id));
    }
}
