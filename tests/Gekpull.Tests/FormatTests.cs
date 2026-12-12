using Gekpull.Models;

namespace Gekpull.Tests;

/// <summary>The formats added after the 16/32/64-bit numbers: 8-bit, BCD, half float, Unix time, strings.</summary>
public class FormatTests
{
    [Theory]
    [InlineData(DataFormat.UInt8Hi, 0x12FF, 18)]
    [InlineData(DataFormat.UInt8Lo, 0x12FF, 255)]
    [InlineData(DataFormat.Int8Hi, 0xFE00, -2)]
    [InlineData(DataFormat.Int8Lo, 0x00FE, -2)]
    [InlineData(DataFormat.Bcd16, 0x1234, 1234)]
    [InlineData(DataFormat.Float16, 0x3C00, 1)]
    [InlineData(DataFormat.Float16, 0xC100, -2.5)]
    public void One_register_formats_decode(DataFormat f, int word, double expected)
    {
        Assert.True(RegisterDecoder.TryDecode([(ushort)word], f, ByteOrder.ABCD, out var v, out _));
        Assert.Equal(expected, v);
        Assert.Equal(1, RegisterDecoder.WordCount(f));
        Assert.True(RegisterDecoder.IsNumeric(f));
    }

    [Theory]
    [InlineData(DataFormat.UInt8Hi, 200)]
    [InlineData(DataFormat.UInt8Lo, 7)]
    [InlineData(DataFormat.Int8Hi, -100)]
    [InlineData(DataFormat.Int8Lo, 127)]
    [InlineData(DataFormat.Bcd16, 9999)]
    [InlineData(DataFormat.Bcd32, 12345678)]
    [InlineData(DataFormat.Float16, 0.5)]
    [InlineData(DataFormat.UnixTime32, 1767225600)]
    public void Encode_then_decode_gives_the_value_back(DataFormat f, double value)
    {
        foreach (var order in Enum.GetValues<ByteOrder>())
        {
            var words = RegisterEncoder.Encode(value, f, order);
            Assert.True(RegisterDecoder.TryDecode(words, f, order, out var back, out _));
            Assert.Equal(value, back);
        }
    }

    [Fact]
    public void Bcd32_follows_the_byte_order_and_rejects_hex_digits()
    {
        Assert.True(RegisterDecoder.TryDecode([0x5678, 0x1234], DataFormat.Bcd32, ByteOrder.CDAB, out var v, out _));
        Assert.Equal(12345678, v);
        Assert.False(RegisterDecoder.TryDecode([0x12A4], DataFormat.Bcd16, ByteOrder.ABCD, out _, out _));
        Assert.Equal([(ushort)0x9999], RegisterEncoder.Encode(123456, DataFormat.Bcd16, ByteOrder.ABCD)); // saturates
    }

    [Fact]
    public void Unix_time_shows_a_utc_date_and_parses_one()
    {
        Assert.True(RegisterEncoder.TryParse("2026-01-01 00:00:00", DataFormat.UnixTime32, ByteOrder.ABCD, out var words));
        Assert.Equal([(ushort)0x6955, (ushort)0xB900], words); // 1767225600
        Assert.Equal("2026-01-01 00:00:00 UTC", RegisterDecoder.Text(words, DataFormat.UnixTime32, ByteOrder.ABCD));
        Assert.True(RegisterEncoder.TryParse("2026-01-01 00:00:00 UTC", DataFormat.UnixTime32, ByteOrder.ABCD, out var again));
        Assert.Equal(words, again);
        Assert.True(RegisterEncoder.TryParse("60", DataFormat.UnixTime32, ByteOrder.ABCD, out var secs));
        Assert.Equal([(ushort)0, (ushort)60], secs);
        Assert.False(RegisterDecoder.IsNumeric(DataFormat.UnixTime32));
    }

    [Fact]
    public void Strings_pad_with_nul_swap_bytes_and_stop_at_nul()
    {
        Assert.True(RegisterEncoder.TryParse("ABC", DataFormat.String, ByteOrder.ABCD, out var w, stringLength: 3));
        Assert.Equal([(ushort)0x4142, (ushort)0x4300, (ushort)0], w);
        Assert.Equal("ABC", RegisterDecoder.Text(w, DataFormat.String, ByteOrder.ABCD));

        Assert.True(RegisterEncoder.TryParse("ABC", DataFormat.String, ByteOrder.BADC, out var swapped, stringLength: 2));
        Assert.Equal([(ushort)0x4241, (ushort)0x0043], swapped);
        Assert.Equal("ABC", RegisterDecoder.Text(swapped, DataFormat.String, ByteOrder.BADC));

        Assert.False(RegisterEncoder.TryParse("ABCDE", DataFormat.String, ByteOrder.ABCD, out _, stringLength: 2)); // too long
        Assert.False(RegisterEncoder.TryParse("é", DataFormat.String, ByteOrder.ABCD, out _, stringLength: 2));   // not ASCII
        Assert.Equal("A·", RegisterDecoder.Text([0x4101], DataFormat.String, ByteOrder.ABCD));
        Assert.Equal(64, RegisterDecoder.WordCount(DataFormat.String, 500));
        Assert.True(double.IsNaN(RegisterDecoder.TryDecode([0x4142], DataFormat.String, ByteOrder.ABCD, out var v, out _) ? v : 0));
    }

    [Theory]
    [InlineData(DataFormat.UInt8Hi, 0xAB00, 0x12CD, 0xABCD)]
    [InlineData(DataFormat.Int8Lo, 0x00EF, 0x12CD, 0x12EF)]
    [InlineData(DataFormat.UInt16, 0xAB00, 0x12CD, 0xAB00)]
    public void Byte_writes_keep_the_other_byte(DataFormat f, int encoded, int current, int expected) =>
        Assert.Equal(expected, RegisterEncoder.MergeByte(f, (ushort)encoded, (ushort)current));

    [Fact]
    public void Byte_formats_accept_a_hex_byte()
    {
        Assert.True(RegisterEncoder.TryParse("0xAB", DataFormat.UInt8Hi, ByteOrder.ABCD, out var hi));
        Assert.Equal([(ushort)0xAB00], hi);
        Assert.True(RegisterEncoder.TryParse("0xAB", DataFormat.UInt8Lo, ByteOrder.ABCD, out var lo));
        Assert.Equal([(ushort)0x00AB], lo);
        Assert.False(RegisterEncoder.TryParse("0x1AB", DataFormat.UInt8Lo, ByteOrder.ABCD, out _));
    }
}
