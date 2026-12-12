using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Gekpull.Services;

/// <summary>A device identification object from FC43/14, e.g. (0, "VendorName", "Acme").</summary>
public sealed record DeviceIdObject(byte Id, string Name, string Value);

/// <summary>One FC43/14 response: its objects, and where to continue when <see cref="More"/> is set.</summary>
public sealed record DeviceIdResponse(byte Code, byte Conformity, bool More, byte NextObjectId, DeviceIdObject[] Objects);

/// <summary>FC17 response: server ID byte(s), run indicator and any additional device data.</summary>
public sealed record ServerIdResponse(byte[] Data)
{
    public byte ServerId => Data.Length > 0 ? Data[0] : (byte)0;
    /// <summary>0xFF = ON, 0x00 = OFF, null when the device sent no second byte.</summary>
    public bool? Running => Data.Length > 1 ? Data[1] switch { 0xFF => true, 0x00 => false, _ => null } : null;
    /// <summary>Bytes after the run indicator, as text where printable.</summary>
    public string Additional => Data.Length > 2 ? ModbusFunctions.Printable(Data.AsSpan(2)) : "";
}

/// <summary>
/// Request PDUs and response parsers for the function codes beyond reads and writes: FC08 Diagnostics,
/// FC11 Get Comm Event Counter, FC17 Report Server ID, FC22 Mask Write Register, FC23 Read/Write Multiple
/// Registers and FC43/14 Read Device Identification. Pure functions; the polling loop sends the PDUs.
/// Parsers throw <see cref="FormatException"/> for a response that doesn't fit its request.
/// </summary>
public static class ModbusFunctions
{
    // ---------- FC08 diagnostics ----------

    /// <summary>Sub-function names (Modbus over serial line, section 6.8).</summary>
    public static readonly IReadOnlyDictionary<ushort, string> DiagnosticNames = new Dictionary<ushort, string>
    {
        [0x00] = "Return Query Data",
        [0x01] = "Restart Communications Option",
        [0x02] = "Return Diagnostic Register",
        [0x03] = "Change ASCII Input Delimiter",
        [0x04] = "Force Listen Only Mode",
        [0x0A] = "Clear Counters and Diagnostic Register",
        [0x0B] = "Return Bus Message Count",
        [0x0C] = "Return Bus Communication Error Count",
        [0x0D] = "Return Bus Exception Error Count",
        [0x0E] = "Return Server Message Count",
        [0x0F] = "Return Server No Response Count",
        [0x10] = "Return Server NAK Count",
        [0x11] = "Return Server Busy Count",
        [0x12] = "Return Bus Character Overrun Count",
        [0x14] = "Clear Overrun Counter and Flag",
    };

    /// <summary>
    /// Sub-functions that change the device: restart, delimiter, listen-only (the device then stops answering
    /// until restarted), and clearing counters. They are treated like writes.
    /// </summary>
    public static bool ChangesDevice(ushort sub) => sub is 0x01 or 0x03 or 0x04 or 0x0A or 0x14;

    /// <summary>Force Listen Only gets no response by design.</summary>
    public static bool ExpectsNoResponse(ushort sub) => sub == 0x04;

    public static byte[] Diagnostics(ushort sub, ushort data = 0) => [8, Hi(sub), Lo(sub), Hi(data), Lo(data)];

    /// <summary>The data word of an FC08 response (the echo of sub-function + data, or a counter).</summary>
    public static ushort ParseDiagnostics(byte[] pdu, ushort sub)
    {
        Expect(pdu, 8, 5);
        if (U16(pdu, 1) != sub)
            throw new FormatException($"Response is for sub-function 0x{U16(pdu, 1):X2}, not 0x{sub:X2}.");
        return U16(pdu, 3);
    }

    // ---------- FC11 / FC17 ----------

    public static byte[] GetCommEventCounter() => [11];

    /// <summary>Status (0xFFFF = busy with a previous command) and event count.</summary>
    public static (ushort Status, ushort Events) ParseCommEventCounter(byte[] pdu)
    {
        Expect(pdu, 11, 5);
        return (U16(pdu, 1), U16(pdu, 3));
    }

    public static byte[] ReportServerId() => [17];

    public static ServerIdResponse ParseReportServerId(byte[] pdu)
    {
        if (pdu.Length < 2 || pdu[0] != 17 || pdu[1] != pdu.Length - 2)
            throw new FormatException("FC17 response: byte count doesn't match.");
        return new ServerIdResponse(pdu[2..]);
    }

    // ---------- FC22 / FC23 ----------

