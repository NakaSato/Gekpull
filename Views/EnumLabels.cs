using System.IO.Ports;
using Avalonia.Data.Converters;
using Gekpull.Models;

namespace Gekpull.Views;

/// <summary>Display names for enums shown in combo boxes.</summary>
public static class EnumLabels
{
    public static string Of(object? value) => value switch
    {
        ConnectionKind.RtuSerial => "Modbus RTU (serial)",
        ConnectionKind.AsciiSerial => "Modbus ASCII (serial)",
        ConnectionKind.Tcp => "Modbus TCP",
        ConnectionKind.Udp => "Modbus UDP",
        ConnectionKind.RtuOverTcp => "RTU over TCP",
        ConnectionKind.RtuOverUdp => "RTU over UDP",
        PollFunction.Coils => "01 Coils",
        PollFunction.DiscreteInputs => "02 Discrete Inputs",
        PollFunction.HoldingRegisters => "03 Holding Registers",
        PollFunction.InputRegisters => "04 Input Registers",
        StopBits s => ConnectionSettings.StopBitsText(s),
        FrameProtocol.Rtu => "RTU (CRC16)",
        FrameProtocol.Ascii => "ASCII (LRC)",
        FrameProtocol.Tcp => "TCP (MBAP)",
        null => "",
        _ => value.ToString() ?? "",
    };

    public static readonly IValueConverter Converter = new FuncValueConverter<object?, string>(Of);
}
