using Gekpull.Models;
using Gekpull.Simulator;
using Gekpull.ViewModels;

namespace Gekpull.Tests;

/// <summary>PLC address display and the Converter document (value ⇄ registers, checksums).</summary>
public class ToolTests
{
    [Theory]
    [InlineData(4, 0, "40001")]
    [InlineData(4, 9998, "49999")]
    [InlineData(4, 9999, "410000")]
    [InlineData(4, 65535, "465536")]
    [InlineData(3, 99, "30100")]
    [InlineData(1, 0, "10001")]
    [InlineData(0, 0, "00001")]
    [InlineData(0, 12345, "012346")]
    public void Plc_addresses_carry_the_table_prefix(int prefix, int address, string expected)
    {
        Assert.Equal(expected, AddressDisplay.Plc(prefix, (ushort)address));
        Assert.True(AddressDisplay.TryParse(expected, prefix, AddressMode.Plc, out var back));
        Assert.Equal(address, back);
    }

    [Theory]
    [InlineData("1", 4, 0)]        // plain 1-based
    [InlineData("100", 4, 99)]
    [InlineData("40010", 4, 9)]
    [InlineData("400010", 4, 9)]
    [InlineData("40010", 3, 40009)] // no 3-prefix: read as 1-based
    [InlineData("17", 0, 16)]
    public void Plc_input_accepts_prefixed_or_one_based(string text, int prefix, int expected)
    {
        Assert.True(AddressDisplay.TryParse(text, prefix, AddressMode.Plc, out var a));
        Assert.Equal(expected, a);
    }

    [Theory]
    [InlineData("0", AddressMode.Plc)]
    [InlineData("65537", AddressMode.Plc)]
    [InlineData("65536", AddressMode.Protocol)]
    [InlineData("-1", AddressMode.Protocol)]
    [InlineData("abc", AddressMode.Protocol)]
    public void Bad_addresses_are_refused(string text, AddressMode mode) =>
        Assert.False(AddressDisplay.TryParse(text, 4, mode, out _));

    [Fact]
    public void Sim_tables_and_poll_functions_share_prefixes()
    {
        Assert.Equal(AddressDisplay.Prefix(PollFunction.HoldingRegisters), AddressDisplay.Prefix(SimTable.HoldingRegisters));
        Assert.Equal(AddressDisplay.Prefix(PollFunction.InputRegisters), AddressDisplay.Prefix(SimTable.InputRegisters));
        Assert.Equal(AddressDisplay.Prefix(PollFunction.Coils), AddressDisplay.Prefix(SimTable.Coils));
        Assert.Equal(AddressDisplay.Prefix(PollFunction.DiscreteInputs), AddressDisplay.Prefix(SimTable.DiscreteInputs));
    }

    [Fact]
    public void Converter_encodes_a_float_in_each_byte_order()
    {
        var c = new ConverterViewModel { ValueText = "230.5", Format = DataFormat.Float32 };
        Assert.Equal("0x4366 0x8000", c.RegistersHex);
        Assert.Equal("17254 32768", c.RegistersDecimal);
        Assert.Equal("43 66 80 00", c.WireBytes);
        c.ByteOrder = ByteOrder.CDAB;
        Assert.Equal("0x8000 0x4366", c.RegistersHex);
        c.ByteOrder = ByteOrder.DCBA;
        Assert.Equal("00 80 66 43", c.WireBytes);

        c.ValueText = "nope";
        Assert.NotNull(c.EncodeError);
        Assert.Equal("", c.RegistersHex);
    }

    [Fact]
    public void Converter_decodes_registers_in_every_format_that_fits()
    {
        var c = new ConverterViewModel { WordsText = "0x4366, 8000" };
        Assert.Null(c.DecodeError);
        Assert.Equal("230.5", c.Decoded.Single(d => d.Format == "Float32").Value);
        Assert.Equal("17254", c.Decoded.Single(d => d.Format == "UInt16").Value);
        Assert.DoesNotContain(c.Decoded, d => d.Format == "Float64"); // needs 4 registers

        c.DecodeOrder = ByteOrder.CDAB;
        Assert.Equal("-2147466394", c.Decoded.Single(d => d.Format == "Int32").Value); // 0x80004366

        c.WordsText = "12345";
        Assert.NotNull(c.DecodeError);
        Assert.Empty(c.Decoded);
    }

