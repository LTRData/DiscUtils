using System;
using DiscUtils.ReFs.Entries;

namespace LibraryTests.ReFs;

/// <summary>The 64-bit packing of ReFS file ids and its inverse, with the values Windows reports.</summary>
public class ReFsFileIdTest
{
    [Theory]
    [InlineData(0x600UL, 0UL, 0x3000000000000600L)] // the root directory
    [InlineData(0x600UL, 5UL, 0x3000000000005600L)]
    [InlineData(0x1UL, 0x1UL, 0x1000000000000011L)]
    [InlineData(0xFUL, 0x0FFFFFFFFFFFFFFUL, 0x1FFFFFFFFFFFFFFFL)] // shift 4: 56 bits of number
    [InlineData(0x10UL, 0x1UL, 0x2000000000000110L)] // a 5-bit directory takes a whole second nibble
    [InlineData(0xFFFFUL, 0xFFFFFFFFFFFUL, 0x4FFFFFFFFFFFFFFFL)] // shift 16: 44 bits of number
    [InlineData(0x800000000000000UL, 0UL, unchecked((long)0xF800000000000000UL))] // shift 60: only number 0 fits
    public void PacksAsRefsSys(ulong directory, ulong index, long expected)
    {
        Assert.Equal(expected, new ReFsFileId(directory, index).ToInt64());
    }

    [Theory]
    [InlineData(0x600UL, 1UL << 48)] // shift 12: the number must be below 2^48
    [InlineData(0xFUL, 1UL << 56)]
    [InlineData(0x1000000000000000UL, 0UL)] // a 61-bit directory needs shift 64
    [InlineData(0xFFFFFFFFFFFFFFFUL, 1UL)] // shift 60 leaves no bits for the number
    public void ReturnsInvalidWhenTheIdDoesNotFit(ulong directory, ulong index)
    {
        Assert.Equal(ReFsFileId.Invalid, new ReFsFileId(directory, index).ToInt64());
    }

    [Fact]
    public void ZeroDirectoryPacksToZero()
    {
        Assert.Equal(0, new ReFsFileId(0, 0).ToInt64());
        Assert.Equal(0, new ReFsFileId(0, 7).ToInt64());
        Assert.True(ReFsFileId.TryFromInt64(0, out var zero));
        Assert.Equal(default, zero);
    }

    [Theory]
    [InlineData(0x600UL, 0UL)]
    [InlineData(0x600UL, 0xFFFFFFFFFFFFUL)]
    [InlineData(0x701UL, 0x1234UL)]
    [InlineData(0x1UL, 0UL)]
    [InlineData(0xABCDEF0123UL, 0x7FFUL)]
    [InlineData(0x0800000000000000UL, 0UL)]
    public void UnpackInvertsPack(ulong directory, ulong index)
    {
        var id = new ReFsFileId(directory, index);
        Assert.True(ReFsFileId.TryFromInt64(id.ToInt64(), out var back));
        Assert.Equal(id, back);
    }

    [Theory]
    [InlineData(-1L)] // FILE_INVALID_FILE_ID
    [InlineData(0x0000000000000600L)] // no width nibble
    [InlineData(0x3000000000000060L)] // directory field 0x060: its top nibble is zero, not canonical
    public void UnpackRejectsValuesPackingCannotProduce(long value)
    {
        Assert.False(ReFsFileId.TryFromInt64(value, out _));
    }

    [Fact]
    public void FormatsAndSerializesAsFileId128()
    {
        var id = new ReFsFileId(0x604, 0x5E);
        Assert.Equal("0x0000000000000604000000000000005e", id.ToString());
        Assert.Equal(new byte[] { 0x5E, 0, 0, 0, 0, 0, 0, 0, 0x04, 0x06, 0, 0, 0, 0, 0, 0 }, id.ToByteArray());
        Assert.Equal(id, ReFsFileId.FromBytes(id.ToByteArray()));
        Assert.Equal(id, ReFsFileId.Parse(id.ToString()));
        Assert.Equal(id, ReFsFileId.Parse("0x604000000000000005E"));
        Assert.Equal(new ReFsFileId(0, 0x5E), ReFsFileId.Parse("5e"));
    }

    [Fact]
    public void ParseReportsTheNullArgumentSeparatelyFromMalformedText()
    {
        // Deliberately pass null to exercise the shared guard.
        Assert.Throws<ArgumentNullException>("text", () => ReFsFileId.Parse(null!));
    }

    [Theory]
    [InlineData("")]
    [InlineData("0x")]
    [InlineData("0x1000000000000000000000000000000000")] // 34 digits
    public void ParseRejectsWhatIsNotA128BitId(string text)
    {
        Assert.ThrowsAny<FormatException>(() => ReFsFileId.Parse(text));
    }

#if NET7_0_OR_GREATER
    [Fact]
    public void ConvertsToAndFromUInt128()
    {
        var id = new ReFsFileId(0x604, 0x5E);
        UInt128 value = id;
        Assert.Equal(new UInt128(0x604, 0x5E), value);
        Assert.Equal(UInt128.Parse("0000000000000604000000000000005e", System.Globalization.NumberStyles.HexNumber), value);
        Assert.Equal(id, (ReFsFileId)value);
        Assert.Equal(value, new UInt128(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(id.ToByteArray().AsSpan(8)),
            System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(id.ToByteArray())));
    }
#endif
}