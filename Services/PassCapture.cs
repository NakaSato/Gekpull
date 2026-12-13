using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Gekpull.Models;

namespace Gekpull.Services;

/// <summary>
/// One relayed chunk as a socket delivered it: microseconds since the capture started, the application connection it
/// belongs to (#1, #2, …), its side (true: from the application, i.e. requests) and its bytes (hex).
/// </summary>
public sealed record PassCaptureChunk(long Us, int Client, bool FromApplication, string Hex);

/// <summary>The relay settings a pass-through capture was made with.</summary>
public sealed record PassCaptureSettings(string BindAddress, int ListenPort, string TargetHost, int TargetPort, FrameProtocol Framing);

/// <summary>
/// A saved TCP Pass-through session (spec 14 CAP-4, SE-1; <c>*.gekpull-tcpcapture</c>, JSON), the sibling of the Bus
/// Monitor's <see cref="BusCaptureFile"/>: the relay settings and every raw chunk with its time, connection and side,
/// so it can be split and decoded again offline as Modbus TCP or RTU over TCP. <see cref="Kind"/> tells the two kinds
/// of capture apart (a Bus Monitor file has none, so it is refused here, and this one has no serial settings there).
/// </summary>
public sealed record PassCaptureFile(int Version, DateTimeOffset Started, PassCaptureSettings Settings, PassCaptureChunk[] Chunks,
    string? App = null, string? Kind = null)
{
    public const int CurrentVersion = 1;
    public const string Extension = ".gekpull-tcpcapture";
    public const string KindName = "tcp-pass-through";

    public async Task SaveAsync(string path)
    {
        await using var stream = File.Create(path);
        await JsonSerializer.SerializeAsync(stream, this with { Kind = KindName }, PassCaptureJson.Default.PassCaptureFile);
    }

    public static async Task<PassCaptureFile> LoadAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        var c = await JsonSerializer.DeserializeAsync(stream, PassCaptureJson.Default.PassCaptureFile)
            ?? throw new InvalidDataException("The file is empty.");
        if (c.Kind != KindName || c.Chunks is null || c.Settings is null)
            throw new InvalidDataException("This is not a Gekpull TCP pass-through capture.");
        if (c.Version > CurrentVersion)
            throw new InvalidDataException($"The capture was saved by a newer Gekpull (format {c.Version}).");
        return c;
    }
}

[JsonSourceGenerationOptions(UseStringEnumConverter = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PassCaptureFile))]
internal partial class PassCaptureJson : JsonSerializerContext;

/// <summary>CSV for pass-through frames (spec 14 SE-3); PCAP goes through <see cref="BusCapture.WritePcap"/>.</summary>
public static class PassCapture
{
    public const string CsvHeader = "Time,Seconds,Connection,Direction,Unit,Function,Response ms,Problem,Hex,Decoded";

    /// <summary>One CSV line per shown frame: wall-clock time, seconds since start, connection, direction, unit, function, response time, hex, decoding.</summary>
    public static string CsvLine(DateTimeOffset started, MonitorLineData l)
    {
        var inv = CultureInfo.InvariantCulture;
        double s = double.Parse(l.Seconds, inv);
        return string.Join(',',
            (started + TimeSpan.FromSeconds(s)).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.ffff", inv),
            l.Seconds,
            l.Client.ToString(inv),
            l.Dir,
            l.Frame.Slave?.ToString(inv) ?? "",
            l.Frame.Function?.ToString(inv) ?? "",
            l.Frame.ResponseMs?.ToString("0.0", inv) ?? "",
            l.Problem ? "yes" : "",
            BusCapture.Cell(l.Hex), BusCapture.Cell(l.Decoded));
    }

    /// <summary>What a CSV line needs from a shown frame.</summary>
    public sealed record MonitorLineData(string Seconds, int Client, string Dir, BusFrame Frame, bool Problem, string Hex, string Decoded);

    /// <summary>The Wireshark dissector to map DLT_USER 147 to for this framing.</summary>
    public static string Dissector(FrameProtocol framing) => framing == FrameProtocol.Tcp ? "mbtcp" : "mbrtu";
}
