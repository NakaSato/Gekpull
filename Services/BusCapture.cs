using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gekpull.Models;

namespace Gekpull.Services;

/// <summary>
/// One chunk as the port delivered it: microseconds since the capture started, its bytes (hex), and the port it came
/// from (a two-port tap's A or B; left out of the file for the one bus port, so single-port files are unchanged).
/// </summary>
public sealed record CaptureChunk(long Us, string Hex,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] BusPort Port = BusPort.Bus);

/// <summary>
/// A control-line change heard during the capture (spec 14 V-4): microseconds since the start, the line, its new level
/// (a ring on RI is a pulse, always true) and the port (left out for the one bus port, like <see cref="CaptureChunk.Port"/>).
/// </summary>
public sealed record CaptureLineChange(long Us, ControlLine Line, bool State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] BusPort Port = BusPort.Bus);

/// <summary>The port settings a capture was made with; <see cref="PortB"/> is set for a two-port tap (CAP-2).</summary>
public sealed record CaptureSettings(string PortName, int BaudRate, Parity Parity, int DataBits, StopBits StopBits, FrameProtocol Framing,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PortB = null);

/// <summary>
/// A saved Bus Monitor session (spec 14 SE-1, <c>*.gekpull-capture</c>, JSON): the settings and every raw chunk with its
/// time, not the decoded frames, so a capture can be split and decoded again offline, with RTU or ASCII.
/// <see cref="ControlLines"/> holds the control-line changes; left out when there were none, so such files are unchanged.
/// </summary>
public sealed record BusCaptureFile(int Version, DateTimeOffset Started, CaptureSettings Settings, CaptureChunk[] Chunks, string? App = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CaptureLineChange[]? ControlLines = null)
{
    public const int CurrentVersion = 1;
    public const string Extension = ".gekpull-capture";

    public async System.Threading.Tasks.Task SaveAsync(string path)
    {
        await using var stream = File.Create(path);
        await JsonSerializer.SerializeAsync(stream, this, CaptureJson.Default.BusCaptureFile);
    }

    public static async System.Threading.Tasks.Task<BusCaptureFile> LoadAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        var c = await JsonSerializer.DeserializeAsync(stream, CaptureJson.Default.BusCaptureFile)
            ?? throw new InvalidDataException("The file is empty.");
        if (c.Version > CurrentVersion)
            throw new InvalidDataException($"The capture was saved by a newer Gekpull (format {c.Version}).");
        if (c.Chunks is null || c.Settings is null)
            throw new InvalidDataException("This is not a Gekpull capture.");
        return c;
    }
}

[JsonSourceGenerationOptions(UseStringEnumConverter = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(BusCaptureFile))]
internal partial class CaptureJson : JsonSerializerContext;

/// <summary>Turning captured chunks back into frames, and writing frames out as PCAP and CSV (spec 14 SE-1, SE-3, SE-4).</summary>
public static class BusCapture
{
    /// <summary>Stopwatch ticks for a time in microseconds since the capture began (the splitter works in ticks).</summary>
    public static long Ticks(long us) => (long)((Int128)us * Stopwatch.Frequency / 1_000_000);

    /// <summary>128-bit intermediate: with a 1 GHz Stopwatch (macOS, Linux) ticks × 10⁶ overflows a long after 2.5 hours.</summary>
    public static long Microseconds(long ticks) => (long)((Int128)ticks * 1_000_000 / Stopwatch.Frequency);