    [Fact]
    public void Checksums_match_known_frames()
    {
        // read 10 holding registers from slave 1: CRC is C5 CD
        var c = new ConverterViewModel { ChecksumInput = "01 03 00 00 00 0A" };
        Assert.StartsWith("0xCDC5", c.Crc16Text);
        Assert.Contains("append C5 CD", c.Crc16Text);
        Assert.StartsWith("0xF2", c.LrcText);
        Assert.Equal("0x0E", c.Sum8Text);
        Assert.Equal("0x08", c.Xor8Text);
        Assert.Equal(6, c.ByteCount);

        c.ChecksumInput = "01 03 00 00 00 0A C5 CD";
        Assert.StartsWith("Ends with a correct CRC16", c.FrameCheck);
        c.ChecksumInput = "01 03 00 00 00 0A C5 CE";
        Assert.StartsWith("No valid CRC16 at the end", c.FrameCheck);
        Assert.EndsWith("they should be C5 CD)", c.FrameCheck);

        c.ChecksumInput = ":01030000000AF2";
        Assert.Equal("ASCII frame: LRC F2 is correct", c.FrameCheck);
        c.ChecksumInput = ":01030000000AF3";
        Assert.Contains("expected F2", c.FrameCheck);

        c.ChecksumInput = "zz";
        Assert.NotNull(c.ChecksumError);

        c.ChecksumIsText = true;
        c.ChecksumInput = "AB";
        Assert.Equal("0x83", c.Sum8Text); // 0x41 + 0x42
        Assert.Null(c.FrameCheck);
    }

    [Fact]
    public void Serial_timing_of_a_full_read()
    {
        // 125 registers: 255 bytes; at 9600 8N1 that is 255 × 10 / 9600 s = 265.6 ms
        int bytes = SerialTiming.ReadResponseBytes(PollFunction.HoldingRegisters, 125);
        Assert.Equal(255, bytes);
        double wire = SerialTiming.WireMs(bytes, SerialTiming.BitsPerChar(8, System.IO.Ports.Parity.None, System.IO.Ports.StopBits.One), 9600);
        Assert.Equal(265.6, wire, 1);
        Assert.Equal(11, SerialTiming.BitsPerChar(8, System.IO.Ports.Parity.Even, System.IO.Ports.StopBits.One));
        Assert.Equal(552, SerialTiming.MinTimeoutMs(wire));
        Assert.Equal(6, SerialTiming.ReadResponseBytes(PollFunction.Coils, 8));
        Assert.Equal(511, SerialTiming.AsciiChars(255));
    }

    [Fact]
    public void Send_packet_builds_the_newer_function_codes()
    {
        var conn = new Gekpull.ViewModels.ConnectionViewModel("C") { ConnectionKind = ConnectionKind.RtuSerial };
        var pb = new Gekpull.ViewModels.PacketBuilderViewModel(conn);
        pb.Protocol = FrameProtocol.Rtu;
        pb.SlaveId = 1;
        pb.SelectedFunction = pb.Functions.First(f => f.Code == 22);
        pb.Address = 4;
        pb.ValuesText = "0x00F2 0x0025";
        Assert.StartsWith("01 16 00 04 00 F2 00 25", pb.HexText);
        Assert.False(pb.PreviewProblem, pb.PreviewDecoded);

        pb.SelectedFunction = pb.Functions.First(f => f.Code == 43);
        Assert.Equal(1, pb.Quantity); // read code defaults to basic
        Assert.StartsWith("01 2B 0E 01", pb.HexText);

        pb.SelectedFunction = pb.Functions.First(f => f.Code == 20);
        pb.ValuesText = "";
        Assert.True(pb.PreviewProblem);
        Assert.Contains("value", pb.PreviewDecoded);
    }
}
