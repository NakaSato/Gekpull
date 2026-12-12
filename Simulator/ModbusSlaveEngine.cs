using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using NModbus;

namespace Gekpull.Simulator;

/// <summary>
/// What a simulated slave reports about itself: FC43/14 device identification objects and the FC17 server ID.
/// Immutable; replace it as a whole (<see cref="SlaveDataStore.Identity"/>).
/// </summary>
/// <param name="ServerId">FC17 server ID byte; null = the unit ID.</param>
public sealed record SlaveIdentity(
    string VendorName = "Gekpull",
    string ProductCode = "GKP-SIM",
    string Revision = "1.0",
    string VendorUrl = "",
    string ProductName = "Gekpull simulator",
    string ModelName = "Simulated slave",
    string UserApplicationName = "",
    byte? ServerId = null,
    bool RunIndicator = true,
    byte ExceptionStatus = 0)
{
    /// <summary>Device ID objects 0-6 (basic 0-2, regular 3-6), as FC43/14 returns them.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string[] Objects => [VendorName, ProductCode, Revision, VendorUrl, ProductName, ModelName, UserApplicationName];
}

/// <summary>
/// The diagnostic counters of a simulated slave (FC08 sub-functions 0x0B-0x12, FC11 event counter) and its
/// listen-only mode. Thread-safe: the network threads count, the UI reads.
/// </summary>
public sealed class SlaveCounters
{
    private long _busMessages, _commErrors, _exceptions, _slaveMessages, _noResponse, _events;

    public long BusMessages => Interlocked.Read(ref _busMessages);
    public long CommErrors => Interlocked.Read(ref _commErrors);
    public long Exceptions => Interlocked.Read(ref _exceptions);
    public long SlaveMessages => Interlocked.Read(ref _slaveMessages);
    public long NoResponse => Interlocked.Read(ref _noResponse);
    /// <summary>FC11 event count: requests completed without an exception, FC11 itself not counted.</summary>
    public long Events => Interlocked.Read(ref _events);

    /// <summary>Set by FC08/04 (force listen only): the slave answers nothing until FC08/01 (restart communications).</summary>
    public volatile bool ListenOnly;

    internal void Message() { Interlocked.Increment(ref _busMessages); Interlocked.Increment(ref _slaveMessages); }
    internal void CommError() => Interlocked.Increment(ref _commErrors);
    internal void Exception() => Interlocked.Increment(ref _exceptions);
    internal void Silent() => Interlocked.Increment(ref _noResponse);
    internal void Event() => Interlocked.Increment(ref _events);

    public void Clear()
    {
        Interlocked.Exchange(ref _busMessages, 0);
        Interlocked.Exchange(ref _commErrors, 0);
        Interlocked.Exchange(ref _exceptions, 0);
        Interlocked.Exchange(ref _slaveMessages, 0);
        Interlocked.Exchange(ref _noResponse, 0);
        Interlocked.Exchange(ref _events, 0);
    }
}

/// <summary>
/// The simulator's Modbus slave logic, independent of the transport: a request PDU in, a response PDU out
/// (or null for no response). Function codes 01-08, 11, 15, 16, 17, 20-24 and 43/14.
/// Tables are read and written through <see cref="SimPointSource{T}"/>, so master writes raise
/// <see cref="SlaveDataStore.MasterWrote"/> and out-of-range addresses answer exception 02.
/// </summary>
public static class ModbusSlaveEngine
{
    public const byte IllegalFunction = 1, IllegalDataAddress = 2, IllegalDataValue = 3;

    /// <summary>Largest PDU (Modbus over serial line: 256-byte ADU minus address and CRC).</summary>
    private const int MaxPdu = 253;

    /// <summary>
    /// Serves a request for <paramref name="unit"/> from <paramref name="slaves"/>. Unit 0 is a broadcast:
    /// every slave executes it and none answers. An unknown unit gets no answer.
    /// </summary>
    public static byte[]? Dispatch(IReadOnlyDictionary<byte, SlaveDataStore> slaves, byte unit, byte[] pdu)
    {
        if (pdu.Length == 0)
            return null;
        if (unit == 0)
        {
            foreach (var s in slaves.Values)
            {
                Handle(s, unit, pdu);
                s.Counters.Silent();
            }
            return null;
        }
        return slaves.TryGetValue(unit, out var store) ? Handle(store, unit, pdu) : null;
    }