    /// <summary>The register becomes (current AND <paramref name="andMask"/>) OR (<paramref name="orMask"/> AND NOT <paramref name="andMask"/>).</summary>
    public static byte[] MaskWrite(ushort address, ushort andMask, ushort orMask) =>
        [22, Hi(address), Lo(address), Hi(andMask), Lo(andMask), Hi(orMask), Lo(orMask)];

    public static ushort MaskResult(ushort current, ushort andMask, ushort orMask) => (ushort)(current & andMask | orMask & ~andMask);

    public static void ParseMaskWrite(byte[] pdu, byte[] request)
    {
        if (!pdu.AsSpan().SequenceEqual(request))
            throw new FormatException("FC22 response is not an echo of the request.");
    }

    /// <summary>FC23: writes <paramref name="values"/> at <paramref name="writeAddress"/>, then reads <paramref name="readCount"/> registers.</summary>
    public static byte[] ReadWriteMultiple(ushort readAddress, ushort readCount, ushort writeAddress, IReadOnlyList<ushort> values)
    {
        if (readCount is < 1 or > 125)
            throw new ArgumentOutOfRangeException(nameof(readCount), "Read 1-125 registers.");
        if (values.Count is < 1 or > 121)
            throw new ArgumentOutOfRangeException(nameof(values), "Write 1-121 registers.");
        var pdu = new List<byte> { 23, Hi(readAddress), Lo(readAddress), Hi(readCount), Lo(readCount),
            Hi(writeAddress), Lo(writeAddress), Hi((ushort)values.Count), Lo((ushort)values.Count), (byte)(values.Count * 2) };
        foreach (var v in values)
        {
            pdu.Add(Hi(v));
            pdu.Add(Lo(v));
        }
        return [.. pdu];
    }

    public static ushort[] ParseReadWriteMultiple(byte[] pdu, ushort readCount)
    {
        Expect(pdu, 23, 2 + readCount * 2);
        if (pdu[1] != readCount * 2)
            throw new FormatException($"FC23 byte count {pdu[1]}, expected {readCount * 2}.");
        var regs = new ushort[readCount];
        for (int i = 0; i < readCount; i++)
            regs[i] = U16(pdu, 2 + 2 * i);
        return regs;
    }

    // ---------- FC07 / FC24 ----------

    public static byte[] ReadExceptionStatus() => [7];

    /// <summary>The eight exception status outputs (device-specific meaning), bit 0 first.</summary>
    public static byte ParseExceptionStatus(byte[] pdu)
    {
        Expect(pdu, 7, 2);
        return pdu[1];
    }

    public static byte[] ReadFifoQueue(ushort pointerAddress) => [24, Hi(pointerAddress), Lo(pointerAddress)];

    /// <summary>The queued values (0-31 of them), oldest first.</summary>
    public static ushort[] ParseReadFifoQueue(byte[] pdu)
    {
        if (pdu.Length < 5 || pdu[0] != 24)
            throw new FormatException("Expected an FC24 response.");
        int bc = U16(pdu, 1), count = U16(pdu, 3);
        if (bc != 2 + 2 * count || pdu.Length != 3 + bc)
            throw new FormatException($"FC24 byte count {bc} doesn't match FIFO count {count}.");
        if (count > 31)
            throw new FormatException($"FC24 FIFO count {count} is over the limit of 31.");
        var values = new ushort[count];
        for (int i = 0; i < count; i++)
            values[i] = U16(pdu, 5 + 2 * i);
        return values;
    }

    // ---------- FC20 / FC21 ----------

    /// <summary>Highest record number in a file (records are 0-9999).</summary>
    public const int MaxFileRecord = 9999;

    /// <summary>FC20 for one group of records: file 1-65535, records <paramref name="record"/> on.</summary>
    public static byte[] ReadFileRecord(ushort file, ushort record, ushort length)
    {
        CheckFile(file, record, length);
        if (length > 124)
            throw new ArgumentOutOfRangeException(nameof(length), "Read at most 124 records at a time.");
        return [20, 7, 6, Hi(file), Lo(file), Hi(record), Lo(record), Hi(length), Lo(length)];
    }

    /// <summary>The records of an FC20 response with one sub-request.</summary>
    public static ushort[] ParseReadFileRecord(byte[] pdu, ushort length)
    {
        if (pdu.Length < 4 || pdu[0] != 20 || pdu[1] != pdu.Length - 2)
            throw new FormatException("FC20 response: data length doesn't match.");
        if (pdu[2] != 1 + 2 * length || pdu[3] != 6 || pdu.Length != 4 + 2 * length)
            throw new FormatException($"FC20 response doesn't hold {length} records of reference type 6.");
        var regs = new ushort[length];
        for (int i = 0; i < length; i++)
            regs[i] = U16(pdu, 4 + 2 * i);
        return regs;
    }

