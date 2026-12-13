using System.IO.Ports;
using Avalonia.Data.Converters;
using Gekpull.Models;
using Gekpull.ViewModels;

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
        Simulator.SimTransport.Tcp => "Modbus TCP",
        Simulator.SimTransport.Udp => "Modbus UDP",
        Simulator.SimTransport.Rtu => "Modbus RTU (serial)",
        Simulator.SimTransport.Ascii => "Modbus ASCII (serial)",
        Simulator.SimTransport.RtuOverTcp => "RTU over TCP",
        Simulator.SimTransport.RtuOverUdp => "RTU over UDP",
        RtsControl.Off => "Off (adapter switches)",
        RtsControl.HighWhileSending => "High while sending",
        RtsControl.LowWhileSending => "Low while sending",
        MonitorDirectionFilter.All => "All frames",
        MonitorDirectionFilter.Requests => "Requests",
        MonitorDirectionFilter.Responses => "Responses",
        Services.BusTapMode.Bus => "Bus (one port)",
        Services.BusTapMode.TwoPort => "Two-port tap (A/B)",
        FrameProtocol.Rtu => "RTU (CRC16)",
        FrameProtocol.Ascii => "ASCII (LRC)",
        FrameProtocol.Tcp => "Modbus TCP (MBAP)",
        null => "",
        _ => value.ToString() ?? "",
    };

    public static readonly IValueConverter Converter = new FuncValueConverter<object?, string>(Of);
}