    /// <summary>One slave's answer to <paramref name="pdu"/>, counting it in the slave's counters.</summary>
    public static byte[]? Handle(SlaveDataStore store, byte unit, byte[] pdu)
    {
        var c = store.Counters;
        c.Message();
        byte fc = pdu[0];
        if (c.ListenOnly && !(fc == 8 && pdu.Length >= 3 && U16(pdu, 1) == 0x01))
        {
            c.Silent();
            return null;
        }
        byte[]? response;
        try
        {
            response = Serve(store, unit, pdu);
        }
        catch (InvalidModbusRequestException ex)
        {
            response = Error(fc, ex.ExceptionCode);
        }
        catch (ModbusRequestError ex)
        {
            response = Error(fc, ex.Code);
        }
        if (response is null)
        {
            c.Silent();
        }
        else if ((response[0] & 0x80) != 0)
        {
            c.Exception();
        }
        else if (fc != 11)
        {
            c.Event();
        }
        return response;
    }

    private sealed class ModbusRequestError(byte code) : Exception
    {
        public byte Code { get; } = code;
    }

    private static Exception Bad(byte code = IllegalDataValue) => new ModbusRequestError(code);

    private static byte[] Error(byte fc, byte code) => [(byte)(fc | 0x80), code];

    private static byte[]? Serve(SlaveDataStore store, byte unit, byte[] pdu)
    {
        byte fc = pdu[0];
        int n = pdu.Length - 1;
        switch (fc)
        {
            case 1 or 2:
            {
                Need(n == 4);
                ushort addr = U16(pdu, 1), qty = U16(pdu, 3);
                if (qty is < 1 or > 2000) throw Bad();
                var bits = (fc == 1 ? store.Coils : store.DiscreteInputs).ReadPoints(addr, qty);
                var data = new byte[(qty + 7) / 8];
                for (int i = 0; i < qty; i++)
                    if (bits[i])
                        data[i / 8] |= (byte)(1 << (i % 8));
                return [fc, (byte)data.Length, .. data];
            }
            case 3 or 4:
            {
                Need(n == 4);
                ushort addr = U16(pdu, 1), qty = U16(pdu, 3);
                if (qty is < 1 or > 125) throw Bad();
                var regs = (fc == 3 ? store.Holding : store.Input).ReadPoints(addr, qty);
                return [fc, (byte)(qty * 2), .. Words(regs)];
            }
            case 5:
            {
                Need(n == 4);
                ushort addr = U16(pdu, 1), v = U16(pdu, 3);
                if (v is not (0xFF00 or 0)) throw Bad();
                store.Coils.WritePoints(addr, [v == 0xFF00]);
                return pdu;
            }
            case 6:
            {
                Need(n == 4);
                store.Holding.WritePoints(U16(pdu, 1), [U16(pdu, 3)]);
                return pdu;
            }
            case 15:
            {
                Need(n >= 6);
                ushort addr = U16(pdu, 1), qty = U16(pdu, 3);
                if (qty is < 1 or > 1968 || pdu[5] != (qty + 7) / 8 || n != 5 + pdu[5]) throw Bad();
                var bits = new bool[qty];
                for (int i = 0; i < qty; i++)
                    bits[i] = (pdu[6 + i / 8] >> (i % 8) & 1) != 0;
                store.Coils.WritePoints(addr, bits);
                return pdu[..5];
            }
            case 16:
            {
                Need(n >= 7);
                ushort addr = U16(pdu, 1), qty = U16(pdu, 3);
                if (qty is < 1 or > 123 || pdu[5] != qty * 2 || n != 5 + pdu[5]) throw Bad();
                store.Holding.WritePoints(addr, ReadWords(pdu, 6, qty));
                return pdu[..5];
            }
            case 8:
                return Diagnostics(store, pdu);
            case 11:
            {
                Need(n == 0);
                ushort events = (ushort)store.Counters.Events;
                return [11, 0, 0, (byte)(events >> 8), (byte)events]; // status 0 = not busy
            }
            case 17:
            {
                Need(n == 0);
                var id = store.Identity;
                var extra = Encoding.ASCII.GetBytes(Ascii($"{id.VendorName} {id.ProductName} {id.Revision}".Trim()));
                if (extra.Length > 200)
                    extra = extra[..200];
                return [17, (byte)(2 + extra.Length), id.ServerId ?? unit, (byte)(id.RunIndicator ? 0xFF : 0x00), .. extra];
            }
            case 22:
            {
                Need(n == 6);
                ushort addr = U16(pdu, 1), and = U16(pdu, 3), or = U16(pdu, 5);
                store.Holding.Modify(addr, cur => (ushort)(cur & and | or & ~and));
                return pdu;
            }
            case 23:
            {
                Need(n >= 10);
                ushort rAddr = U16(pdu, 1), rQty = U16(pdu, 3), wAddr = U16(pdu, 5), wQty = U16(pdu, 7);
                if (rQty is < 1 or > 125 || wQty is < 1 or > 121 || pdu[9] != wQty * 2 || n != 9 + pdu[9]) throw Bad();
                store.Holding.WritePoints(wAddr, ReadWords(pdu, 10, wQty)); // the write comes before the read
                var regs = store.Holding.ReadPoints(rAddr, rQty);
                return [23, (byte)(rQty * 2), .. Words(regs)];
            }
            case 7:
                Need(n == 0);
                return [7, store.Identity.ExceptionStatus];
            case 20:
                return ReadFileRecord(store, pdu);
            case 21:
                return WriteFileRecord(store, pdu);
            case 24:
            {
                // the register at the pointer holds the queue length; the queued values follow it
                Need(n == 2);
                ushort ptr = U16(pdu, 1);
                ushort count = store.Holding.ReadPoints(ptr, 1)[0];
                if (count > 31) throw Bad();
                var values = count == 0 ? [] : store.Holding.ReadPoints((ushort)(ptr + 1), count);
                int bc = 2 + count * 2;
                return [24, (byte)(bc >> 8), (byte)bc, (byte)(count >> 8), (byte)count, .. Words(values)];
            }
            case 43:
                return DeviceIdentification(store, pdu);
            default:
                throw Bad(IllegalFunction);
        }
    }

