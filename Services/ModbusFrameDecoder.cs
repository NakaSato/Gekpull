using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Gekpull.Models;

namespace Gekpull.Services;

/// <summary>What a request asked for, kept so the matching response can be interpreted.</summary>
public sealed record ModbusRequestInfo(byte Slave, byte Function, ushort Address, ushort Quantity, ushort? TransactionId = null);

/// <summary>
/// Result of decoding one frame.
/// Check: checksum/header verdict ("CRC OK", "LRC ERROR ...", "MBAP OK · TID 1"). Summary: the decoded PDU.
/// Request: set when the frame was a well-formed request, so the caller can pass it back for the response.
/// </summary>
public sealed record DecodedFrame(
    FrameProtocol Protocol,
    string Check,
    string Summary,
    bool IsProblem,
    byte? Slave = null,
    byte? Function = null,
    bool IsException = false,
    ModbusRequestInfo? Request = null)
{
    public string Text => Summary.Length == 0 ? Check : $"{Check} · {Summary}";
}

/// <summary>
/// Pure functions that understand Modbus RTU (CRC16), ASCII (':' ... CRLF, LRC) and TCP (MBAP) frames,
/// and decode the PDU of FC01/02/03/04/05/06/15/16 requests and responses, plus exception responses.
/// </summary>
public static class ModbusFrameDecoder
{
    private const int MaxShownValues = 16;

    // ---------- checksums ----------

