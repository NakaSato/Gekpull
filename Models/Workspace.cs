using System.IO;
using System.IO.Ports;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Gekpull.Simulator;

namespace Gekpull.Models;

/// <summary>
/// A saved workspace (*.gekpull.json): connections, their polls and every register's display settings.
/// Live state (values, counters, open/closed) is not saved; a loaded workspace starts disconnected.
/// Bump <see cref="CurrentVersion"/> when the format changes incompatibly. New members are optional with a default,
/// so older files still load and older versions ignore what they don't know.
/// </summary>
public sealed record Workspace(int Version, WorkspaceConnection[] Connections, WorkspaceSimulator? Simulator = null, WorkspaceScript[]? Scripts = null,
    AddressMode AddressMode = AddressMode.Protocol, WorkspaceChartSeries[]? Chart = null,
    WorkspaceSimulator[]? MoreSimulators = null, WorkspaceLayout? Layout = null, WorkspaceMonitor? Monitor = null,
    WorkspacePassThrough? PassThrough = null, WorkspaceSerialPassThrough? SerialPassThrough = null)
{
    public const int CurrentVersion = 1;
    public const string Extension = ".gekpull.json";

    public static async Task<Workspace> LoadAsync(string path)
    {
        await using var s = File.OpenRead(path);
        var ws = await JsonSerializer.DeserializeAsync(s, WorkspaceJson.Default.Workspace)
                 ?? throw new InvalidDataException("The file is empty.");
        if (ws.Version > CurrentVersion)
            throw new InvalidDataException($"Saved by a newer Gekpull (workspace version {ws.Version}).");
        return ws;
    }

    public async Task SaveAsync(string path)
    {
        // write to a temp file first so a failed save never truncates the old workspace
        var tmp = path + ".tmp";
        await using (var s = File.Create(tmp))
            await JsonSerializer.SerializeAsync(s, this, WorkspaceJson.Default.Workspace);
        File.Move(tmp, path, overwrite: true);
    }
}

public sealed record WorkspaceConnection(
    string Name, ConnectionKind Kind, string? PortName, int BaudRate, Parity Parity, int DataBits, StopBits StopBits,
    string Host, int TcpPort, int TimeoutMs, WorkspacePoll[] Polls, int InterFrameDelayMs = 0, bool ReadOnly = false, RtsControl Rts = RtsControl.Off);

public sealed record WorkspacePoll(
    string Name, byte SlaveId, PollFunction Function, ushort StartAddress, ushort Count, int IntervalMs, bool IsActive,
    WorkspaceRegister[] Registers, bool GroupRows = false);

/// <summary>Display settings of one register; only registers that differ from the defaults are saved.</summary>
public sealed record WorkspaceRegister(
    ushort Address, string? Alias = null, string? Unit = null, DataFormat Format = DataFormat.UInt16,
    ByteOrder ByteOrder = ByteOrder.ABCD, double Scale = 1, double Offset = 0, int? Decimals = null,
    double? AlarmLow = null, double? AlarmHigh = null,
    string? Comment = null, string? Foreground = null, string? Background = null, string? Group = null,
    int? Length = null);

/// <summary>The slave simulator: transport, slaves and their registers. Absent in files saved before 0.3; then the simulator is left as it is.</summary>
public sealed record WorkspaceSimulator(
    SimTransport Transport, string BindAddress, int TcpPort, string? PortName, int BaudRate, Parity Parity, int DataBits,
    StopBits StopBits, bool Running, WorkspaceSimSlave[] Slaves, string? Name = null, RtsControl Rts = RtsControl.Off);

/// <summary>The bus monitor's port settings (spec 14); the capture itself is not saved.</summary>
public sealed record WorkspaceMonitor(string? PortName, int BaudRate = 9600, Parity Parity = Parity.None, int DataBits = 8,
    StopBits StopBits = StopBits.One, FrameProtocol Framing = FrameProtocol.Rtu,
    Gekpull.Services.BusTapMode Mode = Gekpull.Services.BusTapMode.Bus, string? PortNameB = null);

/// <summary>The TCP pass-through's settings (spec 14 CAP-4); what it relayed is not saved.</summary>
public sealed record WorkspacePassThrough(string BindAddress, int ListenPort, string TargetHost, int TargetPort,
    FrameProtocol Framing = FrameProtocol.Tcp);

/// <summary>
/// The serial pass-through's settings (spec 14 CAP-3): the device port and how to talk to it, and the application side
/// (a pty Gekpull creates, or Gekpull's end of a virtual pair such as com0com). What it relayed is not saved.
/// </summary>
public sealed record WorkspaceSerialPassThrough(string? DevicePort, int BaudRate = 9600, Parity Parity = Parity.None, int DataBits = 8,
    StopBits StopBits = StopBits.One, FrameProtocol Framing = FrameProtocol.Rtu, RtsControl Rts = RtsControl.Off,
    bool UsePty = true, string? ApplicationPort = null);

/// <summary>One simulated slave. Coils and discrete inputs are saved as the addresses that are on.</summary>
public sealed record WorkspaceSimSlave(
    byte UnitId, int RegisterCount, WorkspaceSimRegister[] Holding, WorkspaceSimRegister[] Input,
    int[]? Coils = null, int[]? DiscreteInputs = null, SlaveIdentity? Identity = null, SlaveFaults? Faults = null);

/// <summary>A simulator register that isn't all defaults: its raw word, how it's shown, and its generator.</summary>
public sealed record WorkspaceSimRegister(
    ushort Address, ushort Raw = 0, string? Name = null, DataFormat Format = DataFormat.UInt16,
    ByteOrder ByteOrder = ByteOrder.ABCD, GeneratorSettings? Generator = null, int? Length = null,
    string? Comment = null, string? Foreground = null, string? Background = null);

/// <summary>A register plotted on the Graph page, by connection and poll name.</summary>
public sealed record WorkspaceChartSeries(string Connection, string Poll, ushort Address, bool RightAxis = false);

/// <summary>Open document tabs (in order), the active one, and the main window. Absent: open the first poll.</summary>
public sealed record WorkspaceLayout(WorkspaceDocument[] Documents, int Active = 0, WorkspaceWindow? Window = null);

/// <summary>
/// One open tab. Kind: Poll (Connection + Name), Simulator (Name), Graph, Traffic, Scripts, Converter,
/// DeviceFunctions and Scanner (Connection). Matched by names on load; a tab whose target is gone is skipped.
/// </summary>
public sealed record WorkspaceDocument(string Kind, string? Connection = null, string? Name = null);

/// <summary>Main window size and place (device-independent pixels), and the width of the connection tree.</summary>
public sealed record WorkspaceWindow(double Width, double Height, int? X = null, int? Y = null, bool Maximized = false,
    double? TreeWidth = null);

/// <summary>A JavaScript script from the Scripts tab.</summary>
public sealed record WorkspaceScript(string Name, string Code);

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Workspace))]
internal partial class WorkspaceJson : JsonSerializerContext;