    /// <summary>FC20: sub-requests of 7 bytes (reference type 6, file, record, length); each answer is length, type 6, data.</summary>
    private static byte[] ReadFileRecord(SlaveDataStore store, byte[] pdu)
    {
        if (pdu.Length < 2 || pdu[1] is < 7 or > 0xF5 || pdu[1] % 7 != 0 || pdu.Length != 2 + pdu[1]) throw Bad();
        var body = new List<byte>();
        for (int i = 2; i < pdu.Length; i += 7)
        {
            if (pdu[i] != 6) throw Bad(IllegalDataAddress);
            ushort file = U16(pdu, i + 1), record = U16(pdu, i + 3), length = U16(pdu, i + 5);
            if (length == 0) throw Bad();
            var data = store.FileRecords.Read(file, record, length);
            body.Add((byte)(1 + 2 * length));
            body.Add(6);
            body.AddRange(Words(data));
        }
        if (body.Count + 2 > MaxPdu) throw Bad(); // the answer must fit one PDU
        return [20, (byte)body.Count, .. body];
    }

    /// <summary>FC21: sub-requests of type 6, file, record, length and the data; the response echoes the request.</summary>
    private static byte[] WriteFileRecord(SlaveDataStore store, byte[] pdu)
    {
        if (pdu.Length < 2 || pdu[1] is < 9 or > 0xFB || pdu.Length != 2 + pdu[1]) throw Bad();
        // check every sub-request before writing any, so a bad one changes nothing
        var writes = new List<(ushort File, ushort Record, ushort[] Data)>();
        for (int i = 2; i < pdu.Length;)
        {
            if (i + 7 > pdu.Length) throw Bad();
            if (pdu[i] != 6) throw Bad(IllegalDataAddress);
            ushort file = U16(pdu, i + 1), record = U16(pdu, i + 3), length = U16(pdu, i + 5);
            if (length == 0 || i + 7 + 2 * length > pdu.Length) throw Bad();
            if (file == 0 || record + length - 1 > FileRecordStore.MaxRecord) throw Bad(IllegalDataAddress);
            writes.Add((file, record, ReadWords(pdu, i + 7, length)));
            i += 7 + 2 * length;
        }
        foreach (var (file, record, data) in writes)
            store.FileRecords.Write(file, record, data);
        return pdu;
    }

