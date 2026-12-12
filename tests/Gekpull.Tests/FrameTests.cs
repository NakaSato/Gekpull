using Gekpull.Models;
using Gekpull.Services;

namespace Gekpull.Tests;

/// <summary>ModbusFrameBuilder / ModbusFrameDecoder: checksums, framing and PDU decoding.</summary>
public class FrameTests
{
    private static byte[] Hex(string s) => Convert.FromHexString(s.Replace(" ", ""));

    [Fact]
    public void Rtu_read_request_has_the_standard_crc()
    {
        var pdu = ModbusFrameBuilder.BuildPdu(3, 0, 10, []);
        var frame = ModbusFrameBuilder.Frame(FrameProtocol.Rtu, 1, pdu);
        Assert.Equal(Hex("01 03 00 00 00 0A C5 CD"), frame);
    }

    [Fact]
    public void Decodes_an_rtu_request()
    {
        var d = ModbusFrameDecoder.Decode(FrameProtocol.Rtu, Hex("01 03 00 00 00 0A C5 CD"), isRequest: true);
        Assert.False(d.IsProblem);
        Assert.Equal((byte)1, d.Slave);
        Assert.Equal((byte)3, d.Function);
        Assert.Equal(new ModbusRequestInfo(1, 3, 0, 10), d.Request);
    }

    [Fact]
    public void Flags_a_bad_crc()
    {
        var d = ModbusFrameDecoder.Decode(FrameProtocol.Rtu, Hex("01 03 00 00 00 0A C5 CE"), isRequest: true);
        Assert.True(d.IsProblem);
    }

    [Fact]
    public void Decodes_an_exception_response()
    {
        var frame = ModbusFrameBuilder.Frame(FrameProtocol.Rtu, 1, [0x83, 0x02]);
        var d = ModbusFrameDecoder.Decode(FrameProtocol.Rtu, frame, isRequest: false);
        Assert.True(d.IsException);
        Assert.Contains("Illegal data address", d.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Ascii_frame_has_lrc_and_decodes()
    {
        // Frame() gives the editable binary form (slave, PDU, LRC); ToWire() makes the ':...CRLF' text
        var editable = ModbusFrameBuilder.Frame(FrameProtocol.Ascii, 1, ModbusFrameBuilder.BuildPdu(3, 0, 1, []));
        Assert.Equal(Hex("01 03 00 00 00 01 FB"), editable);
        var frame = ModbusFrameBuilder.ToWire(FrameProtocol.Ascii, editable);
        Assert.Equal(":010300000001FB\r\n", System.Text.Encoding.ASCII.GetString(frame));
        Assert.False(ModbusFrameDecoder.Decode(FrameProtocol.Ascii, frame, isRequest: true).IsProblem);
    }

    [Fact]
    public void Tcp_frame_has_an_mbap_header()
    {
        var frame = ModbusFrameBuilder.Frame(FrameProtocol.Tcp, 1, ModbusFrameBuilder.BuildPdu(3, 0, 2, []), transactionId: 7);
        Assert.Equal(Hex("00 07 00 00 00 06 01 03 00 00 00 02"), frame);
        var d = ModbusFrameDecoder.Decode(FrameProtocol.Tcp, frame, isRequest: true);
        Assert.False(d.IsProblem);
        Assert.Equal((ushort?)7, d.Request?.TransactionId);
    }

    [Fact]
    public void Write_multiple_registers_pdu()
    {
        var pdu = ModbusFrameBuilder.BuildPdu(16, 10, 2, [0x4366, 0x8000]);
        Assert.Equal(Hex("10 00 0A 00 02 04 43 66 80 00"), pdu);
    }

    [Theory]
    [InlineData(false, 1, false, 6)]
    [InlineData(false, 2, false, 16)]
    [InlineData(false, 1, true, 16)]
    [InlineData(true, 1, false, 5)]
    [InlineData(true, 3, false, 15)]
    public void Write_request_picks_the_function(bool coils, int count, bool forceMultiple, int fc)
    {
        var w = new WriteRequest(1, coils, 0, new ushort[count], forceMultiple);
        Assert.Equal((byte)fc, w.FunctionCode);
    }
}