    /// <summary>FC21 writing <paramref name="values"/> to one file from <paramref name="record"/> on.</summary>
    public static byte[] WriteFileRecord(ushort file, ushort record, IReadOnlyList<ushort> values)
    {
        CheckFile(file, record, values.Count);
        if (values.Count > 122)
            throw new ArgumentOutOfRangeException(nameof(values), "Write at most 122 records at a time.");
        var pdu = new List<byte> { 21, (byte)(7 + 2 * values.Count), 6, Hi(file), Lo(file), Hi(record), Lo(record),
            Hi((ushort)values.Count), Lo((ushort)values.Count) };
        foreach (var v in values)
        {
            pdu.Add(Hi(v));
            pdu.Add(Lo(v));
        }
        return [.. pdu];
    }

    public static void ParseWriteFileRecord(byte[] pdu, byte[] request)
    {
        if (!pdu.AsSpan().SequenceEqual(request))
            throw new FormatException("FC21 response is not an echo of the request.");
    }

    private static void CheckFile(ushort file, ushort record, int length)
    {
        if (file == 0)
            throw new ArgumentOutOfRangeException(nameof(file), "Files are numbered 1-65535.");
        if (length < 1 || record + length - 1 > MaxFileRecord)
            throw new ArgumentOutOfRangeException(nameof(record), $"Records are 0-{MaxFileRecord}.");
    }

    // ---------- FC43/14 ----------

    /// <summary>Read device ID codes: 1 basic, 2 regular, 3 extended (streams), 4 one object.</summary>
    public static readonly IReadOnlyDictionary<byte, string> DeviceIdCodes = new Dictionary<byte, string>
    {
        [1] = "Basic (objects 0-2)",
        [2] = "Regular (objects 0-6)",
        [3] = "Extended (all objects)",
        [4] = "One object",
    };

    public static string DeviceIdObjectName(byte id) => id switch
    {
        0 => "VendorName",
        1 => "ProductCode",
        2 => "MajorMinorRevision",
        3 => "VendorUrl",
        4 => "ProductName",
        5 => "ModelName",
        6 => "UserApplicationName",
        < 0x80 => $"Reserved 0x{id:X2}",
        _ => $"Private 0x{id:X2}",
    };

    public static byte[] ReadDeviceId(byte code, byte objectId = 0) => [43, 0x0E, code, objectId];

    public static DeviceIdResponse ParseReadDeviceId(byte[] pdu)
    {
        if (pdu.Length < 7 || pdu[0] != 43 || pdu[1] != 0x0E)
            throw new FormatException("Not an FC43/14 response.");
        int count = pdu[6], pos = 7;
        var objects = new List<DeviceIdObject>(count);
        for (int i = 0; i < count; i++)
        {
            if (pos + 2 > pdu.Length || pos + 2 + pdu[pos + 1] > pdu.Length)
                throw new FormatException($"FC43/14 response ends inside object {i + 1} of {count}.");
            byte id = pdu[pos];
            objects.Add(new DeviceIdObject(id, DeviceIdObjectName(id), Printable(pdu.AsSpan(pos + 2, pdu[pos + 1]))));
            pos += 2 + pdu[pos + 1];
        }
        return new DeviceIdResponse(pdu[2], pdu[3], pdu[4] == 0xFF, pdu[5], [.. objects]);
    }

    // ---------- helpers ----------

    /// <summary>ASCII text with unprintable bytes as \xNN.</summary>
    public static string Printable(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder(data.Length);
        foreach (var b in data)
            sb.Append(b is >= 0x20 and < 0x7F ? (char)b : $"\\x{b:X2}");
        return sb.ToString();
    }

    private static void Expect(byte[] pdu, byte fc, int length)
    {
        if (pdu.Length == 0 || pdu[0] != fc)
            throw new FormatException($"Expected an FC{fc:D2} response.");
        if (pdu.Length != length)
            throw new FormatException($"FC{fc:D2} response has {pdu.Length} bytes, expected {length}.");
    }

    private static ushort U16(byte[] b, int i) => (ushort)(b[i] << 8 | b[i + 1]);
    private static byte Hi(ushort v) => (byte)(v >> 8);
    private static byte Lo(ushort v) => (byte)v;
}
