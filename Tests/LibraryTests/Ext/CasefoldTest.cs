using DiscUtils.Ext;
using System;
using System.Linq;
using System.Reflection;
using System.Text;

namespace LibraryTests.Ext;

public class CasefoldTest
{
    private delegate bool Fold(ReadOnlySpan<byte> name, Span<byte> destination, out int written);

    private static Fold GetCodec()
    {
        var type = typeof(ExtFileSystem).Assembly.GetType("DiscUtils.Ext.Casefold");
        Assert.NotNull(type);
        var method = type.GetMethod("TryFold", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return (Fold)method.CreateDelegate(typeof(Fold));
    }

    [Theory]
    [InlineData("Readme.TXT", "readme.txt")]
    [InlineData("Iİı", "ii\u0307ı")]
    [InlineData("Straße ﬁ Σςσ", "strasse fi σσσ")]
    [InlineData("ÅéK①", "a\u030ae\u0301k①")]
    [InlineData("ᾈΐ", "α\u0313ιι\u0308\u0301")]
    [InlineData("가각힣", "가각힣")]
    [InlineData("\U00010400😀", "\U00010428😀")]
    [InlineData("\U00010570", "\U00010570")] // Vithkuqi was added after 12.1.
    [InlineData("A\u0301\u0300\u0327", "a\u0327\u0301\u0300")]
    [InlineData("A\u0301\ufe0f\u0327", "a\u0301\u0327")]
    [InlineData("\u00ad\u034f\ufe0f\U000e0000\U000e0fff", "")]
    [InlineData("\u007f\u0080\u07ff\u0800\ud7ff\ue000\uffff\U00010000\U0010ffff",
        "\u007f\u0080\u07ff\u0800\ud7ff\ue000\uffff\U00010000\U0010ffff")]
    public void LinuxUnicode121Keys(string name, string expected)
    {
        var input = Encoding.UTF8.GetBytes(name);
        var output = new byte[input.Length * 3];
        Assert.True(GetCodec()(input, output, out var length));
        Assert.Equal(Encoding.UTF8.GetBytes(expected), output.AsSpan(0, length).ToArray());
    }

    [Theory]
    [InlineData("80")]
    [InlineData("C0-80")]
    [InlineData("C2")]
    [InlineData("E0-80-80")]
    [InlineData("ED-A0-80")]
    [InlineData("E1-80")]
    [InlineData("F0-80-80-80")]
    [InlineData("F4-90-80-80")]
    [InlineData("F5-80-80-80")]
    [InlineData("FF")]
    [InlineData("41-E2-82-41")]
    [InlineData("41-F0-90-80")]
    [InlineData("41-00-42")]
    [InlineData("41-80")] // A continuation after a complete scalar is still malformed.
    [InlineData("C3-89-80")]
    [InlineData("F4-8F-BF-BF-BF")]
    public void InvalidBytesNeverProduceAPartialKey(string hex)
    {
        var input = hex.Split('-').Select(part => Convert.ToByte(part, 16)).ToArray();
        var output = new byte[765];
        var fold = GetCodec();
        Assert.False(fold(input, output, out var length));
        Assert.Equal(0, length);
        Assert.True(fold("X"u8, output, out length));
        Assert.Equal(1, length);
        Assert.Equal((byte)'x', output[0]);
    }

    [Fact]
    public void CombiningRunsAreStableAcrossMappingsAndRepeatedCalls()
    {
        var fold = GetCodec();
        var output = new byte[765];
        // The final cedillas must cross all 63 accents, including the
        // decomposed acute on the first E. A new starter ends the run.
        var marks = new string('\u0301', 62);
        var cedillas = new string('\u0327', 63);
        var input = Encoding.UTF8.GetBytes("É" + marks + cedillas + "A");
        var expected = Encoding.UTF8.GetBytes("e" + cedillas + marks + "\u0301a");
        for (var i = 0; i < 2; i++)
        {
            Assert.True(fold(input, output, out var length));
            Assert.Equal(expected, output.AsSpan(0, length).ToArray());
            Assert.True(fold("\u00ad"u8, output, out length));
            Assert.Equal(0, length);
        }
    }

    [Fact]
    public void ExpansionIsBoundedByStoredLength()
    {
        var fold = GetCodec();
        var input = Encoding.UTF8.GetBytes(new string('각', 85));
        var output = new byte[767];
        Assert.True(fold(input, output.AsSpan(1, 765), out var length));
        Assert.Equal(765, length);
        Assert.Equal(string.Concat(Enumerable.Repeat("각", 85)), Encoding.UTF8.GetString(output, 1, length));
        Assert.Equal(0, output[0]);
        Assert.Equal(0, output[766]);
        Assert.Throws<ArgumentException>(() => fold(input, output.AsSpan(0, 764), out _));
        Assert.Throws<ArgumentException>(() => fold(output.AsSpan(1, 1), output, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => fold(new byte[256], output, out _));
    }
}