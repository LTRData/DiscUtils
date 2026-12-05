using System;
using DiscUtils.ReFs.BTree;

namespace LibraryTests.ReFs;

public class ReFsMetadataPageTest
{
    [Fact]
    public void MetadataPageToStringDoesNotBoxNodeView()
    {
        var page = CreatePage();

        // Regression for DiscUtils #116 / Roslyn #86722: synthesized record
        // formatting must not attempt to box the byref-like NodeView.
        var text = page.ToString();

        Assert.Contains(nameof(MetadataPage), text);
        Assert.Contains(nameof(MetadataPage.NodeOffset), text);
    }

    [Fact]
    public void GetNodeReturnsEmptyLeaf()
    {
        var page = CreatePage();

        var node = page.GetNode();

        Assert.True(node.IsLeaf);
        Assert.Equal(0, node.Count);
    }

    private static MetadataPage CreatePage()
    {
        var data = new byte[16 * 1024];
        "MSB+"u8.CopyTo(data.AsSpan());

        // Non-root descriptor (8 bytes), followed by an empty leaf node.
        data[0x50] = 8;
        const int nodeOffset = 0x58;
        data[nodeOffset + 0x00] = NodeView.HeaderSize; // data start
        data[nodeOffset + 0x04] = NodeView.HeaderSize; // data end
        data[nodeOffset + 0x10] = NodeView.HeaderSize; // slot array offset
        data[nodeOffset + 0x20] = NodeView.HeaderSize; // node extent

        return new MetadataPage(data, default);
    }
}
