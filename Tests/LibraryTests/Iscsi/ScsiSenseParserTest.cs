using DiscUtils.Iscsi;
using System;

namespace LibraryTests.Iscsi;

public class ScsiSenseParserTest
{
    [Fact]
    public void ParseDistinguishesBadOffsetsFromShortBuffers()
    {
        byte[] buffer = [0xff, 0x72, 0x05, 0x20, 0x00];
        // Deliberately exercise the null argument contract.
        Assert.Throws<ArgumentNullException>("buffer", () => ScsiSenseParser.Parse(null!));
        Assert.Throws<ArgumentOutOfRangeException>("offset", () => ScsiSenseParser.Parse(buffer, -1));
        Assert.Throws<ArgumentOutOfRangeException>("offset", () => ScsiSenseParser.Parse(buffer, buffer.Length));
        Assert.Throws<ArgumentException>("buffer", () => ScsiSenseParser.Parse(buffer, 2));
        Assert.False(ScsiSenseParser.TryParse(buffer, out _, 2));

        var sense = ScsiSenseParser.Parse(buffer, 1);
        Assert.Equal(ScsiSenseKey.IllegalRequest, sense.SenseKey);
        Assert.True(ScsiSenseParser.TryParse(buffer, out _, 1));
    }
}