    /// <summary>Modbus CRC16 (poly 0xA001, init 0xFFFF). Sent low byte first.</summary>
    public static ushort Crc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (ushort)(crc >> 1 ^ 0xA001) : (ushort)(crc >> 1);
        }
        return crc;
    }

    /// <summary>Modbus ASCII LRC: two's complement of the 8-bit sum of the binary bytes (address + PDU).</summary>
    public static byte Lrc(ReadOnlySpan<byte> data)
    {
        byte sum = 0;
        foreach (byte b in data)
            sum += b;
        return (byte)-sum;
    }

    // ---------- names ----------

    public static string FunctionName(byte fc) => (fc & 0x7F) switch
    {
        1 => "Read Coils",
        2 => "Read Discrete Inputs",
        3 => "Read Holding Registers",
        4 => "Read Input Registers",
        5 => "Write Single Coil",
        6 => "Write Single Register",
        15 => "Write Multiple Coils",
        16 => "Write Multiple Registers",
        7 => "Read Exception Status",
        8 => "Diagnostics",
        11 => "Get Comm Event Counter",
        12 => "Get Comm Event Log",
        20 => "Read File Record",
        21 => "Write File Record",
        24 => "Read FIFO Queue",
        17 => "Report Server ID",
        22 => "Mask Write Register",
        23 => "Read/Write Multiple Registers",
        43 => "Read Device Identification",
        var f => $"FC{f:D2}",
    };

    /// <summary>One-line error text; NModbus slave exceptions become "Slave exception 2: Illegal Data Address".</summary>
    public static string ErrorText(Exception ex) => ex is NModbus.SlaveException se
        ? $"Slave exception {se.SlaveExceptionCode}: {ExceptionName(se.SlaveExceptionCode)}"
        : ex.Message.ReplaceLineEndings(" ");

    public static string ExceptionName(byte code) => code switch
    {
        1 => "Illegal function",
        2 => "Illegal data address",
        3 => "Illegal data value",
        4 => "Slave device failure",
        5 => "Acknowledge",
        6 => "Slave device busy",
        8 => "Memory parity error",
        10 => "Gateway path unavailable",
        11 => "Gateway target failed to respond",
        _ => "Unknown",
    };

    // ---------- framing ----------

    /// <summary>Guess the framing of a frame whose protocol is unknown.</summary>
    public static FrameProtocol Detect(ReadOnlySpan<byte> d)
    {
        if (d.Length > 0 && d[0] == (byte)':')
            return FrameProtocol.Ascii;
        if (d.Length >= 8 && d[2] == 0 && d[3] == 0 && (d[4] << 8 | d[5]) == d.Length - 6)
            return FrameProtocol.Tcp;
        return FrameProtocol.Rtu;
    }

    /// <summary>
    /// Total length of the response frame that starts with <paramref name="rx"/>, if it can be told from the bytes received so far
    /// (null = not yet known, or unknown function). For ASCII: the length up to and including CRLF once it has arrived.
    /// </summary>
    public static int? ExpectedResponseLength(FrameProtocol p, ReadOnlySpan<byte> rx)
    {
        switch (p)
        {
            case FrameProtocol.Tcp:
                return rx.Length >= 6 ? 6 + (rx[4] << 8 | rx[5]) : null;
            case FrameProtocol.Ascii:
                for (int i = 1; i < rx.Length; i++)
                    if (rx[i - 1] == '\r' && rx[i] == '\n')
                        return i + 1;
                return null;
            default:
                if (rx.Length < 2)
                    return null;
                byte fc = rx[1];
                if ((fc & 0x80) != 0)
                    return 5;
                return fc switch
                {
                    1 or 2 or 3 or 4 or 17 or 20 or 21 or 23 => rx.Length >= 3 ? 3 + rx[2] + 2 : null,
                    7 => 5,
                    24 => rx.Length >= 4 ? 6 + (rx[2] << 8 | rx[3]) : null,
                    5 or 6 or 11 or 15 or 16 => 8,
                    8 => rx.Length >= 4 ? (rx[2] << 8 | rx[3]) == 0 ? null : 8 : null, // sub 0 echoes any length: wait for silence
                    22 => 10,
                    43 => DeviceIdResponseLength(rx),
                    _ => null,
                };
        }
    }

    /// <summary>FC43/14 has no byte count: walk the objects received so far (RTU: address, PDU, CRC).</summary>
    private static int? DeviceIdResponseLength(ReadOnlySpan<byte> rx)
    {
        if (rx.Length < 8)
            return null;
        int pos = 8; // address, 2B, 0E, code, conformity, more, next, count
        for (int i = 0; i < rx[7]; i++)
        {
            if (rx.Length < pos + 2)
                return null;
            pos += 2 + rx[pos + 1];
        }
        return pos + 2;
    }

    /// <summary>
    /// Total length of the RTU request that starts with <paramref name="rx"/> (address, PDU, CRC), if the bytes so far
    /// tell it; null = not yet known, or a function whose length can't be told (then the line going quiet ends it).
    /// </summary>
    public static int? ExpectedRequestLength(ReadOnlySpan<byte> rx)
    {
        if (rx.Length < 2)
            return null;
        return rx[1] switch
        {
            1 or 2 or 3 or 4 or 5 or 6 or 8 => 8,
            7 or 11 or 17 => 4,
            24 => 6,
            20 or 21 => rx.Length >= 3 ? 5 + rx[2] : null,
            15 or 16 => rx.Length >= 7 ? 9 + rx[6] : null,
            22 => 10,
            23 => rx.Length >= 11 ? 13 + rx[10] : null,
            43 => 7,
            _ => null,
        };
    }

    /// <summary>
    /// Splits a frame into address + PDU after checking its checksum or header.
    /// Returns false with a problem message when the frame is unusable.
    /// </summary>
    public static bool TryUnwrap(FrameProtocol p, ReadOnlySpan<byte> d, out byte slave, out byte[] pdu,
        out string check, out bool checkProblem, out ushort? transactionId)
    {
        slave = 0;
        pdu = [];
        transactionId = null;
        checkProblem = false;
        switch (p)
        {
            case FrameProtocol.Rtu:
            {
                if (d.Length < 4)
                {
                    check = $"short frame ({d.Length} bytes)";
                    checkProblem = true;
                    return false;
                }
                ushort crc = Crc16(d[..^2]);
                ushort got = (ushort)(d[^2] | d[^1] << 8);
                if (crc != got)
                {
                    check = $"CRC ERROR (expected {crc & 0xFF:X2} {crc >> 8:X2})";
                    checkProblem = true;
                }
                else
                {
                    check = "CRC OK";
                }
                slave = d[0];
                pdu = d[1..^2].ToArray();
                return true;
            }
            case FrameProtocol.Ascii:
            {
                if (d.Length < 1 || d[0] != ':')
                {
                    check = "ASCII frame must start with ':'";
                    checkProblem = true;
                    return false;
                }
                int end = d.Length;
                bool crlf = d.Length >= 3 && d[^2] == '\r' && d[^1] == '\n';
                if (crlf)
                    end -= 2;
                var hex = Encoding.ASCII.GetString(d[1..end]);
                if (hex.Length % 2 != 0 || hex.Length < 6 || !TryParseHexPairs(hex, out var bin))
                {
                    check = $"bad ASCII frame ({hex.Length} hex chars)";
                    checkProblem = true;
                    return false;
                }
                byte lrc = Lrc(bin.AsSpan(0, bin.Length - 1));
                if (lrc != bin[^1])
                {
                    check = $"LRC ERROR (expected {lrc:X2})";
                    checkProblem = true;
                }
                else
                {
                    check = "LRC OK";
                }
                if (!crlf)
                {
                    check += " · missing CRLF";
                    checkProblem = true;
                }
                slave = bin[0];
                pdu = bin[1..^1];
                return true;
            }
            default:
            {
                if (d.Length < 8)
                {
                    check = $"short frame ({d.Length} bytes, MBAP needs 7 + PDU)";
                    checkProblem = true;
                    return false;
                }
                ushort tid = (ushort)(d[0] << 8 | d[1]);
                ushort pid = (ushort)(d[2] << 8 | d[3]);
                int len = d[4] << 8 | d[5];
                transactionId = tid;
                check = $"MBAP TID {tid} · len {len}";
                if (pid != 0)
                {
                    check += $" · PROTOCOL ID {pid} (expected 0)";
                    checkProblem = true;
                }
                if (len != d.Length - 6)
                {
                    check += $" · LENGTH MISMATCH (frame has {d.Length - 6})";
                    checkProblem = true;
                }
                slave = d[6];
                pdu = d[7..].ToArray();
                return true;
            }
        }
    }

    // ---------- decoding ----------

    /// <summary>
    /// Decodes one frame. <paramref name="isRequest"/> tells requests from responses (for a master: Tx = request).
    /// <paramref name="lastRequest"/> is the request a response answers; it is used to label values and to spot mismatches.
    /// </summary>
    public static DecodedFrame Decode(FrameProtocol p, ReadOnlySpan<byte> frame, bool isRequest, ModbusRequestInfo? lastRequest = null)
    {
        if (!TryUnwrap(p, frame, out byte slave, out byte[] pdu, out string check, out bool problem, out ushort? tid))
            return new DecodedFrame(p, check, "", true);
        if (pdu.Length == 0)
            return new DecodedFrame(p, check, $"slave {slave} · empty PDU", true, slave);

        byte fc = pdu[0];
        var (summary, pduProblem, request, isException) = isRequest
            ? DecodeRequest(slave, pdu, tid)
            : DecodeResponse(slave, pdu, lastRequest);
        return new DecodedFrame(p, check, summary, problem || pduProblem, slave, fc, isException, problem ? null : request);
    }

    /// <summary>Decode with a guessed protocol when it is not known.</summary>
    public static DecodedFrame Decode(FrameProtocol? p, ReadOnlySpan<byte> frame, bool isRequest, ModbusRequestInfo? lastRequest = null) =>
        Decode(p ?? Detect(frame), frame, isRequest, lastRequest);

    private static (string, bool, ModbusRequestInfo?, bool) DecodeRequest(byte slave, byte[] pdu, ushort? tid)
    {
        byte fc = pdu[0];
        string head = $"{FunctionName(fc)} · slave {slave}";
        if (slave == 0)
            head += " (broadcast)";
        int n = pdu.Length - 1;

        switch (fc)
        {
            case 1 or 2 or 3 or 4:
            {
                if (n != 4)
                    return ($"{head} · bad length ({n} data bytes, expected 4)", true, null, false);
                ushort addr = U16(pdu, 1), qty = U16(pdu, 3);
                int max = fc <= 2 ? 2000 : 125;
                bool bad = qty == 0 || qty > max;
                return ($"{head} · addr {addr} · qty {qty}{(bad ? $" (out of range 1-{max})" : "")}", bad,
                    new ModbusRequestInfo(slave, fc, addr, qty, tid), false);
            }
            case 5:
            {
                if (n != 4)
                    return ($"{head} · bad length ({n} data bytes, expected 4)", true, null, false);
                ushort addr = U16(pdu, 1), v = U16(pdu, 3);
                string state = v switch { 0xFF00 => "ON", 0x0000 => "OFF", _ => $"INVALID 0x{v:X4}" };
                return ($"{head} · addr {addr} · {state}", v is not (0xFF00 or 0), new ModbusRequestInfo(slave, fc, addr, 1, tid), false);
            }
            case 6:
            {
                if (n != 4)
                    return ($"{head} · bad length ({n} data bytes, expected 4)", true, null, false);
                ushort addr = U16(pdu, 1), v = U16(pdu, 3);
                return ($"{head} · addr {addr} · value 0x{v:X4} ({v})", false, new ModbusRequestInfo(slave, fc, addr, 1, tid), false);
            }
            case 15 or 16:
            {
                if (n < 5)
                    return ($"{head} · bad length ({n} data bytes)", true, null, false);
                ushort addr = U16(pdu, 1), qty = U16(pdu, 3);
                int byteCount = pdu[5];
                int expected = fc == 15 ? (qty + 7) / 8 : qty * 2;
                var data = pdu.AsSpan(6);
                bool bad = byteCount != expected || data.Length != byteCount;
                string values = fc == 15 ? "bits " + Bits(data, qty) : Registers(data);
                string mismatch = bad ? $" · BYTE COUNT {byteCount}, expected {expected}, got {data.Length}" : "";
                return ($"{head} · addr {addr} · qty {qty} · {values}{mismatch}", bad, new ModbusRequestInfo(slave, fc, addr, qty, tid), false);
            }
            case 8:
            {
                if (n < 2)
                    return ($"{head} · bad length ({n} data bytes)", true, null, false);
                ushort sub = U16(pdu, 1);
                string name = ModbusFunctions.DiagnosticNames.TryGetValue(sub, out var nm) ? nm : "unknown sub-function";
                string data = n >= 4 ? $" · data 0x{U16(pdu, 3):X4}" : "";
                return ($"{head} · sub 0x{sub:X2} {name}{data}", false, new ModbusRequestInfo(slave, fc, sub, 0, tid), false);
            }
            case 11 or 17:
                return n == 0
                    ? (head, false, new ModbusRequestInfo(slave, fc, 0, 0, tid), false)
                    : ($"{head} · bad length ({n} data bytes, expected 0)", true, null, false);
            case 22:
            {
                if (n != 6)
                    return ($"{head} · bad length ({n} data bytes, expected 6)", true, null, false);
                return ($"{head} · addr {U16(pdu, 1)} · AND 0x{U16(pdu, 3):X4} · OR 0x{U16(pdu, 5):X4}", false,
                    new ModbusRequestInfo(slave, fc, U16(pdu, 1), 1, tid), false);
            }
            case 23:
            {
                if (n < 9)
                    return ($"{head} · bad length ({n} data bytes)", true, null, false);
                ushort ra = U16(pdu, 1), rq = U16(pdu, 3), wa = U16(pdu, 5), wq = U16(pdu, 7);
                var data = pdu.AsSpan(10);
                bool bad = pdu[9] != wq * 2 || data.Length != pdu[9] || rq is < 1 or > 125 || wq is < 1 or > 121;
                return ($"{head} · read {ra} qty {rq} · write {wa} qty {wq} · {Registers(data)}{(bad ? " · BAD COUNTS" : "")}", bad,
                    new ModbusRequestInfo(slave, fc, ra, rq, tid), false);
            }
            case 7:
                return n == 0
                    ? (head, false, new ModbusRequestInfo(slave, fc, 0, 0, tid), false)
                    : ($"{head} · bad length ({n} data bytes, expected 0)", true, null, false);
            case 24:
                return n == 2
                    ? ($"{head} · FIFO pointer {U16(pdu, 1)}", false, new ModbusRequestInfo(slave, fc, U16(pdu, 1), 0, tid), false)
                    : ($"{head} · bad length ({n} data bytes, expected 2)", true, null, false);
            case 20 or 21:
            {
                if (n < 1 || pdu[1] != n - 1)
                    return ($"{head} · BYTE COUNT doesn't match", true, null, false);
                var parts = new List<string>();
                bool bad = false;
                int first = 0;
                for (int i = 2; i < pdu.Length;)
                {
                    if (i + 7 > pdu.Length) { bad = true; break; }
                    ushort file = U16(pdu, i + 1), rec = U16(pdu, i + 3), len = U16(pdu, i + 5);
                    if (pdu[i] != 6) bad = true;
                    if (parts.Count == 0) first = rec;
                    string part = $"file {file} rec {rec} len {len}";
                    i += 7;
                    if (fc == 21)
                    {
                        if (i + 2 * len > pdu.Length) { bad = true; break; }
                        part += " · " + Registers(pdu.AsSpan(i, 2 * len));
                        i += 2 * len;
                    }
                    parts.Add(part);
                }
                return ($"{head} · {string.Join(" | ", parts)}{(bad ? " · BAD SUB-REQUEST" : "")}", bad,
                    new ModbusRequestInfo(slave, fc, (ushort)first, 0, tid), false);
            }
            case 43:
            {
                if (n != 3 || pdu[1] != 0x0E)
                    return ($"{head} · MEI 0x{(n > 0 ? pdu[1] : 0):X2} · {n} data bytes", n != 3, null, false);
                string code = ModbusFunctions.DeviceIdCodes.TryGetValue(pdu[2], out var c) ? c : $"code {pdu[2]}";
                return ($"{head} · {code} · from object {pdu[3]}", false, new ModbusRequestInfo(slave, fc, pdu[3], 0, tid), false);
            }
            default:
                return ($"{head} · {n} data bytes", false, new ModbusRequestInfo(slave, fc, 0, 0, tid), false);
        }
    }

    private static (string, bool, ModbusRequestInfo?, bool) DecodeResponse(byte slave, byte[] pdu, ModbusRequestInfo? req)
    {
        byte fc = pdu[0];
        int n = pdu.Length - 1;
        string unexpected = "";
        if (req is not null && (req.Function != (fc & 0x7F) || req.Slave != slave))
            unexpected = $" · UNEXPECTED (request was {FunctionName(req.Function)}, slave {req.Slave})";
        bool problem = unexpected.Length > 0;

        if ((fc & 0x80) != 0)
        {
            string code = n >= 1 ? $"{pdu[1]:X2} {ExceptionName(pdu[1])}" : "missing code";
            return ($"Exception · {FunctionName(fc)} · slave {slave} · {code}{unexpected}", true, null, true);
        }

        string head = $"Response · {FunctionName(fc)} · slave {slave}";
        switch (fc)
        {
            case 1 or 2 or 3 or 4:
            {
                if (n < 1)
                    return ($"{head} · missing byte count{unexpected}", true, null, false);
                int byteCount = pdu[1];
                var data = pdu.AsSpan(2);
                bool bad = data.Length != byteCount;
                string values;
                if (fc <= 2)
                {
                    int bits = req is { } r && r.Function == fc ? r.Quantity : data.Length * 8;
                    if (req is { } r2 && r2.Function == fc && byteCount != (r2.Quantity + 7) / 8)
                        bad = true;
                    values = "bits " + Bits(data, bits);
                }
                else
                {
                    if (byteCount % 2 != 0 || (req is { } r && r.Function == fc && byteCount != r.Quantity * 2))
                        bad = true;
                    values = Registers(data);
                }
                string from = req is { } rq && rq.Function == fc ? $" · from addr {rq.Address}" : "";
                string mismatch = bad ? $" · BYTE COUNT {byteCount}, got {data.Length} data bytes" : "";
                return ($"{head} · {byteCount} bytes{from} · {values}{mismatch}{unexpected}", problem || bad, null, false);
            }
            case 5 or 6:
            {
                if (n != 4)
                    return ($"{head} · bad length ({n} data bytes, expected 4){unexpected}", true, null, false);
                ushort addr = U16(pdu, 1), v = U16(pdu, 3);
                string val = fc == 5 ? (v == 0xFF00 ? "ON" : v == 0 ? "OFF" : $"0x{v:X4}") : $"value 0x{v:X4} ({v})";
                return ($"{head} · addr {addr} · {val} (echo){unexpected}", problem, null, false);
            }
            case 15 or 16:
            {
                if (n != 4)
                    return ($"{head} · bad length ({n} data bytes, expected 4){unexpected}", true, null, false);
                return ($"{head} · addr {U16(pdu, 1)} · qty {U16(pdu, 3)} written{unexpected}", problem, null, false);
            }
            case 8:
            {
                if (n != 4)
                    return ($"{head} · {n} data bytes{unexpected}", problem, null, false);
                ushort sub = U16(pdu, 1), v = U16(pdu, 3);
                string what = sub is >= 0x0B and <= 0x12 ? $"count {v}" : $"data 0x{v:X4} (echo)";
                return ($"{head} · sub 0x{sub:X2} · {what}{unexpected}", problem, null, false);
            }
            case 11:
                return n == 4
                    ? ($"{head} · status 0x{U16(pdu, 1):X4}{(U16(pdu, 1) == 0xFFFF ? " (busy)" : "")} · events {U16(pdu, 3)}{unexpected}", problem, null, false)
                    : ($"{head} · bad length ({n} data bytes, expected 4){unexpected}", true, null, false);
            case 17:
            {
                if (n < 1 || pdu[1] != n - 1)
                    return ($"{head} · BYTE COUNT doesn't match{unexpected}", true, null, false);
                var id = ModbusFunctions.ParseReportServerId(pdu);
                string run = id.Running switch { true => "ON", false => "OFF", _ => "?" };
                return ($"{head} · server ID 0x{id.ServerId:X2} · run {run} · {id.Additional}{unexpected}", problem, null, false);
            }
            case 22:
                return n == 6
                    ? ($"{head} · addr {U16(pdu, 1)} · AND 0x{U16(pdu, 3):X4} · OR 0x{U16(pdu, 5):X4} (echo){unexpected}", problem, null, false)
                    : ($"{head} · bad length ({n} data bytes, expected 6){unexpected}", true, null, false);
            case 23:
            {
                if (n < 1)
                    return ($"{head} · missing byte count{unexpected}", true, null, false);
                var data = pdu.AsSpan(2);
                bool bad = data.Length != pdu[1] || req is { } r && r.Function == 23 && pdu[1] != r.Quantity * 2;
                string from = req is { Function: 23 } rq ? $" · from addr {rq.Address}" : "";
                return ($"{head} · {pdu[1]} bytes{from} · {Registers(data)}{(bad ? " · BYTE COUNT MISMATCH" : "")}{unexpected}", problem || bad, null, false);
            }
            case 7:
                return n == 1
                    ? ($"{head} · status 0x{pdu[1]:X2} ({Convert.ToString(pdu[1], 2).PadLeft(8, '0')}){unexpected}", problem, null, false)
                    : ($"{head} · bad length ({n} data bytes, expected 1){unexpected}", true, null, false);
            case 24:
            {
                try
                {
                    var values = ModbusFunctions.ParseReadFifoQueue(pdu);
                    return ($"{head} · {values.Length} queued · {string.Join(" ", values)}{unexpected}", problem, null, false);
                }
                catch (FormatException ex)
                {
                    return ($"{head} · {ex.Message}{unexpected}", true, null, false);
                }
            }
            case 20:
            {
                if (n < 1 || pdu[1] != n - 1)
                    return ($"{head} · BYTE COUNT doesn't match{unexpected}", true, null, false);
                var parts = new List<string>();
                bool bad = false;
                for (int i = 2; i < pdu.Length;)
                {
                    int len = pdu[i];
                    if (len < 1 || i + 1 + len > pdu.Length || pdu[i + 1] != 6 || len % 2 == 0) { bad = true; break; }
                    parts.Add(Registers(pdu.AsSpan(i + 2, len - 1)));
                    i += 1 + len;
                }
                return ($"{head} · {string.Join(" | ", parts)}{(bad ? " · BAD SUB-RESPONSE" : "")}{unexpected}", problem || bad, null, false);
            }
            case 21:
                return ($"{head} · {n} data bytes (echo){unexpected}", problem, null, false);
            case 43:
            {
                try
                {
                    var d = ModbusFunctions.ParseReadDeviceId(pdu);
                    string objs = string.Join(" · ", d.Objects.Select(o => $"{o.Name}=\"{o.Value}\""));
                    string more = d.More ? $" · MORE from object {d.NextObjectId}" : "";
                    return ($"{head} · {d.Objects.Length} objects · {objs}{more}{unexpected}", problem, null, false);
                }
                catch (FormatException ex)
                {
                    return ($"{head} · {ex.Message}{unexpected}", true, null, false);
                }
            }
            default:
                return ($"{head} · {n} data bytes{unexpected}", problem, null, false);
        }
    }

    // ---------- helpers ----------

    private static ushort U16(byte[] b, int i) => (ushort)(b[i] << 8 | b[i + 1]);

    private static string Registers(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder();
        int count = data.Length / 2;
        for (int i = 0; i < count && i < MaxShownValues; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append("0x").Append((data[2 * i] << 8 | data[2 * i + 1]).ToString("X4"));
        }
        if (count > MaxShownValues)
            sb.Append(" …");
        return count == 0 ? "no registers" : sb.ToString();
    }

    private static string Bits(ReadOnlySpan<byte> data, int count)
    {
        count = Math.Min(count, data.Length * 8);
        var sb = new StringBuilder();
        int shown = Math.Min(count, MaxShownValues * 4);
        for (int i = 0; i < shown; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append((data[i / 8] >> (i % 8) & 1) != 0 ? '1' : '0');
        }
        if (count > shown)
            sb.Append(" …");
        return sb.ToString();
    }

    private static bool TryParseHexPairs(string hex, out byte[] bytes)
    {
        bytes = new byte[hex.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
            if (!byte.TryParse(hex.AsSpan(2 * i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
                return false;
        return true;
    }

    /// <summary>"01 03 00 0A" style, or for printable ASCII frames the text with CR/LF shown as symbols.</summary>
    public static string FormatBytes(ReadOnlySpan<byte> d, FrameProtocol? p)
    {
        if ((p ?? Detect(d)) == FrameProtocol.Ascii && IsPrintableAscii(d))
            return Encoding.ASCII.GetString(d).Replace("\r", "␍").Replace("\n", "␊");
        var sb = new StringBuilder(d.Length * 3);
        for (int i = 0; i < d.Length; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(d[i].ToString("X2"));
        }
        return sb.ToString();
    }

    private static bool IsPrintableAscii(ReadOnlySpan<byte> d)
    {
        foreach (byte b in d)
            if (b is not ((>= 0x20 and < 0x7F) or (byte)'\r' or (byte)'\n'))
                return false;
        return true;
    }

    /// <summary>Parses "01 03 00 0A", "01-03-00-0A", "0x01,0x03" or "0103000A". Returns false on odd digits or bad characters.</summary>
    public static bool TryParseHex(string text, out byte[] bytes, out string? error)
    {
        var digits = new StringBuilder();
        var tokens = text.Split([' ', ',', '-', ':', '\t', '\r', '\n', ';'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var t in tokens)
        {
            var s = t.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? t[2..] : t;
            if (s.Length % 2 != 0 && tokens.Length > 1 && s.Length == 1)
                s = "0" + s; // "1 3 0 a" style single digits
            digits.Append(s);
        }
        var str = digits.ToString();
        bytes = [];
        if (str.Length % 2 != 0)
        {
            error = "odd number of hex digits";
            return false;
        }
        var list = new List<byte>(str.Length / 2);
        for (int i = 0; i < str.Length; i += 2)
        {
            if (!byte.TryParse(str.AsSpan(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
            {
                error = $"'{str.Substring(i, 2)}' is not hex";
                return false;
            }
            list.Add(b);
        }
        bytes = [.. list];
        error = null;
        return true;
    }
}
