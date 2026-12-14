using System;
using DiscUtils.Internal;
using DiscUtils.ReFs.BTree.Editing;

namespace LibraryTests.ReFs;

public class ReFsMetadataTest
{
    [Fact]
    public void MetadataReadersUseLittleEndianFieldsAndClampDamagedFileTimes()
    {
        ReadOnlySpan<byte> data = [0xAA, 1, 2, 3, 4, 5, 6, 7, 8, 0xBB];
        Assert.Equal((ushort)0x0201, data.U16(1));
        Assert.Equal(0x04030201u, data.U32(1));
        Assert.Equal(0x0807060504030201UL, data.U64(1));

        var ticks = new byte[9];
        ticks[1] = 1;
        Assert.Equal(new DateTimeOffset(1601, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(1), ticks.AsSpan().FileTime(1));
        ticks.AsSpan(1).Fill(0xFF);
        Assert.Equal(DateTimeOffset.MaxValue, ticks.AsSpan().FileTime(1));
    }

    [Fact]
    public void EmbeddedHeadersUseExplicitFieldWidthsAndByteOrder()
    {
        var table = EmbeddedTableEditor.CreateStreamTable(0x12345678);
        table.SetChecksumKind(0x0201);
        var bytes = table.Build();
        // Inspect the adjacent fields independently of the readers used by the editor.
        byte[] expected =
        [
            0x28, 0x00, 0x01, 0x00,
            0x01, 0x00, 0x00, 0x00,
            0x78, 0x56, 0x34, 0x12,
            0x78, 0x56, 0x34, 0x12,
            0x02, 0x00, 0x01, 0x02
        ];
        Assert.Equal(expected, bytes.AsSpan(4, expected.Length).ToArray());
        var legacy = EmbeddedTableEditor.CreateLegacyStreamTable(new byte[84], 0x12345678).Build();
        Assert.Equal(expected.AsSpan(0, 16).ToArray(), legacy.AsSpan(4, 16).ToArray());
        var file = EmbeddedTableEditor.CreateFileRecord().Build();
        Assert.Equal(expected.AsSpan(0, 8).ToArray(), file.AsSpan(4, 8).ToArray());
        Assert.Equal(new byte[8], file.AsSpan(0x0C, 8).ToArray());
    }
}
