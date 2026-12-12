using System.IO.Ports;

namespace Gekpull.Models;

/// <summary>How the master reaches the slave.</summary>
public enum ConnectionKind
{
    /// <summary>Modbus RTU over a serial port (binary frames, CRC16).</summary>
    RtuSerial,
    /// <summary>Modbus ASCII over a serial port (':' ... CRLF, LRC).</summary>
    AsciiSerial,
    /// <summary>Modbus TCP (MBAP header, no checksum), port 502 by default.</summary>
    Tcp,
    /// <summary>Modbus UDP: the MBAP frame of Modbus TCP, one per UDP datagram, port 502 by default.</summary>
    Udp,
    /// <summary>RTU frames inside a raw TCP socket (serial-to-Ethernet gateways such as USR-TCP232 or Moxa).</summary>
    RtuOverTcp,
    /// <summary>RTU frames inside UDP datagrams.</summary>
    RtuOverUdp,
}

/// <summary>The framing of the bytes on the wire, which decides checksum and header handling.</summary>
public enum FrameProtocol { Rtu, Ascii, Tcp }

/// <summary>RS-485 direction control by RTS, for adapters without automatic direction switching (spec 14 §8, MT-4).</summary>
public enum RtsControl
{
    /// <summary>RTS is left alone (the adapter switches direction itself).</summary>
    Off,
    /// <summary>RTS high while a frame is sent, low to receive (the usual wiring).</summary>
    HighWhileSending,
    /// <summary>RTS low while a frame is sent, high to receive (inverted adapters).</summary>
    LowWhileSending,
}

/// <summary>Modbus read function used by a poll.</summary>
public enum PollFunction : byte
{
    Coils = 1,
    DiscreteInputs = 2,
    HoldingRegisters = 3,
    InputRegisters = 4,
}

/// <summary>
/// Immutable description of a connection. Serial fields are used by the serial kinds, Host/TcpPort by the network kinds.
/// </summary>
public sealed record ConnectionSettings(
    ConnectionKind Kind,
    string? PortName = null,
    int BaudRate = 9600,
    Parity Parity = Parity.None,
    int DataBits = 8,
    StopBits StopBits = StopBits.One,
    string? Host = null,
    int TcpPort = 502,
    int InterFrameDelayMs = 0,
    RtsControl Rts = RtsControl.Off)
{
    /// <summary>
    /// Slave 0 is a broadcast on serial lines (RTU/ASCII, also tunnelled over TCP/UDP): nobody answers.
    /// Over Modbus TCP/UDP unit 0 is an ordinary address that many devices answer.
    /// </summary>
    public bool IsBroadcast(byte slave) => slave == 0 && Framing != FrameProtocol.Tcp;

    public static ConnectionSettings Serial(string portName, int baudRate, Parity parity = Parity.None, int dataBits = 8,
        StopBits stopBits = StopBits.One, bool ascii = false) =>
        new(ascii ? ConnectionKind.AsciiSerial : ConnectionKind.RtuSerial, portName, baudRate, parity, dataBits, stopBits);

    public static ConnectionSettings Network(ConnectionKind kind, string host, int port = 502) =>
        new(kind, Host: host, TcpPort: port);

    public bool IsSerial => Kind is ConnectionKind.RtuSerial or ConnectionKind.AsciiSerial;

    public FrameProtocol Framing => Kind switch
    {
        ConnectionKind.AsciiSerial => FrameProtocol.Ascii,
        ConnectionKind.Tcp or ConnectionKind.Udp => FrameProtocol.Tcp,
        _ => FrameProtocol.Rtu,
    };

    /// <summary>e.g. "RTU /dev/cu.usbserial 9600 8N1" or "TCP 192.168.1.10:502".</summary>
    public string Describe() => Kind switch
    {
        ConnectionKind.RtuSerial or ConnectionKind.AsciiSerial =>
            $"{(Kind == ConnectionKind.RtuSerial ? "RTU" : "ASCII")} {PortName} {BaudRate} {SerialFormat}{RtsText(Rts)}",
        ConnectionKind.Tcp => $"TCP {Host}:{TcpPort}",
        ConnectionKind.Udp => $"UDP {Host}:{TcpPort}",
        ConnectionKind.RtuOverTcp => $"RTU over TCP {Host}:{TcpPort}",
        _ => $"RTU over UDP {Host}:{TcpPort}",
    };

    /// <summary>e.g. "8N1", "7E1", "8N2".</summary>
    public string SerialFormat => $"{DataBits}{Parity.ToString()[0]}{StopBitsText(StopBits)}";

    /// <summary>" · RTS" or " · RTS inverted" when direction control is on.</summary>
    public static string RtsText(RtsControl r) => r switch
    {
        RtsControl.HighWhileSending => " · RTS",
        RtsControl.LowWhileSending => " · RTS inverted",
        _ => "",
    };

    public static string StopBitsText(StopBits s) => s switch
    {
        StopBits.OnePointFive => "1.5",
        StopBits.Two => "2",
        StopBits.None => "0",
        _ => "1",
    };
}