    /// <summary>FC08 sub-functions: echo, restart, listen-only, clear counters and the counters 0x0B-0x12.</summary>
    private static byte[]? Diagnostics(SlaveDataStore store, byte[] pdu)
    {
        if (pdu.Length < 3) throw Bad();
        ushort sub = U16(pdu, 1);
        var c = store.Counters;
        long? counter = sub switch
        {
            0x0B => c.BusMessages,
            0x0C => c.CommErrors,
            0x0D => c.Exceptions,
            0x0E => c.SlaveMessages,
            0x0F => c.NoResponse,
            0x10 or 0x11 or 0x12 => 0, // NAK, busy, character overrun: never happen here
            _ => null,
        };
        if (counter is { } v)
        {
            if (pdu.Length != 5 || U16(pdu, 3) != 0) throw Bad();
            return [8, pdu[1], pdu[2], (byte)(v >> 8 & 0xFF), (byte)(v & 0xFF)];
        }
        switch (sub)
        {
            case 0x00: // return query data
                return pdu;
            case 0x01: // restart communications: leave listen-only, clear counters
                if (pdu.Length != 5) throw Bad();
                c.ListenOnly = false;
                c.Clear();
                return pdu;
            case 0x04: // force listen only: no response
                c.ListenOnly = true;
                return null;
            case 0x0A: // clear counters
                if (pdu.Length != 5) throw Bad();
                c.Clear();
                return pdu;
            case 0x14: // clear overrun counter
                return pdu;
            default:
                throw Bad(IllegalFunction);
        }
    }

    /// <summary>FC43 MEI 14: basic (objects 0-2), regular (0-6) and individual access; streams page if they don't fit.</summary>
    private static byte[] DeviceIdentification(SlaveDataStore store, byte[] pdu)
    {
        if (pdu.Length < 2 || pdu[1] != 0x0E) throw Bad(IllegalFunction);
        if (pdu.Length != 4) throw Bad();
        byte code = pdu[2], objectId = pdu[3];
        var objects = store.Identity.Objects;
        if (code is < 1 or > 4) throw Bad();

        var head = new List<byte> { 43, 0x0E, code, 0x82 }; // conformity: regular, stream and individual access
        if (code == 4)
        {
            if (objectId >= objects.Length) throw Bad(IllegalDataAddress);
            var value = Encoding.ASCII.GetBytes(Ascii(objects[objectId]));
            return [.. head, 0x00, 0x00, 1, objectId, (byte)value.Length, .. value];
        }

        int last = code == 1 ? 2 : objects.Length - 1; // no extended objects: code 3 returns the regular ones
        if (objectId > last)
            objectId = 0; // an unknown start restarts the stream
        var body = new List<byte>();
        int count = 0;
        byte next = 0;
        bool more = false;
        for (int id = objectId; id <= last; id++)
        {
            if (id > 2 && objects[id].Length == 0)
                continue; // regular objects are optional
            var value = Encoding.ASCII.GetBytes(Ascii(objects[id]));
            if (value.Length > 245)
                value = value[..245];
            if (head.Count + 3 + body.Count + 2 + value.Length > MaxPdu)
            {
                more = true;
                next = (byte)id;
                break;
            }
            body.Add((byte)id);
            body.Add((byte)value.Length);
            body.AddRange(value);
            count++;
        }
        return [.. head, (byte)(more ? 0xFF : 0x00), next, (byte)count, .. body];
    }

    private static string Ascii(string s) => new(s.Select(ch => ch is >= ' ' and <= '~' ? ch : '?').ToArray());

    private static void Need(bool ok)
    {
        if (!ok) throw Bad();
    }

    private static ushort U16(byte[] b, int i) => (ushort)(b[i] << 8 | b[i + 1]);

    private static ushort[] ReadWords(byte[] b, int offset, int count)
    {
        var w = new ushort[count];
        for (int i = 0; i < count; i++)
            w[i] = U16(b, offset + 2 * i);
        return w;
    }

    private static byte[] Words(ushort[] regs)
    {
        var b = new byte[regs.Length * 2];
        for (int i = 0; i < regs.Length; i++)
        {
            b[2 * i] = (byte)(regs[i] >> 8);
            b[2 * i + 1] = (byte)regs[i];
        }
        return b;
    }
}
