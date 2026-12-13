using System;
using System.IO;
using System.IO.Ports;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Gekpull.Models;

namespace Gekpull.Services;

/// <summary>The settings a serial pass-through capture was made with: the device port, how bytes were sent to it, and the application side.</summary>
public sealed record SerialPassCaptureSettings(string PortName, int BaudRate, Parity Parity, int DataBits, StopBits StopBits,
    FrameProtocol Framing, RtsControl Rts = RtsControl.Off, string? ApplicationPort = null);

/// <summary>
/// A saved Serial Pass-through session (spec 14 CAP-3, SE-1; <c>*.gekpull-serialcapture</c>, JSON). Its chunks are Bus
/// Monitor chunks (<see cref="CaptureChunk"/>) tagged with the two-port tap's sides: <see cref="BusPort.A"/> = from the
/// application (requests), <see cref="BusPort.B"/> = from the device (responses), so the same splitting and pairing
/// (<see cref="BusCapture.Split"/>) decodes it again. <see cref="Kind"/> tells it apart from the other capture files.
/// </summary>
public sealed record SerialPassCaptureFile(int Version, DateTimeOffset Started, SerialPassCaptureSettings Settings, CaptureChunk[] Chunks,
    string? App = null, string? Kind = null)
{
    public const int CurrentVersion = 1;
    public const string Extension = ".gekpull-serialcapture";
    public const string KindName = "serial-pass-through";

    public async Task SaveAsync(string path)
    {
        await using var stream = File.Create(path);
        await JsonSerializer.SerializeAsync(stream, this with { Kind = KindName }, SerialPassCaptureJson.Default.SerialPassCaptureFile);
    }

    public static async Task<SerialPassCaptureFile> LoadAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        var c = await JsonSerializer.DeserializeAsync(stream, SerialPassCaptureJson.Default.SerialPassCaptureFile)
            ?? throw new InvalidDataException("The file is empty.");
        if (c.Kind != KindName || c.Chunks is null || c.Settings is null)
            throw new InvalidDataException("This is not a Gekpull serial pass-through capture.");
        if (c.Version > CurrentVersion)
            throw new InvalidDataException($"The capture was saved by a newer Gekpull (format {c.Version}).");
        return c;
    }
}

[JsonSourceGenerationOptions(UseStringEnumConverter = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SerialPassCaptureFile))]
internal partial class SerialPassCaptureJson : JsonSerializerContext;
