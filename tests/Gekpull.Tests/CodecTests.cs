using Gekpull.Models;

namespace Gekpull.Tests;

/// <summary>RegisterDecoder / RegisterEncoder: byte orders, round trips, parsing.</summary>
public class CodecTests
{
    public static TheoryData<DataFormat, ByteOrder, double> RoundTrips()
    {
        var data = new TheoryData<DataFormat, ByteOrder, double>();
        foreach (var order in Enum.GetValues<ByteOrder>())
        {
            data.Add(DataFormat.Int32, order, -123456789);
            data.Add(DataFormat.UInt32, order, 3000000000);
            data.Add(DataFormat.Float32, order, 230.5);
            data.Add(DataFormat.Int64, order, -9007199254740991);
            data.Add(DataFormat.UInt64, order, 9007199254740991);
            data.Add(DataFormat.Float64, order, Math.PI);
        }
        data.Add(DataFormat.Int16, ByteOrder.ABCD, -32768);
        data.Add(DataFormat.UInt16, ByteOrder.ABCD, 65535);
        return data;
    }

    [Theory]
    [MemberData(nameof(RoundTrips))]
    public void Encode_then_decode_gives_the_value_back(DataFormat format, ByteOrder order, double value)
    {
        var words = RegisterEncoder.Encode(value, format, order);
        Assert.Equal(RegisterDecoder.WordCount(format), words.Length);
        Assert.True(RegisterDecoder.TryDecode(words, format, order, out var back, out _));
        Assert.Equal(value, back, 6);
    }

    [Theory]
    [InlineData(ByteOrder.ABCD, 0x4366, 0x8000)]
    [InlineData(ByteOrder.CDAB, 0x8000, 0x4366)]
    [InlineData(ByteOrder.BADC, 0x6643, 0x0080)]
    [InlineData(ByteOrder.DCBA, 0x0080, 0x6643)]
    public void Float32_230_5_is_laid_out_per_byte_order(ByteOrder order, int w0, int w1)
    {
        Assert.Equal(new ushort[] { (ushort)w0, (ushort)w1 }, RegisterEncoder.Encode(230.5, DataFormat.Float32, order));
        Assert.True(RegisterDecoder.TryDecode([(ushort)w0, (ushort)w1], DataFormat.Float32, order, out var v, out var text));
        Assert.Equal(230.5, v);
        Assert.Equal("230.5", text);
    }

    [Fact]
    public void Byte_order_does_not_affect_16_bit_formats()
    {
        Assert.True(RegisterDecoder.TryDecode([0xFF85], DataFormat.Int16, ByteOrder.DCBA, out var v, out _));
        Assert.Equal(-123, v);
    }

    [Fact]
    public void Too_few_words_does_not_decode()
    {
        Assert.False(RegisterDecoder.TryDecode([0x4366], DataFormat.Float32, ByteOrder.ABCD, out _, out _));
    }

    [Theory]
    [InlineData("0x01BA", DataFormat.Hex16, 0x01BA)]
    [InlineData("1BA", DataFormat.Hex16, 0x01BA)]
    [InlineData("0000 0001 1011 1010", DataFormat.Binary16, 0x01BA)]
    [InlineData("442", DataFormat.UInt16, 0x01BA)]
    [InlineData("-123", DataFormat.Int16, 0xFF85)]
    public void Parses_typed_text(string text, DataFormat format, int expected)
    {
        Assert.True(RegisterEncoder.TryParse(text, format, ByteOrder.ABCD, out var words));
        Assert.Equal((ushort)expected, Assert.Single(words));
    }

    [Fact]
    public void Int64_text_is_parsed_exactly()
    {
        Assert.True(RegisterEncoder.TryParse("9223372036854775807", DataFormat.Int64, ByteOrder.ABCD, out var words));
        Assert.Equal(new ushort[] { 0x7FFF, 0xFFFF, 0xFFFF, 0xFFFF }, words);
    }

    [Fact]
    public void Rejects_bad_text()
    {
        Assert.False(RegisterEncoder.TryParse("abc", DataFormat.UInt16, ByteOrder.ABCD, out _));
        Assert.False(RegisterEncoder.TryParse("", DataFormat.Float32, ByteOrder.ABCD, out _));
    }

    [Fact]
    public void Integers_saturate_instead_of_wrapping()
    {
        Assert.Equal(new ushort[] { 0x7FFF }, RegisterEncoder.Encode(99999, DataFormat.Int16, ByteOrder.ABCD));
        Assert.Equal(new ushort[] { 0 }, RegisterEncoder.Encode(-5, DataFormat.UInt16, ByteOrder.ABCD));
    }
}