    /// <summary>
    /// Splits saved chunks again with <paramref name="framing"/>; frame ticks count from the capture's start (0). Chunks
    /// tagged A / B (a two-port tap) go through <see cref="BusTapMerger"/>, so they keep their directions.
    /// </summary>
    public static List<BusFrame> Split(IReadOnlyList<CaptureChunk> chunks, FrameProtocol framing, int baud, double bitsPerChar,
        Action<byte>? noResponse = null)
    {
        double silenceMs = BusFrameSplitter.SilenceMs(baud, bitsPerChar, BusMonitorService.SilenceFloorMs);
        if (chunks.Any(c => c.Port != BusPort.Bus))
        {
            var merger = new BusTapMerger(framing, Ticks((long)(silenceMs * 1000)));
            if (noResponse is not null)
                merger.NoResponse += noResponse;
            var merged = new List<BusFrame>();
            foreach (var c in chunks)
            {
                long t = Ticks(c.Us);
                // what the live session's idle calls would have ended before this chunk arrived
                merged.AddRange(merger.Idle(t));
                merged.AddRange(merger.Add(c.Port == BusPort.B ? BusPort.B : BusPort.A, Convert.FromHexString(c.Hex), t));
            }
            merged.AddRange(merger.Flush());
            return merged;
        }
        var splitter = new BusFrameSplitter(framing, Ticks((long)(silenceMs * 1000)));
        if (noResponse is not null)
            splitter.NoResponse += noResponse;
        var frames = new List<BusFrame>();
        foreach (var c in chunks)
            frames.AddRange(splitter.Add(Convert.FromHexString(c.Hex), Ticks(c.Us)));
        frames.AddRange(splitter.Flush());
        return frames;
    }

    /// <summary>
    /// PCAP (classic, microsecond timestamps) with link type DLT_USER0 (147). In Wireshark, map it to the RTU dissector
    /// once: Preferences → Protocols → DLT_USER → Edit → User 0 (DLT=147), payload protocol <c>mbrtu</c>.
    /// Garbage is left out; frames with a bad checksum are kept (Wireshark flags them).
    /// </summary>
    public static void WritePcap(Stream to, IEnumerable<BusFrame> frames, DateTimeOffset started, long startTicks)
    {
        Span<byte> h = stackalloc byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(h, 0xA1B2C3D4);
        BinaryPrimitives.WriteUInt16LittleEndian(h[4..], 2);
        BinaryPrimitives.WriteUInt16LittleEndian(h[6..], 4);
        BinaryPrimitives.WriteInt32LittleEndian(h[8..], 0);       // thiszone
        BinaryPrimitives.WriteUInt32LittleEndian(h[12..], 0);     // sigfigs
        BinaryPrimitives.WriteUInt32LittleEndian(h[16..], 65535); // snaplen
        BinaryPrimitives.WriteUInt32LittleEndian(h[20..], LinkTypeUser0);
        to.Write(h);
        long epochUs = started.ToUnixTimeMilliseconds() * 1000;
        Span<byte> r = stackalloc byte[16];
        foreach (var f in frames)
        {
            if (f.Kind == BusFrameKind.Garbage)
                continue;
            long us = epochUs + Microseconds(f.StartTicks - startTicks);
            BinaryPrimitives.WriteUInt32LittleEndian(r, (uint)(us / 1_000_000));
            BinaryPrimitives.WriteUInt32LittleEndian(r[4..], (uint)(us % 1_000_000));
            BinaryPrimitives.WriteUInt32LittleEndian(r[8..], (uint)f.Data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(r[12..], (uint)f.Data.Length);
            to.Write(r);
            to.Write(f.Data);
        }
    }

    public const uint LinkTypeUser0 = 147;

    public const string CsvHeader = "Time,Seconds,Direction,Slave,Function,Response ms,Problem,Hex,Decoded";

    /// <summary>One CSV line per shown frame: wall-clock time, seconds since start, direction, slave, function, response time, hex, decoding.</summary>
    public static string CsvLine(DateTimeOffset started, string seconds, string dir, BusFrame f, bool problem, string hex, string decoded)
    {
        var inv = CultureInfo.InvariantCulture;
        double s = double.Parse(seconds, inv);
        return string.Join(',',
            (started + TimeSpan.FromSeconds(s)).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.ffff", inv),
            seconds, dir,
            f.Slave?.ToString(inv) ?? "",
            f.Function?.ToString(inv) ?? "",
            f.ResponseMs?.ToString("0.0", inv) ?? "",
            problem ? "yes" : "",
            Cell(hex), Cell(decoded));
    }

    /// <summary>A CSV cell: quoted when needed; text a spreadsheet would run as a formula starts with '.</summary>
    public static string Cell(string s)
    {
        if (s.Length > 0 && "=+-@\t\r".Contains(s[0]))
            s = "'" + s;
        return s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }

    /// <summary>Hex for a chunk, as saved.</summary>
    public static string Hex(ReadOnlySpan<byte> data) => Convert.ToHexString(data);

    internal static Encoding Utf8 => new UTF8Encoding(false);
}
